using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Text.RegularExpressions;
using EMailCP.Core.Data;
using EMailCP.Core.Mail;
using EMailCP.Core.Security;
using EMailCP.Tests.Fakes;
using EMailCP.Web;
using EMailCP.Web.Cli;
using EMailCP.Web.OAuth;
using EMailCP.Web.Workers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OtpNet;

namespace EMailCP.Tests;

public sealed partial class PortalTests
{
    [Theory]
    [InlineData("/")]
    [InlineData("/Accounts/Edit")]
    [InlineData("/Calendars")]
    [InlineData("/Calendars/Edit")]
    [InlineData("/Apps")]
    [InlineData("/Activity")]
    [InlineData("/Security")]
    public async Task Every_page_needs_a_signed_in_user(string path)
    {
        using var portal = new PortalFixture();
        using var response = await portal.NewBrowser().GetAsync(path);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("/Login", response.Headers.Location!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sign_in_and_out()
    {
        using var portal = new PortalFixture();
        var browser = await portal.SignedInAsync();
        Assert.Contains("http://localhost/mcp", await browser.TextAsync("/"), StringComparison.Ordinal);
        Assert.Contains("No AI client has tried", await browser.TextAsync("/Activity"), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Redirect, (await browser.GetAsync("/Login")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await browser.GetAsync("/Logout")).StatusCode);

        await browser.PostAsync("/", [], "/Logout");
        Assert.Equal(HttpStatusCode.Redirect, (await browser.GetAsync("/")).StatusCode);

        var other = portal.NewBrowser();
        var wrong = await (await other.LoginAsync("bas", "wrong password!")).Content.ReadAsStringAsync();
        var unknown = await (await other.LoginAsync("nobody", "wrong password!")).Content.ReadAsStringAsync();
        Assert.Contains("not correct", wrong, StringComparison.Ordinal);
        Assert.Contains("not correct", unknown, StringComparison.Ordinal);
        Assert.Contains("Enter your password", await (await other.LoginAsync("bas", "")).Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var outside = await other.LoginAsync("bas", PortalFixture.Password, "https://evil.example.com/");
        Assert.Equal("/", outside.Headers.Location!.OriginalString);
        await other.PostAsync("/", [], "/Logout");
        var inside = await other.LoginAsync("bas", PortalFixture.Password, "/Security");
        Assert.Equal("/Security", inside.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Disabled_user_cannot_sign_in()
    {
        using var portal = new PortalFixture();
        await portal.SignedInAsync();
        await portal.InScopeAsync<UserAdminService, string?>(s => s.SetDisabledAsync("bas", true));

        var response = await portal.NewBrowser().LoginAsync("bas", PortalFixture.Password);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Posts_without_anti_forgery_token_are_refused()
    {
        using var portal = new PortalFixture();
        using var content = new FormUrlEncodedContent(new Dictionary<string, string> { ["UserName"] = "bas", ["Password"] = "x" });
        using var response = await portal.CreateDefaultClient().PostAsync(new Uri("/Login", UriKind.Relative), content);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Request refused", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Two_factor_from_setup_to_removal()
    {
        var clock = new TestClock { Now = DateTimeOffset.UtcNow };
        using var portal = new PortalFixture { Configure = s => s.AddSingleton<TimeProvider>(clock) };
        var browser = await portal.SignedInAsync();
        string NextCode(string key)
        {
            clock.Now = clock.Now.AddSeconds(30);
            return new Totp(Base32Encoding.ToBytes(key)).ComputeTotp(clock.Now.UtcDateTime);
        }

        await browser.PostAsync("/Security", [], "/Security?handler=SetupTotp");
        var page = await browser.TextAsync("/Security?setup=true");
        Assert.Contains("data:image/png;base64,", page, StringComparison.Ordinal);
        var key = Key().Match(page).Groups[1].Value.Replace(" ", "", StringComparison.Ordinal);

        var wrong = await browser.PostAsync("/Security", new() { ["code"] = "000000" }, "/Security?handler=EnableTotp");
        Assert.Contains("not valid", await wrong.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        await browser.PostAsync("/Security", new() { ["code"] = NextCode(key) }, "/Security?handler=EnableTotp");
        Assert.Contains("Two-factor authentication is on", await browser.TextAsync("/Security"), StringComparison.Ordinal);

        // The password alone is no longer enough.
        var second = portal.NewBrowser();
        Assert.Contains("/Login", (await second.GetAsync("/LoginTotp")).Headers.Location!.ToString(), StringComparison.Ordinal);
        var step = await second.LoginAsync("bas", PortalFixture.Password, "/Apps");
        Assert.Equal("/LoginTotp?ReturnUrl=%2FApps", step.Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.Redirect, (await second.GetAsync("/")).StatusCode);
        var code = NextCode(key);
        Assert.Contains("Enter the code", await (await second.PostAsync("/LoginTotp", [])).Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Contains("not valid", await (await second.PostAsync("/LoginTotp", new() { ["Code"] = "000000" })).Content.ReadAsStringAsync(), StringComparison.Ordinal);
        var done = await second.PostAsync("/LoginTotp", new() { ["Code"] = code, ["returnUrl"] = "/Apps" });
        Assert.Equal("/Apps", done.Headers.Location!.OriginalString);

        // A code that was just used, for example read over someone's shoulder, is worthless.
        var third = portal.NewBrowser();
        await third.LoginAsync("bas", PortalFixture.Password);
        Assert.Equal(HttpStatusCode.OK, (await third.PostAsync("/LoginTotp", new() { ["Code"] = code })).StatusCode);

        var refused = await browser.PostAsync("/Security", new() { ["password"] = "wrong" }, "/Security?handler=DisableTotp");
        Assert.Contains("not correct", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        await browser.PostAsync("/Security", new() { ["password"] = PortalFixture.Password }, "/Security?handler=DisableTotp");
        Assert.Contains("Two-factor authentication is off", await browser.TextAsync("/Security"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Post_to_code_page_without_password_step_goes_back_to_login()
    {
        using var portal = new PortalFixture();
        var browser = portal.NewBrowser();
        var response = await browser.PostAsync("/Login", new() { ["Code"] = "123456" }, "/LoginTotp");
        Assert.Contains("/Login", response.Headers.Location!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Password_change()
    {
        using var portal = new PortalFixture();
        var browser = await portal.SignedInAsync();
        async Task<HttpResponseMessage> Change(string current, string next, string repeat) => await browser.PostAsync("/Security",
            new() { ["current"] = current, ["replacement"] = next, ["repeat"] = repeat }, "/Security?handler=Password");

        Assert.Contains("twice", await (await Change(PortalFixture.Password, "brand new password", "typo")).Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Contains("not correct", await (await Change("wrong", "brand new password", "brand new password")).Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Contains("at least 12", await (await Change(PortalFixture.Password, "short", "short")).Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Redirect, (await Change(PortalFixture.Password, "brand new password", "brand new password")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await portal.NewBrowser().LoginAsync("bas", "brand new password")).StatusCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Password_change_disconnects_ai_clients_when_asked(bool disconnect)
    {
        using var portal = new PortalFixture();
        var browser = await portal.SignedInAsync();
        await using var client = await portal.ConnectAsync(browser);
        var fields = new Dictionary<string, string>
        {
            ["current"] = PortalFixture.Password, ["replacement"] = "brand new password", ["repeat"] = "brand new password",
        };
        if (disconnect)
        {
            fields["disconnect"] = "true";
        }

        await browser.PostAsync("/Security", fields, "/Security?handler=Password");

        Assert.Equal(disconnect, (await browser.TextAsync("/Apps")).Contains("No AI client", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Guessing_from_one_address_blocks_that_address_and_not_the_user()
    {
        using var portal = new PortalFixture();
        await portal.SignedInAsync();
        var guesser = portal.NewBrowser();
        for (var i = 1; i < SignInThrottle.Attempts; i++)
        {
            await guesser.LoginAsync("bas", "wrong password!");
        }

        // Even the right password, and in the same words for a name that does not exist.
        Assert.Contains("Too many attempts", await (await guesser.LoginAsync("BAS", PortalFixture.Password)).Content.ReadAsStringAsync(), StringComparison.Ordinal);
        for (var i = 0; i < SignInThrottle.Attempts; i++)
        {
            await guesser.LoginAsync("nobody", "wrong password!");
        }

        Assert.Contains("Too many attempts", await (await guesser.LoginAsync("nobody", "wrong password!")).Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Null(await portal.InScopeAsync<AppDbContext, DateTimeOffset?>(db => db.Users.Select(u => u.LockoutEnd).SingleAsync()));
    }

    [Fact]
    public async Task Guessed_codes_weigh_more_than_guessed_passwords()
    {
        using var portal = new PortalFixture();
        await portal.SignedInAsync();
        await portal.InScopeAsync<Microsoft.AspNetCore.Identity.UserManager<AppUser>, bool>(async users =>
        {
            var user = (await users.FindByNameAsync("bas"))!;
            await users.ResetAuthenticatorKeyAsync(user);
            return (await users.SetTwoFactorEnabledAsync(user, true)).Succeeded;
        });
        var guesser = portal.NewBrowser();
        await guesser.LoginAsync("bas", PortalFixture.Password);
        for (var i = 0; i < SignInThrottle.Attempts; i++)
        {
            await guesser.PostAsync("/LoginTotp", new() { ["Code"] = "abcdef" });
        }

        Assert.Contains("Too many attempts", await (await guesser.PostAsync("/LoginTotp", new() { ["Code"] = "abcdef" })).Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(50, await portal.InScopeAsync<AppDbContext, int>(db => db.Users.Select(u => u.AccessFailedCount).SingleAsync()));
    }

    [Theory]
    [InlineData("2001:db8:1:2::1", "2001:db8:1:2:ffff::9", true)]
    [InlineData("2001:db8:1:2::1", "2001:db8:1:3::1", false)]
    [InlineData("::ffff:192.0.2.1", "192.0.2.1", true)]
    [InlineData("192.0.2.1", "192.0.2.2", false)]
    public void Visitors_are_counted_per_address_or_ipv6_network(string a, string b, bool same)
    {
        Assert.Equal(same, ClientAddress.Of(System.Net.IPAddress.Parse(a)) == ClientAddress.Of(System.Net.IPAddress.Parse(b)));
        Assert.Equal("unknown", ClientAddress.Of(null));
    }

    private sealed class BrokenHasher : Microsoft.AspNetCore.Identity.IPasswordHasher<AppUser>
    {
        public string HashPassword(AppUser user, string password) => throw new InvalidOperationException("secret detail");

        public Microsoft.AspNetCore.Identity.PasswordVerificationResult VerifyHashedPassword(AppUser user, string hashedPassword, string providedPassword) =>
            throw new InvalidOperationException("secret detail");
    }

    [Fact]
    public async Task Crash_page_keeps_the_security_headers_and_the_details()
    {
        using var portal = new PortalFixture { Configure = s => s.AddSingleton<Microsoft.AspNetCore.Identity.IPasswordHasher<AppUser>, BrokenHasher>() };
        using var response = await portal.NewBrowser().LoginAsync("nobody", "some password");

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Contains("frame-ancestors 'none'", response.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
        Assert.DoesNotContain("secret detail", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Mail_account_from_adding_to_removal()
    {
        using var imap = new FakeImapServer();
        imap.Inbox.Add(new(1, DateTimeOffset.UtcNow, "Hello"));
        using var portal = new PortalFixture();
        var browser = await portal.SignedInAsync();
        var form = new Dictionary<string, string>
        {
            ["Input.DisplayName"] = "Work <1>", ["Input.EmailAddress"] = FakeServer.User, ["Input.Protocol"] = "Imap",
            ["Input.IncomingHost"] = "127.0.0.1", ["Input.IncomingPort"] = $"{imap.Port}", ["Input.IncomingSecurity"] = "None",
            ["Input.IncomingUsername"] = FakeServer.User, ["Input.IncomingPassword"] = FakeServer.Password, ["Input.Folders"] = "INBOX",
            ["Input.SmtpPort"] = "465", ["Input.SmtpSecurity"] = "Tls", ["Input.IsEnabled"] = "true",
            ["Input.CheckIntervalMinutes"] = "10", ["Input.RetentionDays"] = "3",
        };

        var tested = await browser.PostAsync("/Accounts/Edit", form, "/Accounts/Edit?handler=Test");
        var html = await tested.Content.ReadAsStringAsync();
        Assert.Contains("The connection works", html, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeServer.Password, html, StringComparison.Ordinal);
        var invalid = await browser.PostAsync("/Accounts/Edit", new(form) { ["Input.RetentionDays"] = "900" });
        Assert.Equal(HttpStatusCode.OK, invalid.StatusCode);
        var noPassword = await browser.PostAsync("/Accounts/Edit", new(form) { ["Input.IncomingPassword"] = "" });
        Assert.Contains("Enter the password", await noPassword.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.Redirect, (await browser.PostAsync("/Accounts/Edit", form)).StatusCode);
        var id = await portal.InScopeAsync<AppDbContext, Guid>(db => db.MailAccounts.Select(a => a.Id).SingleAsync());
        var index = await browser.TextAsync("/");
        Assert.Contains("kept for 3 days", index, StringComparison.Ordinal);
        Assert.Contains("every 10 minutes", index, StringComparison.Ordinal);
        Assert.Contains("not yet", index, StringComparison.Ordinal);

        await browser.PostAsync("/", [], $"/?handler=Check&id={id}");
        index = await browser.TextAsync("/");
        Assert.Contains("1 messages in the cache", index, StringComparison.Ordinal);
        Assert.Contains("just now", index, StringComparison.Ordinal);

        html = await browser.TextAsync($"/Accounts/Edit/{id}");
        Assert.DoesNotContain(FakeServer.Password, html, StringComparison.Ordinal);
        Assert.Contains("Edit account", html, StringComparison.Ordinal);

        // Another user sees and changes nothing.
        var eve = await portal.SignedInAsync("eve");
        Assert.Equal(HttpStatusCode.NotFound, (await eve.GetAsync($"/Accounts/Edit/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await eve.PostAsync("/", [], $"/?handler=Delete&id={id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await eve.PostAsync("/", [], $"/?handler=Check&id={id}")).StatusCode);

        imap.Dispose();
        await browser.PostAsync("/", [], $"/?handler=Check&id={id}");
        Assert.Contains("could not be reached", await browser.TextAsync("/"), StringComparison.Ordinal);
        await portal.InScopeAsync<AppDbContext, int>(db => db.MailAccounts.ExecuteUpdateAsync(
            s => s.SetProperty(a => a.IsEnabled, false).SetProperty(a => a.LastCheckUtc, DateTime.UtcNow.AddMinutes(-10))));
        index = await browser.TextAsync("/");
        Assert.Contains("10 min ago", index, StringComparison.Ordinal);
        Assert.Contains("Paused", index, StringComparison.Ordinal);
        await portal.InScopeAsync<AppDbContext, int>(db => db.MailAccounts.ExecuteUpdateAsync(
            s => s.SetProperty(a => a.LastCheckUtc, new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc))));
        Assert.Contains("2026-01-02 03:04 UTC", await browser.TextAsync("/"), StringComparison.Ordinal);

        await browser.PostAsync("/", [], $"/?handler=Delete&id={id}");
        Assert.Contains("No accounts yet", await browser.TextAsync("/"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pages_have_no_inline_styles_because_the_security_policy_blocks_them()
    {
        using var portal = new PortalFixture();
        Assert.DoesNotContain("style=", await portal.NewBrowser().TextAsync("/Login"), StringComparison.Ordinal);
        var browser = await portal.SignedInAsync();
        foreach (var page in new[] { "/", "/Accounts/Edit", "/Calendars", "/Calendars/Edit", "/Apps", "/Activity", "/Security" })
        {
            Assert.DoesNotContain("style=", await browser.TextAsync(page), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Pages_show_every_state_correctly()
    {
        using var smtp = new FakeSmtpServer { RejectRecipient = "nobody@example.org" };
        using var portal = new PortalFixture();
        var browser = await portal.SignedInAsync();
        var input = CoreFixture.Input(110, IncomingProtocol.Pop3, smtp.Port);
        (input.CheckIntervalMinutes, input.RetentionDays, input.Folders) = (1, 1, "");
        var id = await portal.AddAccountAsync("bas", input);
        Assert.True(portal.Services.GetRequiredService<SyncLocks>().TryEnter(id));

        await browser.PostAsync("/", [], $"/?handler=Check&id={id}");
        var index = await browser.TextAsync("/");
        Assert.Contains("already being checked", index, StringComparison.Ordinal);
        Assert.Contains("POP3", index, StringComparison.Ordinal);
        Assert.Contains("AI can read and send", index, StringComparison.Ordinal);
        Assert.Contains("kept for 1 day.", index, StringComparison.Ordinal);
        Assert.Contains("every 1 minute.", index, StringComparison.Ordinal);

        await using var client = await portal.ConnectAsync(browser, allowSend: true, name: new string('n', 200));
        var apps = await browser.TextAsync("/Apps");
        Assert.Contains("Read and send", apps, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('n', 81), apps, StringComparison.Ordinal);

        var result = await client.CallToolAsync("send_message", new Dictionary<string, object?>
        {
            ["accountId"] = id.ToString(), ["to"] = new[] { "nobody@example.org" }, ["body"] = "x", ["subject"] = "Lost",
            ["cc"] = Array.Empty<string>(), ["bcc"] = Array.Empty<string>(),
        });
        Assert.True(result.IsError);
        Assert.Contains("Not sent. The mail server refused the recipient nobody@example.org", await browser.TextAsync("/Activity"), StringComparison.Ordinal);

        var failed = await browser.PostAsync($"/Accounts/Edit/{id}", new()
        {
            ["Input.DisplayName"] = "x", ["Input.EmailAddress"] = "x@example.com", ["Input.Protocol"] = "Pop3", ["Input.IncomingHost"] = "127.0.0.1",
            ["Input.IncomingPort"] = "1", ["Input.IncomingSecurity"] = "None", ["Input.IncomingUsername"] = "x", ["Input.IncomingPassword"] = "x",
            ["Input.SmtpPort"] = "25", ["Input.SmtpSecurity"] = "None", ["Input.CheckIntervalMinutes"] = "5", ["Input.RetentionDays"] = "2",
        }, $"/Accounts/Edit/{id}?handler=Test");
        Assert.Contains("could not be reached", await failed.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Worker_checks_due_accounts_by_itself()
    {
        using var imap = new FakeImapServer();
        imap.Inbox.Add(new(1, DateTimeOffset.UtcNow, "Hello"));
        using var portal = new PortalFixture();
        await portal.SignedInAsync();
        await portal.AddAccountAsync("bas", CoreFixture.Input(imap.Port));

        await portal.Services.GetServices<IHostedService>().OfType<MailSyncWorker>().Single().RunOnceAsync(default);

        Assert.Equal(1, await portal.InScopeAsync<AppDbContext, int>(db => db.Messages.CountAsync()));
    }

    [Fact]
    public async Task Responses_carry_security_headers_and_health_is_public()
    {
        using var portal = new PortalFixture(new() { ["App:PublicUrl"] = "https://mail.example.com" });
        using var client = portal.CreateDefaultClient();
        using var health = await client.GetAsync(new Uri("/health", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);

        using var login = await client.GetAsync(new Uri("/Login", UriKind.Relative));
        Assert.Contains("form-action 'self'", login.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        Assert.Equal("DENY", login.Headers.GetValues("X-Frame-Options").Single());
        Assert.True(login.Headers.Contains("Strict-Transport-Security"));
        Assert.All(login.Headers.GetValues("Set-Cookie"), c => Assert.Contains("secure", c, StringComparison.OrdinalIgnoreCase));

        using var missing = await client.GetAsync(new Uri("/missing", UriKind.Relative));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Contains("Something went wrong", await client.GetStringAsync(new Uri("/Error", UriKind.Relative)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Password_guessing_is_slowed_down()
    {
        using var portal = new PortalFixture(new() { ["App:LoginAttemptsPerMinute"] = "2" });
        var browser = portal.NewBrowser();
        await browser.LoginAsync("bas", "wrong password!");
        await browser.LoginAsync("bas", "wrong password!");
        Assert.Equal(HttpStatusCode.TooManyRequests, (await browser.LoginAsync("bas", "wrong password!")).StatusCode);
    }

    [GeneratedRegex("id=\"totp-key\">([A-Z2-7 ]+)<")]
    private static partial Regex Key();
}

public sealed class PublicAddressTests
{
    [Theory]
    [InlineData("localhost:8080", "", "/", HttpStatusCode.Redirect)]
    [InlineData("127.0.0.1:8080", "", "/", HttpStatusCode.Redirect)]
    [InlineData("mail.example.com", "", "/", HttpStatusCode.MisdirectedRequest)]
    [InlineData("127.0.0.1:8080", "mail.example.com", "/", HttpStatusCode.MisdirectedRequest)]
    [InlineData("10.0.0.5:8080", "", "/health", HttpStatusCode.OK)]
    public async Task Forgotten_public_address_is_explained(string host, string forwarded, string path, HttpStatusCode expected)
    {
        using var portal = new PortalFixture();
        using var response = await GetAsync(portal, host, forwarded, path);

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(expected == HttpStatusCode.MisdirectedRequest,
            (await response.Content.ReadAsStringAsync()).Contains("App__PublicUrl", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Redirects_use_the_configured_address_whatever_the_proxy_sends()
    {
        using var portal = new PortalFixture(new() { ["App:PublicUrl"] = "https://mail.example.com" });
        using var response = await GetAsync(portal, "127.0.0.1:8080", "evil.example.com", "/");

        Assert.StartsWith("https://mail.example.com/Login", response.Headers.Location!.ToString(), StringComparison.Ordinal);
    }

    private static async Task<HttpResponseMessage> GetAsync(PortalFixture portal, string host, string forwarded, string path)
    {
        using var client = portal.CreateDefaultClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Host = host;
        if (forwarded.Length > 0)
        {
            request.Headers.Add("X-Forwarded-Host", forwarded);
        }

        return await client.SendAsync(request);
    }
}

public sealed class WorkerTests
{
    private sealed class CountingLogger<T> : ILogger<T>
    {
        public TaskCompletionSource Logged { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error)
            {
                Logged.TrySetResult();
            }
        }
    }

    [Fact]
    public async Task Workers_survive_a_failing_round()
    {
        // Without services every round fails.
        await using var empty = new ServiceCollection().BuildServiceProvider();
        var scopes = empty.GetRequiredService<IServiceScopeFactory>();
        var syncLog = new CountingLogger<MailSyncWorker>();
        var maintenanceLog = new CountingLogger<MaintenanceWorker>();
        using var sync = new MailSyncWorker(scopes, Microsoft.Extensions.Options.Options.Create(new EMailCP.Core.Mail.MailOptions()), syncLog);
        using var maintenance = new MaintenanceWorker(scopes, TimeProvider.System, maintenanceLog);

        foreach (var (worker, logged) in new (BackgroundService, Task)[] { (sync, syncLog.Logged.Task), (maintenance, maintenanceLog.Logged.Task) })
        {
            await worker.StartAsync(default);
            await logged.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(worker.ExecuteTask!.IsFaulted);
            await worker.StopAsync(default);
        }
    }
}

public sealed class ConfigurationTests
{
    private static AppOptions Load(params (string Key, string Value)[] settings) => AppOptions.Load(new ConfigurationBuilder()
        .AddInMemoryCollection(settings.Select(s => KeyValuePair.Create("App:" + s.Key, (string?)s.Value))).Build());

    [Fact]
    public void Accepts_sensible_settings()
    {
        var options = Load(("PublicUrl", "https://mail.example.com/"), ("TrustedProxies", "10.0.0.1, 172.16.0.0/12"));
        Assert.Equal("https://mail.example.com/mcp", options.McpUrl);
        Assert.True(options.IsHttps);
        Assert.Equal(["10.0.0.1/32", "172.16.0.0/12"], options.ProxyNetworks.Select(n => n.ToString()));
        Assert.False(Load().IsHttps);
        Assert.Equal("http://nas.local:8080", Load(("PublicUrl", "http://nas.local:8080"), ("AllowInsecureHttp", "true")).Origin);
    }

    [Theory]
    [InlineData("PublicUrl", "mail.example.com")]
    [InlineData("PublicUrl", "ftp://mail.example.com")]
    [InlineData("PublicUrl", "https://mail.example.com/path")]
    [InlineData("PublicUrl", "http://mail.example.com")]
    [InlineData("TrustedProxies", "nonsense")]
    public void Refuses_unsafe_or_wrong_settings(string key, string value) =>
        Assert.StartsWith("App__", Assert.Throws<InvalidOperationException>(() => Load((key, value))).Message, StringComparison.Ordinal);

    [Fact]
    public void Refuses_values_out_of_range() =>
        Assert.Throws<ValidationException>(() => Load(("LoginAttemptsPerMinute", "0")));

    [Fact]
    public void Oauth_keys_survive_a_restart()
    {
        var folder = Directory.CreateTempSubdirectory("emailcp-keys").FullName;
        try
        {
            var first = OAuthSetup.LoadKey(folder, "k.pem").Rsa.ExportRSAPublicKeyPem();
            Assert.Equal(first, OAuthSetup.LoadKey(folder, "k.pem").Rsa.ExportRSAPublicKeyPem());
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}

public sealed class CliTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("emailcp-cli").FullName;

    private sealed class FakeConsole(bool interactive, params string?[] answers) : IConsole
    {
        private readonly Queue<string?> _answers = new(answers);
        public StringWriter Output { get; } = new();
        public StringWriter Errors { get; } = new();
        public TextWriter Out => Output;
        public TextWriter Error => Errors;
        public bool IsInteractive => interactive;
        public string? ReadSecret(string prompt) => _answers.TryDequeue(out var answer) ? answer : null;
    }

    private async Task<(int Code, string Out, string Error)> RunAsync(string command, bool interactive = false, params string?[] answers)
    {
        var console = new FakeConsole(interactive, answers);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["App:DataPath"] = _folder, ["ASPNETCORE_HTTP_PORTS"] = Port,
        }).Build();
        var code = await CliProgram.RunAsync(command.Split(' '), configuration, console);
        return (code, console.Output.ToString(), console.Errors.ToString());
    }

    private string Port { get; set; } = "1";

    [Fact]
    public async Task Manages_users()
    {
        var (code, output, _) = await RunAsync("user add bas --generate");
        Assert.Equal(0, code);
        Assert.Matches("Password: [A-Za-z0-9]{24}", output);
        Assert.Equal(0, (await RunAsync("user add anna", true, "a good long password", "a good long password")).Code);
        Assert.Equal(0, (await RunAsync("user add carl", false, "a good long password")).Code);
        Assert.Contains("not the same", (await RunAsync("user add dirk", true, "a good long password", "typo")).Error, StringComparison.Ordinal);
        Assert.Equal(1, (await RunAsync("user add dirk")).Code);
        Assert.Equal(1, (await RunAsync("user add bas --generate")).Code);

        Assert.Equal(0, (await RunAsync("user disable bas")).Code);
        Assert.Equal(0, (await RunAsync("user disable-2fa bas")).Code);
        Assert.Equal(0, (await RunAsync("user reset-password bas --generate")).Code);
        var list = (await RunAsync("user list")).Out;
        Assert.Matches("bas +disabled +no 2fa", list);
        Assert.Matches("anna +active", list);
        Assert.Equal(0, (await RunAsync("user enable bas")).Code);
        Assert.Equal(0, (await RunAsync("user delete bas")).Code);
        Assert.Contains("does not exist", (await RunAsync("user delete bas")).Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Health_check_reports_the_state_of_the_server()
    {
        Assert.Equal(1, (await RunAsync("healthcheck")).Code);

        // The real server on a real port.
        await using var app = await ServerHost.BuildAsync(["--App:DataPath=" + _folder, "--urls=http://127.0.0.1:0"]);
        await app.StartAsync();
        Port = new Uri(app.Urls.Single()).Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(0, (await RunAsync("healthcheck")).Code);
        await app.StopAsync();
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.9.9.9", false)]
    [InlineData("", false)]
    public async Task Forwarded_client_address_counts_only_from_a_trusted_proxy(string trusted, bool separateLimits)
    {
        await using var app = await ServerHost.BuildAsync(["--App:DataPath=" + _folder, "--urls=http://127.0.0.1:0",
            "--App:LoginAttemptsPerMinute=1", "--App:TrustedProxies=" + trusted, "--applicationName=emailcp"]);
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        async Task<HttpStatusCode> PostFrom(string address)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/Login");
            request.Headers.Add("X-Forwarded-For", address);
            using var response = await client.SendAsync(request);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.BadRequest, await PostFrom("203.0.113.1"));
        Assert.Equal(separateLimits ? HttpStatusCode.BadRequest : HttpStatusCode.TooManyRequests, await PostFrom("203.0.113.2"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await PostFrom("203.0.113.1"));
        await app.StopAsync();
    }

    [Theory]
    [InlineData(true, "user", "list")]
    [InlineData(true, "--help")]
    [InlineData(false)]
    [InlineData(false, "--App:PublicUrl=http://localhost")]
    [InlineData(false, "/App:PublicUrl=http://localhost")]
    public void Tells_commands_from_settings(bool expected, params string[] args) =>
        Assert.Equal(expected, CliProgram.IsCommand(args));

    [Fact]
    public async Task Server_stops_with_one_clear_line_on_wrong_configuration()
    {
        var main = typeof(Program).Assembly.EntryPoint!;
        var result = main.Invoke(null, [new[] { "--App:PublicUrl=http://mail.example.com" }]);
        Assert.Equal(2, result is Task<int> task ? await task : (int)result!);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, recursive: true);
    }
}
