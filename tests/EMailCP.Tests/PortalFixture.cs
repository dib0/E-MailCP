using System.Net;
using System.Text.RegularExpressions;
using System.Web;
using EMailCP.Core.Data;
using EMailCP.Core.Mail;
using EMailCP.Core.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;

namespace EMailCP.Tests;

/// <summary>The complete application, as it starts in production, in memory.</summary>
public sealed class PortalFixture(Dictionary<string, string>? settings = null) : WebApplicationFactory<Program>
{
    public const string Password = "a long enough password";
    private readonly string _folder = Directory.CreateTempSubdirectory("emailcp-web").FullName;

    /// <summary>Extra changes to the services, for example a test clock.</summary>
    public Action<IServiceCollection>? Configure { get; init; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("App:DataPath", _folder);
        builder.UseSetting("App:PublicUrl", "http://localhost");
        builder.UseSetting("App:LoginAttemptsPerMinute", "1000");
        builder.UseSetting("Mail:PollSeconds", "3600");
        foreach (var (key, value) in settings ?? [])
        {
            builder.UseSetting(key, value);
        }

        if (Configure is not null)
        {
            builder.ConfigureTestServices(Configure);
        }
    }

    public Browser NewBrowser() => new(CreateDefaultClient(new CookieHandler()));

    public async Task<Browser> SignedInAsync(string name = "bas")
    {
        Assert.Null(await InScopeAsync<UserAdminService, string?>(s => s.AddAsync(name, Password)));
        var browser = NewBrowser();
        var response = await browser.LoginAsync(name, Password);
        Assert.Equal("/", response.Headers.Location?.OriginalString);
        return browser;
    }

    public async Task<TResult> InScopeAsync<TService, TResult>(Func<TService, Task<TResult>> action)
        where TService : notnull
    {
        await using var scope = Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<TService>());
    }

    public Task<Guid> UserIdAsync(string name) =>
        InScopeAsync<AppDbContext, Guid>(db => db.Users.Where(u => u.UserName == name).Select(u => u.Id).SingleAsync());

    public async Task<Guid> AddAccountAsync(string user, MailAccountInput input)
    {
        var userId = await UserIdAsync(user);
        Assert.Empty(await InScopeAsync<MailAccountService, IReadOnlyList<FieldError>>(
            s => s.SaveAsync(userId, null, input, CancellationToken.None)));
        return await InScopeAsync<AppDbContext, Guid>(db => db.MailAccounts
            .Where(a => a.UserId == userId && a.DisplayName == input.DisplayName).Select(a => a.Id).SingleAsync());
    }

    /// <summary>
    /// Connects with the official MCP client, which does discovery, registration, PKCE and the token request itself.
    /// The browser plays the user who gives permission.
    /// </summary>
    public async Task<McpClient> ConnectAsync(Browser browser, bool allowSend = false, string name = "Test client", params string[] allow)
    {
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = new Uri("http://localhost/mcp"),
                TransportMode = HttpTransportMode.StreamableHttp,
                OAuth = new ClientOAuthOptions
                {
                    RedirectUri = new Uri("http://localhost:5555/callback"),
                    DynamicClientRegistration = new DynamicClientRegistrationOptions { ClientName = name },
                    AuthorizationCallbackHandler = async (context, _) =>
                    {
                        var answer = await browser.ConsentAsync(context.AuthorizationUri.PathAndQuery, allowSend, allow: allow);
                        return new AuthorizationResult { Code = answer["code"], State = answer["state"], Iss = answer["iss"] };
                    },
                },
            },
            CreateDefaultClient(), ownsHttpClient: true);
        return await McpClient.CreateAsync(transport);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        SqliteConnection.ClearAllPools();
        if (disposing && Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private sealed class CookieHandler : DelegatingHandler
    {
        private readonly CookieContainer _cookies = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Headers.TryAddWithoutValidation("Cookie", _cookies.GetCookieHeader(request.RequestUri!));
            var response = await base.SendAsync(request, cancellationToken);
            foreach (var cookie in response.Headers.TryGetValues("Set-Cookie", out var values) ? values : [])
            {
                _cookies.SetCookies(request.RequestUri!, cookie);
            }

            return response;
        }
    }
}

/// <summary>Posts forms like a browser does: with the fields of the page, including the anti-forgery token.</summary>
public sealed partial class Browser(HttpClient client)
{
    public HttpClient Client => client;

    public Task<HttpResponseMessage> GetAsync(string path) => client.GetAsync(new Uri(path, UriKind.Relative));

    public async Task<string> TextAsync(string path)
    {
        using var response = await GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
    }

    public async Task<HttpResponseMessage> PostAsync(
        string page, Dictionary<string, string> fields, string? action = null)
    {
        var html = await (await GetAsync(page)).Content.ReadAsStringAsync();
        var all = new Dictionary<string, string>(fields) { ["__RequestVerificationToken"] = Token().Match(html).Groups[1].Value };
        using var content = new FormUrlEncodedContent(all);
        return await client.PostAsync(new Uri(action ?? page, UriKind.Relative), content);
    }

    public Task<HttpResponseMessage> LoginAsync(string user, string password, string returnUrl = "") =>
        PostAsync("/Login", new() { ["UserName"] = user, ["Password"] = password, ["returnUrl"] = returnUrl });

    /// <summary>Opens the consent page and answers it. Returns the query of the redirect to the client.</summary>
    public async Task<System.Collections.Specialized.NameValueCollection> ConsentAsync(
        string authorizeUrl, bool allowSend, string decision = "allow", params string[] allow)
    {
        // Only what is inside the consent form, exactly like a browser. The page has other forms with a token too.
        var html = await (await GetAsync(authorizeUrl)).Content.ReadAsStringAsync();
        var form = html[html.IndexOf("<form method=\"post\" action=\"/connect/authorize\"", StringComparison.Ordinal)..];
        form = form[..form.IndexOf("</form>", StringComparison.Ordinal)];
        var fields = Hidden().Matches(form).ToDictionary(
            m => m.Groups[1].Value, m => WebUtility.HtmlDecode(m.Groups[2].Value));
        fields["__RequestVerificationToken"] = Token().Match(form).Groups[1].Value;
        fields["decision"] = decision;
        foreach (var field in allowSend ? allow.Append("allow_send") : allow)
        {
            fields[field] = "true";
        }

        using var content = new FormUrlEncodedContent(fields);
        var response = await client.PostAsync(new Uri("/connect/authorize", UriKind.Relative), content);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return HttpUtility.ParseQueryString(response.Headers.Location!.Query);
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"")]
    private static partial Regex Token();

    [GeneratedRegex("<input type=\"hidden\" name=\"([^\"]+)\" value=\"([^\"]*)\"")]
    private static partial Regex Hidden();
}
