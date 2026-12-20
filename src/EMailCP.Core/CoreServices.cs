using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using EMailCP.Core.Data;
using EMailCP.Core.Dav;
using EMailCP.Core.Mail;
using EMailCP.Core.Security;
using EMailCP.Core.SignIn;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

[assembly: InternalsVisibleTo("EMailCP.Tests")]

namespace EMailCP.Core;

public static class CoreServices
{
    /// <summary>Everything the server and the command line share. The caller adds data protection.</summary>
    public static IServiceCollection AddEMailCPCore(
        this IServiceCollection services, IConfiguration configuration, string databasePath)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);

        // .NET only knows Unicode and Latin-1 by itself. A lot of mail uses windows-1252 and other code pages.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        var connection = new SqliteConnectionStringBuilder { DataSource = databasePath, ForeignKeys = true }.ToString();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(connection));
        services.AddSingleton(TimeProvider.System);
        services.AddOptions<MailOptions>().Bind(configuration.GetSection(MailOptions.Section))
            .ValidateDataAnnotations().ValidateOnStart();

        services.AddOptions<DavOptions>().Bind(configuration.GetSection(DavOptions.Section))
            .ValidateDataAnnotations().ValidateOnStart();

        services.AddOptions<ProviderSignInOptions>().Bind(configuration.GetSection(ProviderSignInOptions.Section))
            .Validate(o => o.Google.IsComplete && o.Microsoft.IsComplete, "Set both the ClientId and the ClientSecret of a provider, or neither.")
            .ValidateOnStart();

        services.AddSingleton<ISecretProtector, SecretProtector>();
        services.AddSingleton<SyncLocks>();
        services.AddSingleton<AccessTokens>();
        services.AddScoped<SignInService>();
        services.AddScoped<MailConnector>();
        services.AddScoped<IMailReceiver, MailReceiver>();
        services.AddScoped<MailSyncService>();
        services.AddScoped<MailAccountService>();
        services.AddScoped<MailQueryService>();
        services.AddScoped<AttachmentService>();
        services.AddScoped<MailboxWriter>();
        services.AddScoped<MailSender>();
        services.AddScoped<UserAdminService>();
        services.AddScoped<DavClient>();
        services.AddScoped<DavAccountService>();
        services.AddScoped<CalendarReader>();
        services.AddScoped<CalendarWriter>();
        services.AddScoped<TaskService>();
        services.AddScoped<ContactReader>();
        services.AddScoped<ChangeRecorder>();

        services.AddHttpClient(AccessTokens.HttpClientName, c =>
        {
            c.Timeout = TimeSpan.FromSeconds(30);
            c.MaxResponseContentBufferSize = 1024 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });

        // DavClient follows redirects itself, because a password may not go to every address.
        services.AddHttpClient(DavClient.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(15),
        });

        // Registered before Identity, which only adds a hasher when there is none yet.
        services.AddScoped<IPasswordHasher<AppUser>, Argon2PasswordHasher>();
        services.AddIdentityCore<AppUser>(o =>
            {
                // Length beats composition rules (NIST SP 800-63B).
                o.Password.RequiredLength = 12;
                o.Password.RequiredUniqueChars = 4;
                o.Password.RequireDigit = false;
                o.Password.RequireLowercase = false;
                o.Password.RequireUppercase = false;
                o.Password.RequireNonAlphanumeric = false;

                // SignInThrottle handles guessing per address. This account-wide lock is a second line against many
                // addresses at once, set high enough that a stranger cannot easily lock the real user out.
                o.Lockout.MaxFailedAccessAttempts = 100;
                o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
            })
            .AddUserStore<AppUserStore>()
            .AddTokenProvider<TotpTokenProvider>(TokenOptions.DefaultAuthenticatorProvider)
            .AddPasswordValidator<PasswordLengthValidator>();

        services.AddOpenIddict().AddCore(o => o.UseEntityFrameworkCore().UseDbContext<AppDbContext>());
        return services;
    }

    private sealed class PasswordLengthValidator : IPasswordValidator<AppUser>
    {
        public Task<IdentityResult> ValidateAsync(UserManager<AppUser> manager, AppUser user, string? password) =>
            Task.FromResult(password?.Length > Argon2PasswordHasher.MaxPasswordLength
                ? IdentityResult.Failed(new IdentityError
                {
                    Code = "PasswordTooLong",
                    Description = $"Passwords must be at most {Argon2PasswordHasher.MaxPasswordLength} characters.",
                })
                : IdentityResult.Success);
    }
}
