using System.CommandLine;
using System.Globalization;
using System.Security.Cryptography;
using EMailCP.Core.Security;

namespace EMailCP.Web.Cli;

/// <summary>Management commands. Inside Docker: docker exec -it emailcp emailcp user add bas</summary>
public static class CliProgram
{
    private const string GeneratedCharacters = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz23456789";

    /// <summary>Arguments that start with a word are commands; "--Key=value" arguments configure the server.</summary>
    public static bool IsCommand(string[] args) =>
        args is [var first, ..] && (first is "-h" or "-?" or "--help" or "--version" || !first.StartsWith('-') && !first.StartsWith('/'));

    public static Task<int> RunAsync(string[] args, IConfiguration configuration, IConsole console)
    {
        ArgumentNullException.ThrowIfNull(console);
        var root = new RootCommand("E-MailCP: e-mail for AI assistants. Without a command the server starts.")
        {
            new Command("user", "Manage portal users.")
            {
                UserCommand("add", "Create a user.", withPassword: true, "created",
                    (service, name, password) => service.AddAsync(name, password)),
                UserCommand("reset-password", "Set a new password and sign the user out everywhere.", withPassword: true,
                    "updated", (service, name, password) => service.ResetPasswordAsync(name, password)),
                UserCommand("disable-2fa", "Turn off two-factor authentication, for a lost phone.", withPassword: false,
                    "updated", (service, name, _) => service.DisableTwoFactorAsync(name)),
                UserCommand("disable", "Block a user and all connected AI clients.", withPassword: false,
                    "disabled", (service, name, _) => service.SetDisabledAsync(name, true)),
                UserCommand("enable", "Unblock a user.", withPassword: false,
                    "enabled", (service, name, _) => service.SetDisabledAsync(name, false)),
                UserCommand("delete", "Delete a user with all mail accounts and cached mail.", withPassword: false,
                    "deleted", (service, name, _) => service.DeleteAsync(name)),
                ListCommand(),
            },
            HealthCommand(),
        };
        return root.Parse(args).InvokeAsync(new InvocationConfiguration { Output = console.Out, Error = console.Error });

        Command UserCommand(string verb, string description, bool withPassword, string done,
            Func<UserAdminService, string, string, Task<string?>> action)
        {
            var name = new Argument<string>("name") { Description = "User name." };
            var command = new Command(verb, description) { name };
            var generate = new Option<bool>("--generate") { Description = "Create a random password and print it once." };
            if (withPassword)
            {
                // There is no --password option on purpose: other processes and the shell history could read it.
                command.Add(generate);
            }

            command.SetAction(async (result, ct) =>
            {
                var user = result.GetRequiredValue(name);
                var password = "";
                var generated = withPassword && result.GetValue(generate);
                if (generated)
                {
                    password = RandomNumberGenerator.GetString(GeneratedCharacters, 24);
                }
                else if (withPassword && !TryAskPassword(console, out password))
                {
                    return 1;
                }

                var error = await WithServiceAsync(configuration, s => action(s, user, password), ct);
                if (error is not null)
                {
                    await console.Error.WriteLineAsync(error);
                    return 1;
                }

                await console.Out.WriteLineAsync($"User \"{user}\" {done}.");
                if (generated)
                {
                    await console.Out.WriteLineAsync($"Password: {password}");
                }

                return 0;
            });
            return command;
        }

        Command ListCommand()
        {
            var command = new Command("list", "Show all users.");
            command.SetAction(async (_, ct) =>
            {
                var users = await WithServiceAsync(configuration, s => s.ListAsync(ct), ct);
                foreach (var user in users)
                {
                    await console.Out.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                        $"{user.UserName,-24} {(user.IsDisabled ? "disabled" : "active"),-9} {(user.TwoFactorEnabled ? "2fa" : "no 2fa"),-7} created {user.CreatedUtc:yyyy-MM-dd}"));
                }

                return 0;
            });
            return command;
        }

        Command HealthCommand()
        {
            var command = new Command("healthcheck", "Check the running server. Used by Docker.");
            command.SetAction(async (_, ct) =>
            {
                var port = (configuration["ASPNETCORE_HTTP_PORTS"] ?? "8080").Split(';')[0];
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                try
                {
                    using var response = await client.GetAsync(new Uri($"http://127.0.0.1:{port}/health"), ct);
                    return response.IsSuccessStatusCode ? 0 : 1;
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                {
                    await console.Error.WriteLineAsync("The server does not answer.");
                    return 1;
                }
            });
            return command;
        }
    }

    private static bool TryAskPassword(IConsole console, out string password)
    {
        password = console.ReadSecret("Password: ") ?? "";
        if (console.IsInteractive && password != console.ReadSecret("Repeat password: "))
        {
            console.Error.WriteLine("The passwords are not the same.");
            return false;
        }

        return true;
    }

    private static async Task<T> WithServiceAsync<T>(
        IConfiguration configuration, Func<UserAdminService, Task<T>> action, CancellationToken ct)
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddConsole().SetMinimumLevel(LogLevel.Error));
        services.AddShared(configuration, AppOptions.Load(configuration));
        await using var provider = services.BuildServiceProvider();
        await provider.MigrateDatabaseAsync(ct);
        await using var scope = provider.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<UserAdminService>());
    }
}
