using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EMailCP.Core.Data;
using EMailCP.Core.Mail;
using EMailCP.Core.Security;
using EMailCP.Tests.Fakes;
using EMailCP.Web.OAuth;
using EMailCP.Web.Workers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace EMailCP.Tests;

public sealed class McpTests
{
    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?>? arguments = null)
    {
        var result = await client.CallToolAsync(tool, arguments);
        var text = Assert.IsType<TextContentBlock>(result.Content[0]).Text;
        Assert.False(result.IsError ?? false, text);
        return JsonDocument.Parse(text).RootElement;
    }

    private static async Task<string> ErrorAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        var result = await client.CallToolAsync(tool, arguments);
        Assert.True(result.IsError);
        return Assert.IsType<TextContentBlock>(result.Content[0]).Text;
    }

    [Fact]
    public async Task Official_client_signs_in_and_reads_mail_but_cannot_send()
    {
        using var imap = new FakeImapServer();
        imap.Inbox.Add(new(1, DateTimeOffset.UtcNow.AddMinutes(-5), "Meeting") { Body = new string('a', 20_000) + "END", Attachment = true });
        imap.Inbox.Add(new(2, DateTimeOffset.UtcNow.AddMinutes(-1), "Newest"));
        using var portal = new PortalFixture();
        var browser = await portal.SignedInAsync();
        var accountId = await portal.AddAccountAsync("bas", CoreFixture.Input(imap.Port, smtpPort: 25));
        await portal.InScopeAsync<MailSyncService, SyncOutcome>(s => s.SyncAsync(accountId, default));

        await using var client = await portal.ConnectAsync(browser);

        // Sending is on for the account, but the user did not give this client permission.
        var tools = await client.ListToolsAsync();
        Assert.Equal(["get_attachment", "get_conversation", "get_message", "list_accounts", "search_messages"], tools.Select(t => t.Name).Order());
        Assert.All(tools, t => Assert.True(t.ProtocolTool.Annotations!.ReadOnlyHint));
        Assert.Contains("permission", await ErrorAsync(client, "send_message",
            new() { ["accountId"] = accountId.ToString(), ["to"] = new[] { "a@x.org" }, ["body"] = "x" }), StringComparison.Ordinal);

        var account = (await CallAsync(client, "list_accounts"))[0];
        Assert.Equal(FakeServer.User, account.GetProperty("emailAddress").GetString());
        Assert.False(account.GetProperty("canSend").GetBoolean());

        var list = await CallAsync(client, "search_messages", new() { ["limit"] = 10, ["since"] = "2020-01-01" });
        Assert.Equal(2, list.GetProperty("total").GetInt32());
        Assert.Equal("Newest", list.GetProperty("messages")[0].GetProperty("subject").GetString());
        var id = list.GetProperty("messages")[1].GetProperty("messageId").GetString();

        var first = await CallAsync(client, "get_message", new() { ["messageId"] = id });
        Assert.Equal(20_000, first.GetProperty("nextBodyOffset").GetInt32());
        Assert.Equal(1, first.GetProperty("attachments").GetArrayLength());
        var second = await CallAsync(client, "get_message", new() { ["messageId"] = id, ["bodyOffset"] = 20_000 });
        Assert.Equal("END", second.GetProperty("body").GetString());
        Assert.Equal(JsonValueKind.Null, second.GetProperty("nextBodyOffset").ValueKind);

        Assert.Contains("not a valid id", await ErrorAsync(client, "get_message", new() { ["messageId"] = "x" }), StringComparison.Ordinal);
        Assert.Contains("does not exist", await ErrorAsync(client, "get_message", new() { ["messageId"] = Guid.NewGuid().ToString() }), StringComparison.Ordinal);
        Assert.Contains("not a valid ISO", await ErrorAsync(client, "search_messages", new() { ["before"] = "soon" }), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Client_downloads_and_sends_attachments()
    {
        using var imap = new FakeImapServer();
        using var smtp = new FakeSmtpServer();
        void Add(uint uid, string name, string type, string content) => imap.Inbox.Add(
            new(uid, DateTimeOffset.UtcNow.AddMinutes(-uid), name) { Attachment = true, FileName = name, FileType = type, FileContent = content });
        Add(1, "long.csv", "text/csv", new string('a', 20_000) + "END");
        Add(2, "photo.png", "image/png", "pixels");
        Add(3, "offer.pdf", "application/pdf", "%PDF-offer");
        using var portal = new PortalFixture();
        var browser = await portal.SignedInAsync();
        var accountId = await portal.AddAccountAsync("bas", CoreFixture.Input(imap.Port, smtpPort: smtp.Port));
        await portal.InScopeAsync<MailSyncService, SyncOutcome>(s => s.SyncAsync(accountId, default));
        await using var client = await portal.ConnectAsync(browser, allowSend: true);
        var messages = (await CallAsync(client, "search_messages")).GetProperty("messages").EnumerateArray()
            .ToDictionary(m => m.GetProperty("subject").GetString()!, m => m.GetProperty("messageId").GetString());
        async Task<IList<ContentBlock>> Get(string name, int offset = 0)
        {
            var result = await client.CallToolAsync("get_attachment",
                new Dictionary<string, object?> { ["messageId"] = messages[name], ["attachmentNumber"] = 1, ["textOffset"] = offset });
            Assert.NotEqual(true, result.IsError);
            return result.Content;
        }

        var listed = (await CallAsync(client, "get_message", new() { ["messageId"] = messages["offer.pdf"] })).GetProperty("attachments")[0];
        Assert.Equal(1, listed.GetProperty("number").GetInt32());
        Assert.StartsWith("offer.pdf", listed.GetProperty("description").GetString(), StringComparison.Ordinal);

        var csv = await Get("long.csv");
        Assert.Contains("textOffset 20000", Assert.IsType<TextContentBlock>(csv[0]).Text, StringComparison.Ordinal);
        Assert.Equal("END", Assert.IsType<TextContentBlock>((await Get("long.csv", 20_000))[1]).Text);
        var image = Assert.IsType<ImageContentBlock>((await Get("photo.png"))[1]);
        Assert.Equal(("image/png", "pixels"), (image.MimeType, Encoding.UTF8.GetString(image.DecodedData.Span)));
        var pdf = Assert.IsType<BlobResourceContents>(Assert.IsType<EmbeddedResourceBlock>((await Get("offer.pdf"))[1]).Resource);
        Assert.Equal(("application/pdf", "%PDF-offer"), (pdf.MimeType, Encoding.UTF8.GetString(pdf.DecodedData.Span)));
        Assert.EndsWith("/offer.pdf", pdf.Uri, StringComparison.Ordinal);
        Assert.Contains("no attachment 2", await ErrorAsync(client, "get_attachment",
            new() { ["messageId"] = messages["offer.pdf"], ["attachmentNumber"] = 2 }), StringComparison.Ordinal);

        Dictionary<string, object?> Mail(params object[] files) => new()
        {
            ["accountId"] = accountId.ToString(), ["to"] = new[] { "ann@example.org" }, ["subject"] = "Files", ["body"] = "Hello", ["attachments"] = files,
        };
        // A few megabytes, to be sure that the size of a request is not the limit.
        var large = new byte[3_000_000];
        var sent = await CallAsync(client, "send_message", Mail(
            new { fileName = "notes.txt", text = "caf\u00e9" },
            new { fileName = "data.bin", contentBase64 = Convert.ToBase64String(large) },
            new { fromMessageId = messages["offer.pdf"], attachmentNumber = 1 }));
        Assert.Equal(["notes.txt", "data.bin", "offer.pdf"], sent.GetProperty("attachments").EnumerateArray().Select(a => a.GetString()));
        using var received = await MimeKit.MimeMessage.LoadAsync(new MemoryStream(Encoding.UTF8.GetBytes(Assert.Single(smtp.Messages))));
        Assert.Equal(["text/plain", "application/octet-stream", "application/pdf"], received.Attachments.Select(a => a.ContentType.MimeType));
        Assert.Contains("Attached: notes.txt, data.bin, offer.pdf", await browser.TextAsync("/Activity"), StringComparison.Ordinal);

        Assert.Contains("exactly one", await ErrorAsync(client, "send_message", Mail(new { fileName = "x.txt" })), StringComparison.Ordinal);
        Assert.Contains("exactly one", await ErrorAsync(client, "send_message", Mail(new { fileName = "x.txt", text = "x", contentBase64 = "eA==" })), StringComparison.Ordinal);
        Assert.Contains("not valid base64", await ErrorAsync(client, "send_message", Mail(new { fileName = "x.bin", contentBase64 = "?" })), StringComparison.Ordinal);
        Assert.Single(smtp.Messages);
    }

    [Fact]
    public async Task Sending_needs_both_the_client_permission_and_the_account_switch()
    {
        using var smtp = new FakeSmtpServer();
        using var portal = new PortalFixture();
        var browser = await portal.SignedInAsync();
        var accountId = await portal.AddAccountAsync("bas", CoreFixture.Input(smtpPort: smtp.Port));
        await portal.InScopeAsync<AppDbContext, int>(db => db.MailAccounts.ExecuteUpdateAsync(s => s.SetProperty(a => a.SendEnabled, false)));
        await using var client = await portal.ConnectAsync(browser, allowSend: true, name: "Helper\u202e<b>");
        var message = new Dictionary<string, object?>
        {
            ["accountId"] = accountId.ToString(), ["to"] = new[] { "ann@example.org" }, ["subject"] = "Hi", ["body"] = "Hello",
        };

        Assert.DoesNotContain(await client.ListToolsAsync(), t => t.Name == "send_message");
        Assert.Contains("turned off", await ErrorAsync(client, "send_message", message), StringComparison.Ordinal);
        Assert.Empty(smtp.Messages);

        await portal.InScopeAsync<AppDbContext, int>(db => db.MailAccounts.ExecuteUpdateAsync(s => s.SetProperty(a => a.SendEnabled, true)));
        Assert.Contains(await client.ListToolsAsync(), t => t.Name == "send_message");
        var sent = await CallAsync(client, "send_message", message);
        Assert.Equal("ann@example.org", sent.GetProperty("sentTo")[0].GetString());
        Assert.Single(smtp.Messages);

        // The user can see what was sent, by which client; hostile names are cleaned and encoded.
        var activity = await (await browser.GetAsync("/Activity")).Content.ReadAsStringAsync();
        Assert.Contains("Helper&lt;b&gt;", activity, StringComparison.Ordinal);
        Assert.Contains("ann@example.org", activity, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Access_ends_immediately_when_withdrawn_or_user_is_disabled()
    {
        using var portal = new PortalFixture();
        var browser = await portal.SignedInAsync();
        var token = await TokenAsync(portal, browser);
        Assert.Equal(HttpStatusCode.OK, await PingAsync(portal, token));

        var apps = await browser.TextAsync("/Apps");
        Assert.Contains("Raw client", apps, StringComparison.Ordinal);
        var id = System.Text.RegularExpressions.Regex.Match(apps, @"/Apps\?id=([^&""]+)&handler=Revoke|/Apps/?\?handler=Revoke&id=([^""]+)|id=([0-9a-f-]{36})");
        var applicationId = id.Groups.Values.Skip(1).First(g => g.Success).Value;
        await browser.PostAsync("/Apps", [], $"/Apps?handler=Revoke&id={applicationId}");
        Assert.Contains("No AI client", await browser.TextAsync("/Apps"), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Unauthorized, await PingAsync(portal, token));

        token = await TokenAsync(portal, browser);
        Assert.Equal(HttpStatusCode.OK, await PingAsync(portal, token));
        await portal.InScopeAsync<AppDbContext, int>(db => db.Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.IsDisabled, true)));
        Assert.Equal(HttpStatusCode.Forbidden, await PingAsync(portal, token));
        await portal.InScopeAsync<UserAdminService, string?>(s => s.SetDisabledAsync("bas", true));
        Assert.Equal(HttpStatusCode.Unauthorized, await PingAsync(portal, token));
    }

    private static async Task<HttpStatusCode> PingAsync(PortalFixture portal, string token)
    {
        using var client = portal.CreateDefaultClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "tools/list", @params = new { } }),
        };
        request.Headers.Add("Authorization", "Bearer " + token);
        request.Headers.Add("Accept", "application/json, text/event-stream");
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    private static async Task<string> TokenAsync(PortalFixture portal, Browser browser)
    {
        var flow = await OAuthFlow.StartAsync(portal);
        var answer = await browser.ConsentAsync(flow.AuthorizeUrl(), allowSend: false);
        using var response = await flow.RedeemAsync(answer["code"]!);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("access_token").GetString()!;
    }
}

/// <summary>The protocol by hand, for the cases the official client would never produce.</summary>
internal sealed class OAuthFlow(HttpClient client, string clientId)
{
    private const string Redirect = "http://127.0.0.1:7777/cb";
    private readonly string _verifier = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    public static async Task<OAuthFlow> StartAsync(PortalFixture portal)
    {
        var client = portal.CreateDefaultClient();
        using var response = await client.PostAsJsonAsync("/connect/register",
            new { client_name = "Raw client", redirect_uris = new[] { Redirect }, token_endpoint_auth_method = "none" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(body.TryGetProperty("client_secret", out _));
        return new OAuthFlow(client, body.GetProperty("client_id").GetString()!);
    }

    public string AuthorizeUrl(string extra = "", bool pkce = true, string redirect = Redirect)
    {
        var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(_verifier)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"/connect/authorize?response_type=code&client_id={clientId}&redirect_uri={Uri.EscapeDataString(redirect)}&state=s1"
            + (pkce ? $"&code_challenge={challenge}&code_challenge_method=S256" : "") + extra;
    }

    public Task<HttpResponseMessage> RedeemAsync(string code, string? verifier = null) => TokenAsync(new()
    {
        ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = Redirect, ["code_verifier"] = verifier ?? _verifier,
    });

    public async Task<HttpResponseMessage> TokenAsync(Dictionary<string, string> fields)
    {
        fields["client_id"] = clientId;
        using var content = new FormUrlEncodedContent(fields);
        return await client.PostAsync(new Uri("/connect/token", UriKind.Relative), content);
    }
}

public sealed class OAuthTests
{
    [Fact]
    public async Task Discovery_tells_clients_everything_they_need()
    {
        using var portal = new PortalFixture(new() { ["App:PublicUrl"] = "https://mail.example.com" });
        using var client = portal.CreateDefaultClient();

        using var refused = await client.PostAsync(new Uri("/mcp", UriKind.Relative), null);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Contains("https://mail.example.com/.well-known/oauth-protected-resource", refused.Headers.WwwAuthenticate.ToString(), StringComparison.Ordinal);

        var resource = await client.GetFromJsonAsync<JsonElement>("/.well-known/oauth-protected-resource/mcp");
        Assert.Equal("https://mail.example.com/mcp", resource.GetProperty("resource").GetString());
        var issuer = resource.GetProperty("authorization_servers")[0].GetString();

        // A forged Host header must not end up in the metadata.
        using var request = new HttpRequestMessage(HttpMethod.Get, "/.well-known/oauth-authorization-server");
        request.Headers.Host = "evil.example.com";
        using var response = await client.SendAsync(request);
        var server = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(issuer, server.GetProperty("issuer").GetString());
        Assert.Equal("https://mail.example.com/connect/register", server.GetProperty("registration_endpoint").GetString());
        Assert.StartsWith("https://mail.example.com/", server.GetProperty("token_endpoint").GetString(), StringComparison.Ordinal);
        Assert.Equal(["S256"], server.GetProperty("code_challenge_methods_supported").EnumerateArray().Select(e => e.GetString()));
        Assert.Contains("none", server.GetProperty("token_endpoint_auth_methods_supported").EnumerateArray().Select(e => e.GetString()));
        Assert.DoesNotContain("evil", server.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Code_and_refresh_token_work_once()
    {
        using var portal = new PortalFixture();
        var browser = await portal.SignedInAsync();
        var flow = await OAuthFlow.StartAsync(portal);

        var answer = await browser.ConsentAsync(flow.AuthorizeUrl("&resource=http%3A%2F%2Flocalhost%2Fmcp"), allowSend: true);
        Assert.Equal("s1", answer["state"]);
        using (var wrong = await flow.RedeemAsync(answer["code"]!, "wrong-verifier-wrong-verifier-wrong-verifier"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        }

        answer = await browser.ConsentAsync(flow.AuthorizeUrl(), allowSend: true);
        using var first = await flow.RedeemAsync(answer["code"]!);
        var tokens = await first.Content.ReadFromJsonAsync<JsonElement>();
        var refresh = tokens.GetProperty("refresh_token").GetString()!;
        using (var refreshed = await flow.TokenAsync(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refresh }))
        {
            Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        }

        // Reusing a code is a sign of theft.
        using var again = await flow.RedeemAsync(answer["code"]!);
        Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
    }

    [Theory]
    [InlineData("https://cl\u0430ude.ai/cb", "https://xn--clude-5ve.ai")]
    [InlineData("https://ai.example.com:8443/cb", "https://ai.example.com:8443")]
    [InlineData("http://[::1]:99/cb", "http://[::1]:99")]
    [InlineData("cursor://callback/x", "cursor://callback")]
    public void Consent_page_shows_look_alike_domains_for_what_they_are(string redirect, string shown) =>
        Assert.Equal(shown, EMailCP.Web.Pages.Connect.AuthorizeModel.Readable(new Uri(redirect)));

    [Fact]
    public async Task User_decides()
    {
        using var portal = new PortalFixture();
        var anonymous = portal.NewBrowser();
        var flow = await OAuthFlow.StartAsync(portal);
        using (var login = await anonymous.GetAsync(flow.AuthorizeUrl()))
        {
            Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
            Assert.Contains("/Login?ReturnUrl=%2Fconnect%2Fauthorize", login.Headers.Location!.ToString(), StringComparison.Ordinal);
        }

        var browser = await portal.SignedInAsync();
        var page = await browser.TextAsync(flow.AuthorizeUrl("&scope=mail.read"));
        Assert.Contains("Raw client", page, StringComparison.Ordinal);
        Assert.Contains("http://127.0.0.1:7777", page, StringComparison.Ordinal);
        Assert.DoesNotContain("allow_send", page, StringComparison.Ordinal);

        Assert.Equal("access_denied", (await browser.ConsentAsync(flow.AuthorizeUrl(), allowSend: false, decision: "deny"))["error"]);
        using (var silent = await browser.GetAsync(flow.AuthorizeUrl("&prompt=none")))
        {
            Assert.Contains("error=consent_required", silent.Headers.Location!.Query, StringComparison.Ordinal);
        }

        // Ticking a box the client did not ask for gives nothing extra.
        var answer = await browser.ConsentAsync(flow.AuthorizeUrl("&scope=mail.read"), allowSend: true);
        using var response = await flow.RedeemAsync(answer["code"]!);
        Assert.DoesNotContain("mail.send", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("scope").GetString(), StringComparison.Ordinal);

        using var withoutPkce = await browser.GetAsync(flow.AuthorizeUrl(pkce: false));
        Assert.DoesNotContain("code=", withoutPkce.Headers.Location?.Query ?? "", StringComparison.Ordinal);
        using var elsewhere = await browser.GetAsync(flow.AuthorizeUrl(redirect: "https://evil.example.com/cb"));
        Assert.Equal(HttpStatusCode.BadRequest, elsewhere.StatusCode);
    }

    [Theory]
    [InlineData("{\"redirect_uris\":[\"https://ai.example.com/cb\"]}", 201)]
    [InlineData("{\"redirect_uris\":[\"cursor://callback\"],\"token_endpoint_auth_method\":\"none\"}", 201)]
    [InlineData("{\"redirect_uris\":[\"http://ai.example.com/cb\"]}", 400)]
    [InlineData("{\"redirect_uris\":[\"javascript:alert(1)\"]}", 400)]
    [InlineData("{\"redirect_uris\":[\"https://ai.example.com/cb#x\"]}", 400)]
    [InlineData("{\"redirect_uris\":[null]}", 400)]
    [InlineData("{\"redirect_uris\":[]}", 400)]
    [InlineData("{}", 400)]
    [InlineData("null", 400)]
    [InlineData("not json", 400)]
    [InlineData("{\"redirect_uris\":[\"https://ai.example.com/cb\"],\"token_endpoint_auth_method\":\"private_key_jwt\"}", 400)]
    public async Task Registration_is_strict(string json, int expected)
    {
        using var portal = new PortalFixture();
        using var client = portal.CreateDefaultClient();
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(new Uri("/connect/register", UriKind.Relative), content);

        Assert.Equal(expected, (int)response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(expected == 201 && !json.Contains("none", StringComparison.Ordinal), body.TryGetProperty("client_secret", out _));
        Assert.Equal(expected == 400, body.TryGetProperty("error", out _));
    }

    [Fact]
    public async Task Maintenance_removes_clients_nobody_approved()
    {
        var clock = new TestClock { Now = DateTimeOffset.UtcNow };
        using var portal = new PortalFixture { Configure = s => s.AddSingleton<TimeProvider>(clock) };
        var browser = await portal.SignedInAsync();
        var approved = await OAuthFlow.StartAsync(portal);
        await browser.ConsentAsync(approved.AuthorizeUrl(), allowSend: false);
        await OAuthFlow.StartAsync(portal);

        Assert.Equal(0, await portal.InScopeAsync<ClientRegistration, int>(s => s.RemoveUnusedAsync(default)));
        clock.Now = clock.Now.AddDays(2);
        var worker = portal.Services.GetServices<IHostedService>().OfType<MaintenanceWorker>().Single();
        await worker.RunOnceAsync(default);
        Assert.Equal(0, await portal.InScopeAsync<ClientRegistration, int>(s => s.RemoveUnusedAsync(default)));
        await browser.LoginAsync("bas", PortalFixture.Password);
        Assert.Contains("Raw client", await browser.TextAsync("/Apps"), StringComparison.Ordinal);
        Assert.Equal(1, await portal.InScopeAsync<OpenIddict.Abstractions.IOpenIddictApplicationManager, long>(async m => await m.CountAsync()));
    }
}
