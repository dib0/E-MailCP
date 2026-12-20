using System.Net;
using System.Security.Authentication;
using System.Text.RegularExpressions;
using EMailCP.Core.Data;
using EMailCP.Core.Dav;
using EMailCP.Core.Mail;
using EMailCP.Core.Security;
using EMailCP.Tests.Fakes;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace EMailCP.Tests;

public sealed class DavAccountTests
{
    internal static DavAccountInput Input(string url) => new()
    {
        DisplayName = "Cloud",
        ServerUrl = url,
        Username = FakeServer.User,
        Password = FakeServer.Password,
        TimeZone = "Europe/Amsterdam",
    };

    private static async Task<string> ErrorAsync(CoreFixture fixture, DavAccountInput input, Guid? id = null)
    {
        var (saved, errors) = await fixture.Get<DavAccountService>().SaveAsync(fixture.UserId, id, input, fixture.Ct);
        Assert.Null(saved);
        return Assert.Single(errors).Message;
    }

    [Theory]
    [InlineData("")]
    [InlineData("/dav/")]
    [InlineData("/dav/me/")]
    [InlineData("/wrong/path")]
    public async Task Finds_calendars_from_any_usual_address(string path)
    {
        await using var server = await FakeDavServer.StartAsync();
        server.Folders["todo"] = new("Tasks only", "calendar") { Components = ["VTODO"] };
        server.Folders["inbox"] = new("Inbox", "schedule-inbox");
        server.Folders["open"] = new("", "calendar") { Components = [] };
        await using var fixture = await CoreFixture.CreateAsync();

        var (id, errors) = await fixture.Get<DavAccountService>().SaveAsync(fixture.UserId, null, Input(server.Url + path), fixture.Ct);

        Assert.Empty(errors);
        var account = (await fixture.Get<DavAccountService>().FindAsync(fixture.UserId, id!.Value, fixture.Ct))!;
        Assert.Equal(["Home", "Tasks only", "Work", "open"], account.Collections.Select(c => c.Name).Order(StringComparer.Ordinal));
        Assert.All(account.Collections, c => Assert.True(c is { ReadEnabled: true, WriteEnabled: false } && c.Url.EndsWith('/')));
        Assert.Equal([(true, false), (false, true), (true, false), (true, true)],
            account.Collections.OrderBy(c => c.Name, StringComparer.Ordinal).Select(c => (c.HasEvents, c.HasTasks)));
        Assert.DoesNotContain(FakeServer.Password, account.PasswordProtected, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Address_of_one_calendar_gives_only_that_calendar()
    {
        await using var server = await FakeDavServer.StartAsync();
        await using var fixture = await CoreFixture.CreateAsync();
        await fixture.Get<DavAccountService>().SaveAsync(fixture.UserId, null, Input(server.Url + "/dav/cal/home/"), fixture.Ct);
        Assert.Equal("Home", (await fixture.Db.DavCollections.SingleAsync()).Name);
    }

    [Fact]
    public async Task Edits_keep_choices_and_new_calendars_start_hidden()
    {
        await using var server = await FakeDavServer.StartAsync();
        await using var fixture = await CoreFixture.CreateAsync();
        var service = fixture.Get<DavAccountService>();
        var (id, _) = await service.SaveAsync(fixture.UserId, null, Input(server.Url), fixture.Ct);
        var input = DavAccountInput.From((await service.FindAsync(fixture.UserId, id!.Value, fixture.Ct))!);
        Assert.Null(input.Password);
        input.Collections.Single(c => c.Name == "Home").ReadEnabled = false;
        (input.Collections[1].ReadEnabled, input.Collections[1].WriteEnabled) = (false, true);
        input.Collections.Add(new CollectionInput { Id = Guid.NewGuid(), WriteEnabled = true });
        var before = server.Requests.Count;

        Assert.Empty((await service.SaveAsync(fixture.UserId, id, input, fixture.Ct)).Errors);
        Assert.Equal(before, server.Requests.Count);

        server.Folders["work"].Name = "Office";
        server.Folders["new"] = new("New", "calendar");
        Assert.Null(await service.RefreshAsync(fixture.UserId, id.Value, fixture.Ct));
        var all = (await service.ListAsync(fixture.UserId, fixture.Ct)).Single().Collections.ToDictionary(c => c.Name);
        Assert.Equal(["Home", "New", "Office"], all.Keys.Order());
        Assert.True(all["Office"] is { ReadEnabled: true, WriteEnabled: true });
        Assert.False(all["Home"].ReadEnabled || all["New"].ReadEnabled);

        server.Folders.TryRemove("new", out _);
        Assert.Null(await service.RefreshAsync(fixture.UserId, id.Value, fixture.Ct));
        Assert.Equal(2, await fixture.Db.DavCollections.CountAsync());
    }

    [Fact]
    public async Task Stored_password_stays_with_its_server_and_owner()
    {
        await using var server = await FakeDavServer.StartAsync();
        await using var fixture = await CoreFixture.CreateAsync();
        var service = fixture.Get<DavAccountService>();
        var (id, _) = await service.SaveAsync(fixture.UserId, null, Input(server.Url), fixture.Ct);
        var moved = Input("https://evil.example.com");
        moved.Password = "";
        Assert.Contains("again", await ErrorAsync(fixture, moved, id), StringComparison.Ordinal);
        Assert.Equal("Enter the password.", await ErrorAsync(fixture, moved));

        var stranger = await fixture.AddUserAsync("eve");
        Assert.Null(await service.FindAsync(stranger, id!.Value, fixture.Ct));
        Assert.Empty(await service.ListAsync(stranger, fixture.Ct));
        Assert.NotEmpty((await service.SaveAsync(stranger, id, Input(server.Url), fixture.Ct)).Errors);
        Assert.NotNull(await service.RefreshAsync(stranger, id.Value, fixture.Ct));
        Assert.False(await service.DeleteAsync(stranger, id.Value, fixture.Ct));

        // Failed changes leave the working settings alone.
        var wrong = Input(server.Url);
        wrong.Password = "wrong";
        Assert.Contains("refused", await ErrorAsync(fixture, wrong, id), StringComparison.Ordinal);
        Assert.Null(await service.RefreshAsync(fixture.UserId, id.Value, fixture.Ct));
        Assert.True(await service.DeleteAsync(fixture.UserId, id.Value, fixture.Ct));
        Assert.Empty(await fixture.Db.DavCollections.ToListAsync());
    }

    [Theory]
    [InlineData("cloud.example.com", false)]
    [InlineData("ftp://cloud.example.com", false)]
    [InlineData("https://me:secret@cloud.example.com", false)]
    [InlineData("https://cloud.example.com/?x=1", false)]
    [InlineData("http://cloud.example.com", false)]
    [InlineData("http://8.8.8.8", false)]
    [InlineData("http://172.32.0.1", false)]
    [InlineData("http://[2001:db8::1]", false)]
    [InlineData("http://172.16.0.1", true)]
    [InlineData("http://192.168.1.5:5232", true)]
    [InlineData("http://10.0.0.2", true)]
    [InlineData("http://[fd00::1]", true)]
    [InlineData("http://radicale:5232", true)]
    [InlineData("http://nas.local", true)]
    [InlineData("http://nas.internal", true)]
    [InlineData("https://cloud.example.com/dav", true)]
    public void Address_must_protect_the_password(string url, bool expected) =>
        Assert.Equal(expected, !Input(url).Validate(new(new object())).Any());

    [Fact]
    public async Task Input_is_checked()
    {
        await using var fixture = await CoreFixture.CreateAsync();
        var zone = Input("https://cloud.example.com");
        zone.TimeZone = "Mars/Base";
        Assert.Contains("time zone", await ErrorAsync(fixture, zone), StringComparison.Ordinal);
        var colon = Input("https://cloud.example.com");
        colon.Username = "a:b";
        Assert.Contains("colon", await ErrorAsync(fixture, colon), StringComparison.Ordinal);
        Assert.Contains("Europe/Amsterdam", DavAccountInput.TimeZones);

        for (var i = 0; i < DavAccountService.MaxAccountsPerUser; i++)
        {
            fixture.Db.DavAccounts.Add(new DavAccount { Id = Guid.NewGuid(), UserId = fixture.UserId });
        }

        await fixture.Db.SaveChangesAsync();
        Assert.Contains("at most", await ErrorAsync(fixture, Input("https://cloud.example.com")), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://cloud.example.com", "https://CLOUD.example.com/dav/", true)]
    [InlineData("https://cloud.example.com", "http://cloud.example.com/", false)]
    [InlineData("https://cloud.example.com", "https://cloud.example.com:8443/", false)]
    [InlineData("https://cloud.example.com", "https://example.com/", false)]
    [InlineData("https://cloud.example.com", "https://x@cloud.example.com/", false)]
    [InlineData("https://caldav.icloud.com", "https://p34-caldav.icloud.com/1/", true)]
    [InlineData("https://caldav.icloud.com", "https://evilicloud.com/", false)]
    [InlineData("https://cloud.example.com", "https://p34-caldav.icloud.com/", false)]
    public void Password_goes_to_the_entered_server_only(string entered, string target, bool expected) =>
        Assert.Equal(expected, DavClient.IsTrusted(new Uri(entered), new Uri(target)));

    [Fact]
    public async Task Difficult_servers_are_explained()
    {
        await using var server = await FakeDavServer.StartAsync();
        await using var fixture = await CoreFixture.CreateAsync(new() { ["Calendar:TimeoutSeconds"] = "1", ["Calendar:MaxResponseBytes"] = "2048" });
        async Task Check(string expected, Func<HttpContext, Task> behaviour)
        {
            server.Intercept = async c =>
            {
                await behaviour(c);
                return true;
            };
            Assert.Contains(expected, await ErrorAsync(fixture, Input(server.Url)), StringComparison.Ordinal);
        }

        Func<HttpContext, Task> Status(int code) => c =>
        {
            c.Response.StatusCode = code;
            return Task.CompletedTask;
        };
        Func<HttpContext, Task> Xml(string text) => c =>
        {
            c.Response.StatusCode = 207;
            return c.Response.WriteAsync(text);
        };
        Func<HttpContext, Task> Redirect(string to) => c =>
        {
            c.Response.Redirect(to);
            return Task.CompletedTask;
        };

        await Check("No calendars", Status(404));
        await Check("not allow", Status(403));
        await Check("too busy", Status(503));
        await Check("status 500", Status(500));
        await Check("https://other.example.com", Redirect("https://other.example.com/dav"));
        await Check("keeps referring", Redirect("/again"));
        await Check("cannot be read", Xml("this is not xml"));
        await Check("cannot be read", Xml("<!DOCTYPE x [<!ENTITY a \"b\">]><x>&a;</x>"));
        await Check("No calendars", Xml("<d:multistatus xmlns:d=\"DAV:\"><d:response/><d:response><d:href>/</d:href></d:response></d:multistatus>"));
        await Check("too large", Xml(new string('x', 5000)));
        await Check("in time", c => Task.Delay(TimeSpan.FromSeconds(5), c.RequestAborted).ContinueWith(_ => { }, TaskScheduler.Default));

        Assert.Empty(await fixture.Db.DavAccounts.ToListAsync());

        await using var patient = await CoreFixture.CreateAsync();
        Assert.Contains("could not be reached", await ErrorAsync(patient, Input("http://127.0.0.1:1")), StringComparison.Ordinal);
    }

    [Fact]
    public void Errors_are_explained_without_internals()
    {
        Assert.Contains("certificate", DavClient.Describe(new HttpRequestException("x", new AuthenticationException())), StringComparison.Ordinal);
        Assert.Contains("decrypted", DavClient.Describe(new SecretUnreadableException()), StringComparison.Ordinal);
        Assert.DoesNotContain("secret", DavClient.Describe(new InvalidOperationException("secret")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Portal_from_adding_to_removal()
    {
        await using var server = await FakeDavServer.StartAsync();
        using var portal = new PortalFixture();
        var browser = await portal.SignedInAsync();
        Assert.Contains("No calendars yet", await browser.TextAsync("/Calendars"), StringComparison.Ordinal);
        var form = new Dictionary<string, string>
        {
            ["Input.DisplayName"] = "Cloud <1>", ["Input.ServerUrl"] = server.Url, ["Input.Username"] = FakeServer.User,
            ["Input.Password"] = "wrong", ["Input.TimeZone"] = "Europe/Amsterdam", ["Input.IsEnabled"] = "true",
        };

        var refused = await browser.PostAsync("/Calendars/Edit", form);
        Assert.Contains("refused the user name", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsync("/Calendars/Edit", new(form) { ["Input.DisplayName"] = "" })).StatusCode);

        form["Input.Password"] = FakeServer.Password;
        var added = await browser.PostAsync("/Calendars/Edit", form);
        var page = added.Headers.Location!.OriginalString;
        var html = await browser.TextAsync(page);
        Assert.Contains("Choose what AI clients may do", html, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeServer.Password, html, StringComparison.Ordinal);
        var ids = Regex.Matches(html, "name=\"Input\\.Collections\\[\\d\\]\\.Id\" value=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(2, ids.Count);

        form.Remove("Input.Password");
        form["Input.IsEnabled"] = "false";
        (form["Input.Collections[0].Id"], form["Input.Collections[0].ReadEnabled"]) = (ids[0], "false");
        (form["Input.Collections[1].Id"], form["Input.Collections[1].WriteEnabled"]) = (ids[1], "true");
        Assert.Equal("/Calendars", (await browser.PostAsync(page, form)).Headers.Location!.OriginalString);
        var index = await browser.TextAsync("/Calendars");
        Assert.Contains("Hidden from AI", index, StringComparison.Ordinal);
        Assert.Contains("AI can read and change", index, StringComparison.Ordinal);
        Assert.Contains("Paused", index, StringComparison.Ordinal);

        var id = page.Split('/')[^1];
        server.Folders["third"] = new("Third", "calendar");
        await browser.PostAsync("/Calendars", [], $"/Calendars?handler=Refresh&id={id}");
        Assert.Contains("Third", await browser.TextAsync("/Calendars"), StringComparison.Ordinal);

        var eve = await portal.SignedInAsync("eve");
        Assert.Equal(HttpStatusCode.NotFound, (await eve.GetAsync(page)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await eve.PostAsync("/Calendars", [], $"/Calendars?handler=Delete&id={id}")).StatusCode);
        await browser.PostAsync("/Calendars", [], $"/Calendars?handler=Delete&id={id}");
        Assert.Contains("No calendars yet", await browser.TextAsync("/Calendars"), StringComparison.Ordinal);
    }
}
