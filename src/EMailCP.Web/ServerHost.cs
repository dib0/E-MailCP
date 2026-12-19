using System.Globalization;
using System.Threading.RateLimiting;
using EMailCP.Core.Data;
using EMailCP.Web.Mcp;
using EMailCP.Web.OAuth;
using EMailCP.Web.Workers;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;

namespace EMailCP.Web;

public static class ServerHost
{
    public static async Task<WebApplication> BuildAsync(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        var options = AppOptions.Load(builder.Configuration);

        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = 2 * 1024 * 1024;
        });
        builder.Services.AddShared(builder.Configuration, options);
        AddPortal(builder.Services, options);
        builder.Services.AddOAuthServer(options);
        builder.Services.AddMailMcpServer();
        builder.Services.AddHostedService<MailSyncWorker>();
        builder.Services.AddHostedService<MaintenanceWorker>();
        builder.Services.AddHealthChecks().AddCheck<DatabaseHealthCheck>("database");

        var app = builder.Build();
        Configure(app, options);

        // Before the workers start, so they always find an up-to-date database.
        await app.Services.MigrateDatabaseAsync();
        return app;
    }

    private static void AddPortal(IServiceCollection services, AppOptions options)
    {
        services.AddAuthentication(IdentityConstants.ApplicationScheme).AddIdentityCookies();
        new IdentityBuilder(typeof(AppUser), services).AddSignInManager<AppSignInManager>();

        var secure = options.IsHttps ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
        void Harden(CookieAuthenticationOptions o)
        {
            o.Cookie.HttpOnly = true;
            o.Cookie.SecurePolicy = secure;

            // Lax, not Strict: an AI client sends the browser here from another site to ask for permission.
            o.Cookie.SameSite = SameSiteMode.Lax;
        }

        services.ConfigureApplicationCookie(o =>
        {
            Harden(o);
            o.Cookie.Name = "emailcp.session";
            o.LoginPath = "/Login";
            o.AccessDeniedPath = "/Error";
            o.ExpireTimeSpan = TimeSpan.FromHours(8);
            o.SlidingExpiration = true;
        });
        services.Configure<CookieAuthenticationOptions>(IdentityConstants.TwoFactorUserIdScheme, Harden);

        // A password reset or a disabled account ends open sessions within a minute.
        services.Configure<SecurityStampValidatorOptions>(o => o.ValidationInterval = TimeSpan.FromMinutes(1));

        services.AddAntiforgery(o =>
        {
            o.Cookie.Name = "emailcp.csrf";
            o.Cookie.SecurePolicy = secure;
            o.Cookie.SameSite = SameSiteMode.Strict;
        });
        services.Configure<CookieTempDataProviderOptions>(o => o.Cookie.SecurePolicy = secure);
        services.AddRazorPages(o =>
        {
            o.Conventions.AuthorizeFolder("/");
            o.Conventions.AllowAnonymousToPage("/Login");
            o.Conventions.AllowAnonymousToPage("/LoginTotp");
            o.Conventions.AllowAnonymousToPage("/Error");
        });

        services.Configure<ForwardedHeadersOptions>(o =>
        {
            // Scheme and host come from PublicUrl; only the client address is taken from the proxy.
            // Only configured proxies count. With an empty list ASP.NET would believe everyone, so then it is off.
            var proxies = options.ProxyNetworks;
            o.ForwardedHeaders = proxies.Count > 0 ? ForwardedHeaders.XForwardedFor : ForwardedHeaders.None;
            o.KnownIPNetworks.Clear();
            o.KnownProxies.Clear();
            foreach (var network in proxies)
            {
                o.KnownIPNetworks.Add(network);
            }
        });

        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(c => Partition(c, options));
        });
        services.AddHsts(o => o.MaxAge = TimeSpan.FromDays(180));
    }

    private static RateLimitPartition<string> Partition(HttpContext context, AppOptions options)
    {
        var path = context.Request.Path;
        var post = HttpMethods.IsPost(context.Request.Method);
        var (name, limit, window) = (post, path) switch
        {
            (true, _) when path.StartsWithSegments("/Login") || path.StartsWithSegments("/LoginTotp") =>
                ("login", options.LoginAttemptsPerMinute, TimeSpan.FromMinutes(1)),
            (true, _) when path.StartsWithSegments(ClientRegistration.Path) =>
                ("register", options.ClientRegistrationsPerHour, TimeSpan.FromHours(1)),
            (true, _) when path.StartsWithSegments("/connect") => ("oauth", 120, TimeSpan.FromMinutes(1)),
            _ when path.StartsWithSegments("/mcp") => ("mcp", 600, TimeSpan.FromMinutes(1)),
            _ => ("", 0, TimeSpan.Zero),
        };
        if (limit == 0)
        {
            return RateLimitPartition.GetNoLimiter("");
        }

        return RateLimitPartition.GetFixedWindowLimiter(
            string.Create(CultureInfo.InvariantCulture, $"{name}:{context.Connection.RemoteIpAddress}"),
            _ => new FixedWindowRateLimiterOptions { PermitLimit = limit, Window = window });
    }

    private static void Configure(WebApplication app, AppOptions options)
    {
        app.UseForwardedHeaders();

        // The public address is configuration, never something a request can influence through the Host header.
        var host = new HostString(new Uri(options.Origin).Authority);
        var scheme = new Uri(options.Origin).Scheme;
        app.Use((context, next) =>
        {
            context.Request.Scheme = scheme;
            context.Request.Host = host;
            SetSecurityHeaders(context);
            return next(context);
        });

        app.UseExceptionHandler("/Error");
        app.UseStatusCodePagesWithReExecute("/Error", "?code={0}");
        if (options.IsHttps)
        {
            app.UseHsts();
        }

        app.UseStaticFiles();
        app.UseRouting();
        app.UseRateLimiter();
        app.UseAuthentication();
        app.UseAuthorization();

        app.MapHealthChecks("/health").AllowAnonymous();
        app.MapClientRegistration();
        app.MapMcp("/mcp").RequireAuthorization(OAuthSetup.McpPolicy);
        app.MapRazorPages();
    }

    private static void SetSecurityHeaders(HttpContext context)
    {
        var headers = context.Response.Headers;

        // The consent form is answered with a redirect to the AI client. Browsers apply form-action to that redirect
        // too, so it is left out there; OpenIddict has already checked the target.
        var formAction = context.Request.Path.StartsWithSegments("/connect") ? "" : " form-action 'self';";
        headers.ContentSecurityPolicy =
            "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self';"
            + formAction + " base-uri 'none'; frame-ancestors 'none'";
        headers.XContentTypeOptions = "nosniff";
        headers.XFrameOptions = "DENY";
        headers["Referrer-Policy"] = "no-referrer";
        if (!Path.HasExtension(context.Request.Path))
        {
            headers.CacheControl = "no-cache, no-store";
        }
    }
}
