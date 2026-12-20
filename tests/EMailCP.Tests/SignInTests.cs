using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using EMailCP.Core.Data;
using EMailCP.Core.Dav;
using EMailCP.Core.Mail;
using EMailCP.Core.SignIn;
using EMailCP.Tests.Fakes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EMailCP.Tests;

/// <summary>The token endpoint of a provider.</summary>
public sealed class FakeTokenServer : IAsyncDisposable
{
    private readonly WebApplication _app;

    private FakeTokenServer(WebApplication app) => _app = app;

    public ConcurrentQueue<Dictionary<string, string>> Requests { get; } = new();
    public Dictionary<string, object?> Answer { get; } = [];
    public string? Raw { get; set; }
    public string Url => _app.Urls.Single() + "/token";

    public static async Task<FakeTokenServer> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var server = new FakeTokenServer(builder.Build());
        server.Identify(new { email = FakeServer.User });
        (server.Answer["access_token"], server.Answer["refresh_token"], server.Answer["expires_in"]) = (FakeServer.Token + "-1", "refresh-1", 3600);
        server._app.Run(async context =>
        {
            server.Requests.Enqueue((await context.Request.ReadFormAsync()).ToDictionary(f => f.Key, f => f.Value.ToString()));
            context.Response.StatusCode = server.Answer.ContainsKey("error") ? 400 : 200;
            await context.Response.WriteAsync(server.Raw ?? JsonSerializer.Serialize(server.Answer));
        });
        await server._app.StartAsync();
        return server;
    }

    public void Identify(object claims) =>
        Answer["id_token"] = "x." + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(claims)).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".x";

    public ValueTask DisposeAsync() => _app.DisposeAsync();
}

public sealed class SignInTests : IAsyncLifetime
{
    private const string Back = "https://mail.example.com/SignIn/Callback";
    private FakeTokenServer _provider = null!;

    public async Task InitializeAsync() => _provider = await FakeTokenServer.StartAsync();

    public async Task DisposeAsync() => await _provider.DisposeAsync();

    private Dictionary<string, string?> Settings(FakeImapServer? imap = null, FakeSmtpServer? smtp = null, FakeDavServer? dav = null) => new[] { "Google", "Microsoft" }
        .SelectMany(p => new Dictionary<string, string?>
        {
            [$"SignIn:{p}:ClientId"] = "client", [$"SignIn:{p}:ClientSecret"] = "hush", [$"SignIn:{p}:TokenUrl"] = _provider.Url,
            [$"SignIn:{p}:ImapHost"] = "127.0.0.1", [$"SignIn:{p}:ImapPort"] = $"{imap?.Port ?? 1}", [$"SignIn:{p}:ImapSecurity"] = "None",
            [$"SignIn:{p}:SmtpHost"] = "127.0.0.1", [$"SignIn:{p}:SmtpPort"] = $"{smtp?.Port ?? 1}", [$"SignIn:{p}:SmtpSecurity"] = "None",
            [$"SignIn:{p}:CalendarUrl"] = p == "Google" ? dav?.Url + "/dav/" : "",
            [$"SignIn:{p}:ContactsUrl"] = "",
        }).ToDictionary();

    private static SignInAttempt Attempt(CoreFixture fixture, bool calendars = false, string provider = "google") =>
        new(fixture.UserId, provider, calendars, "state", "verifier");

    private static Task<Guid> FinishAsync(CoreFixture fixture, bool calendars = false, string provider = "google") =>
        fixture.Get<SignInService>().FinishAsync(Attempt(fixture, calendars, provider), "the-code", Back, fixture.Ct);

    private static async Task RefusedAsync(string expected, Func<Task> action) =>
        Assert.Contains(expected, (await Assert.ThrowsAnyAsync<RuleException>(action)).Message, StringComparison.Ordinal);

    [Fact]
    public async Task Browser_goes_to_the_provider_with_the_right_request()
    {
        await using var fixture = await CoreFixture.CreateAsync(Settings());
        var service = fixture.Get<SignInService>();
        var (address, attempt) = service.Start(fixture.UserId, "google", false, Back)!.Value;
        var query = HttpUtility.ParseQueryString(address.Query);
        Assert.Equal("accounts.google.com", address.Host);
        Assert.Equal((Back, "code", attempt.State, "S256", "offline"),
            (query["redirect_uri"], query["response_type"], query["state"], query["code_challenge_method"], query["access_type"]));
        Assert.Equal(Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(attempt.Verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_'),
            query["code_challenge"]);
        Assert.Contains("https://mail.google.com/", query["scope"], StringComparison.Ordinal);
        Assert.DoesNotContain("calendar", query["scope"], StringComparison.Ordinal);
        Assert.NotEqual(attempt.State, service.Start(fixture.UserId, "google", true, Back)!.Value.Attempt.State);

        Assert.StartsWith("https://login.microsoftonline.com/common/oauth2/v2.0/authorize?",
            service.Start(fixture.UserId, "microsoft", false, Back)!.Value.Address.AbsoluteUri, StringComparison.Ordinal);
        Assert.Null(service.Start(fixture.UserId, "microsoft", true, Back));
        Assert.Null(service.Start(fixture.UserId, "other", false, Back));

        await using var off = await CoreFixture.CreateAsync();
        Assert.Null(off.Get<SignInService>().Start(off.UserId, "google", false, Back));
        Assert.Empty(off.Get<IOptions<ProviderSignInOptions>>().Value.Configured(false));
        await RefusedAsync("turned off", () => FinishAsync(off));
    }

    [Fact]
    public async Task Half_a_configuration_is_refused()
    {
        await using var fixture = await CoreFixture.CreateAsync(new() { ["SignIn:Google:ClientId"] = "x" });
        Assert.Throws<OptionsValidationException>(() => fixture.Get<IOptions<ProviderSignInOptions>>().Value);
    }

    [Fact]
    public async Task Mail_account_works_with_tokens_only()
    {
        using var imap = new FakeImapServer();
        using var smtp = new FakeSmtpServer();
        imap.Inbox.Add(new(1, DateTimeOffset.UtcNow, "Hello"));
        await using var fixture = await CoreFixture.CreateAsync(Settings(imap, smtp));
        fixture.Clock.Now = DateTimeOffset.UtcNow;
        var id = await FinishAsync(fixture);

        Assert.Equal(("the-code", "verifier", "hush", Back), _provider.Requests.Single() is var r
            ? (r["code"], r["code_verifier"], r["client_secret"], r["redirect_uri"]) : default);
        var account = await fixture.AccountAsync(id);
        Assert.Equal((FakeServer.User, "Google", false, ""), (account.EmailAddress, account.DisplayName, account.SendEnabled, account.IncomingPasswordProtected));
        var login = await fixture.Db.ExternalLogins.AsNoTracking().SingleAsync();
        Assert.DoesNotContain("refresh-1", login.RefreshTokenProtected, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeServer.Token, login.AccessTokenProtected, StringComparison.Ordinal);
        Assert.Equal(SyncOutcome.Success, await fixture.Get<MailSyncService>().SyncAsync(id, fixture.Ct));
        Assert.Equal("Hello", (await fixture.MessagesAsync()).Single().Subject);

        // Whatever the form says, the tokens stay with the provider.
        var service = fixture.Get<MailAccountService>();
        var input = MailAccountInput.From((await service.FindAsync(fixture.UserId, id, fixture.Ct))!);
        Assert.Equal("google", input.SignedInWith);
        (input.IncomingHost, input.SmtpHost, input.SmtpUsername, input.SendEnabled, input.DisplayName) = ("evil.example.com", "evil.example.com", "x", true, "Mine");
        Assert.Empty(await service.SaveAsync(fixture.UserId, id, input, fixture.Ct));
        account = await fixture.AccountAsync(id);
        Assert.Equal(("127.0.0.1", "127.0.0.1", null, "Mine"), (account.IncomingHost, account.SmtpHost, account.SmtpUsername, account.DisplayName));
        Assert.Empty(await service.TestAsync(fixture.UserId, id, input, fixture.Ct));
        await fixture.Get<MailSender>().SendAsync(fixture.UserId,
            new SendRequest { AccountId = id, To = ["ann@example.org"], Subject = "x", Body = "y", ClientName = "" }, fixture.Ct);
        Assert.Single(smtp.Messages);

        // Signing in again keeps the account. Removing it also removes the tokens.
        Assert.Equal(id, await FinishAsync(fixture));
        Assert.Equal(1, await fixture.Db.ExternalLogins.CountAsync());
        Assert.True(await service.DeleteAsync(fixture.UserId, id, fixture.Ct));
        Assert.Equal(0, await fixture.Db.ExternalLogins.CountAsync());
    }

    [Fact]
    public async Task Tokens_are_renewed_once_and_rotated()
    {
        await using var fixture = await CoreFixture.CreateAsync(Settings());
        await FinishAsync(fixture);
        var login = (await fixture.Db.ExternalLogins.AsNoTracking().SingleAsync()).Id;
        var tokens = fixture.Get<AccessTokens>();
        Assert.Equal("good-token-1", await tokens.GetAsync(login, fixture.Ct));
        Assert.Single(_provider.Requests);

        fixture.Clock.Now = fixture.Clock.Now.AddMinutes(59);
        (_provider.Answer["access_token"], _provider.Answer["refresh_token"]) = ("good-token-2", "refresh-2");
        Assert.All(await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => tokens.GetAsync(login, fixture.Ct))), t => Assert.Equal("good-token-2", t));
        Assert.Equal(("refresh_token", "refresh-1", 2), (_provider.Requests.Last()["grant_type"], _provider.Requests.Last()["refresh_token"], _provider.Requests.Count));

        // Google does not send a new refresh token, so the last one stays.
        _provider.Answer.Remove("refresh_token");
        foreach (var _ in new int[2])
        {
            fixture.Clock.Now = fixture.Clock.Now.AddHours(2);
            await tokens.GetAsync(login, fixture.Ct);
            Assert.Equal("refresh-2", _provider.Requests.Last()["refresh_token"]);
        }

        fixture.Clock.Now = fixture.Clock.Now.AddHours(2);
        _provider.Raw = "<html>";
        await RefusedAsync("could not be reached", () => tokens.GetAsync(login, fixture.Ct));
        _provider.Raw = "{}";
        await RefusedAsync("refused the sign-in", () => tokens.GetAsync(login, fixture.Ct));
        _provider.Raw = null;
        _provider.Answer["error"] = "invalid_grant";
        await RefusedAsync("expired or was withdrawn", () => tokens.GetAsync(login, fixture.Ct));
        var account = (await fixture.Db.MailAccounts.AsNoTracking().SingleAsync()).Id;
        await fixture.Get<MailSyncService>().SyncAsync(account, fixture.Ct);
        Assert.Contains("Sign in again", (await fixture.AccountAsync(account)).LastError, StringComparison.Ordinal);
        await RefusedAsync("no longer exists", () => tokens.GetAsync(Guid.NewGuid(), fixture.Ct));
    }

    [Fact]
    public async Task Microsoft_account_uses_the_sign_in_name_and_its_own_servers()
    {
        _provider.Identify(new { email = "alias@example.com", preferred_username = "User@Example.com", tid = "9188040d-6c67-4c5b-b112-36a304b66dad" });
        _provider.Answer["scope"] = "https://outlook.office.com/IMAP.AccessAsUser.All";
        await using var fixture = await CoreFixture.CreateAsync(Settings());
        var account = await fixture.AccountAsync(await FinishAsync(fixture, provider: "microsoft"));
        Assert.Equal(("user@example.com", "smtp-mail.outlook.com"), (account.EmailAddress, account.SmtpHost));
    }

    [Fact]
    public async Task Refused_mailbox_is_explained()
    {
        using var imap = new FakeImapServer();
        _provider.Answer["access_token"] = "bad";
        await using var fixture = await CoreFixture.CreateAsync(Settings(imap));
        var id = await FinishAsync(fixture);
        await fixture.Get<MailSyncService>().SyncAsync(id, fixture.Ct);
        Assert.Contains("IMAP is turned on", (await fixture.AccountAsync(id)).LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Incomplete_answers_add_nothing()
    {
        await using var fixture = await CoreFixture.CreateAsync(Settings());
        _provider.Answer["scope"] = "openid email";
        await RefusedAsync("tick all boxes", () => FinishAsync(fixture));
        _provider.Answer.Remove("scope");
        foreach (var token in new[] { null, "x", "x.!.x", "x.W10.x" })
        {
            _provider.Answer["id_token"] = token;
            await RefusedAsync("which e-mail address", () => FinishAsync(fixture));
        }

        _provider.Identify(new { email = 5 });
        await RefusedAsync("which e-mail address", () => FinishAsync(fixture));
        _provider.Identify(new { email = FakeServer.User });
        _provider.Answer.Remove("refresh_token");
        await RefusedAsync("lasting access", () => FinishAsync(fixture));
        fixture.Db.ChangeTracker.Clear();
        _provider.Answer["refresh_token"] = "r";
        for (var i = 0; i < MailAccountService.MaxAccountsPerUser; i++)
        {
            fixture.Db.MailAccounts.Add(new MailAccount { Id = Guid.NewGuid(), UserId = fixture.UserId });
            if (i < DavAccountService.MaxAccountsPerUser)
            {
                fixture.Db.DavAccounts.Add(new DavAccount { Id = Guid.NewGuid(), UserId = fixture.UserId });
            }
        }

        await fixture.Db.SaveChangesAsync();
        await RefusedAsync("at most", () => FinishAsync(fixture));
        await RefusedAsync("at most", () => FinishAsync(fixture, calendars: true));
        Assert.Equal(0, await fixture.Db.ExternalLogins.CountAsync());
    }

    [Fact]
    public async Task Calendars_work_with_tokens_only()
    {
        await using var dav = await FakeDavServer.StartAsync();
        dav.Put("work", "a.ics", Ics.Event("a", "DTSTART:20260504T090000Z\nSUMMARY:Found"));
        await using var fixture = await CoreFixture.CreateAsync(Settings(dav: dav));
        var id = await FinishAsync(fixture, calendars: true);
        var service = fixture.Get<DavAccountService>();
        var input = DavAccountInput.From((await service.FindAsync(fixture.UserId, id, fixture.Ct))!);
        Assert.Equal(("google", FakeServer.User, 2), (input.SignedInWith, input.EmailAddress, input.Collections.Count));
        input.ServerUrl = "https://evil.example.com";
        input.TimeZone = "Europe/Amsterdam";
        Assert.Empty((await service.SaveAsync(fixture.UserId, id, input, fixture.Ct)).Errors);
        Assert.StartsWith(dav.Url, (await fixture.Db.DavAccounts.AsNoTracking().SingleAsync()).ServerUrl, StringComparison.Ordinal);

        // Several calendars at once, while the token has to be renewed.
        fixture.Clock.Now = fixture.Clock.Now.AddHours(2);
        var from = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        var found = await fixture.Get<CalendarReader>().SearchAsync(fixture.UserId, new EventQuery { FromUtc = from, ToUtc = from.AddDays(9) }, fixture.Ct);
        Assert.Equal("Found", Assert.Single(found.Entries).Title);
        Assert.Empty(found.Problems);
        Assert.Equal(2, _provider.Requests.Count);
        Assert.Equal(id, await FinishAsync(fixture, calendars: true));

        _provider.Answer["access_token"] = "bad";
        await RefusedAsync("Sign in again", () => FinishAsync(fixture, calendars: true));
        Assert.Equal(1, await fixture.Db.DavAccounts.CountAsync());
        Assert.True(await service.DeleteAsync(fixture.UserId, id, fixture.Ct));
        Assert.Equal(0, await fixture.Db.ExternalLogins.CountAsync());
    }

    [Fact]
    public async Task Calendars_also_work_without_access_to_contacts()
    {
        await using var dav = await FakeDavServer.StartAsync();
        await using var contacts = await FakeDavServer.StartAsync();
        contacts.Intercept = c =>
        {
            c.Response.StatusCode = 403;
            return Task.FromResult(true);
        };
        var settings = Settings(dav: dav);
        settings["SignIn:Google:ContactsUrl"] = contacts.Url;
        await using var fixture = await CoreFixture.CreateAsync(settings);
        await FinishAsync(fixture, calendars: true);
        Assert.NotEmpty(contacts.Requests);
        Assert.Equal(2, await fixture.Db.DavCollections.CountAsync());
    }

    [Fact]
    public async Task Portal_signs_in_and_only_accepts_its_own_answers()
    {
        await using var dav = await FakeDavServer.StartAsync();
        using var portal = new PortalFixture(Settings(dav: dav).ToDictionary(s => s.Key, s => s.Value!));
        var browser = await portal.SignedInAsync();
        Assert.Contains("Sign in with Microsoft", await browser.TextAsync("/"), StringComparison.Ordinal);
        Assert.DoesNotContain("Sign in with Microsoft", await browser.TextAsync("/Calendars"), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync("/SignIn/Start?provider=other")).StatusCode);

        async Task<string> StateAsync(bool calendars = false)
        {
            var start = await browser.GetAsync($"/SignIn/Start?provider=google&calendars={calendars}");
            Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
            return HttpUtility.ParseQueryString(start.Headers.Location!.Query)["state"]!;
        }

        async Task<string> BackAsync(string query) =>
            (await browser.GetAsync("/SignIn/Callback?" + query)).Headers.Location!.OriginalString;

        Assert.Equal("/", await BackAsync("code=x&state=y"));
        Assert.Contains("not valid any more", await browser.TextAsync("/"), StringComparison.Ordinal);
        await StateAsync();
        Assert.Equal("/", await BackAsync("code=x&state=wrong"));
        Assert.Empty(_provider.Requests);
        Assert.Equal("/", await BackAsync("error=access_denied&state=" + await StateAsync()));
        Assert.Contains("cancelled", await browser.TextAsync("/"), StringComparison.Ordinal);

        var state = await StateAsync();
        var edit = await BackAsync("code=x&state=" + state);
        Assert.StartsWith("/Accounts/Edit/", edit, StringComparison.Ordinal);
        Assert.Equal("/", await BackAsync("code=x&state=" + state));
        var page = await browser.TextAsync(edit);
        Assert.Contains("You signed in with Google", page, StringComparison.Ordinal);
        Assert.DoesNotContain("type=\"password\"", page, StringComparison.Ordinal);
        Assert.Contains("Sign in again", await browser.TextAsync("/"), StringComparison.Ordinal);

        edit = await BackAsync("code=x&state=" + await StateAsync(calendars: true));
        Assert.StartsWith("/Calendars/Edit/", edit, StringComparison.Ordinal);
        page = await browser.TextAsync(edit);
        Assert.Contains("data-detect", page, StringComparison.Ordinal);
        Assert.DoesNotContain("type=\"password\"", page, StringComparison.Ordinal);
        Assert.Contains("Sign in again", await browser.TextAsync("/Calendars"), StringComparison.Ordinal);

        _provider.Answer["error"] = "invalid_client";
        Assert.Equal("/Calendars", await BackAsync("code=x&state=" + await StateAsync(calendars: true)));
        Assert.Contains("refused the sign-in", await browser.TextAsync("/Calendars"), StringComparison.Ordinal);
    }
}
