using EMailCP.Web;
using EMailCP.Web.Cli;

// "emailcp user add bas" runs a command. Without a command the server starts.
if (CliProgram.IsCommand(args))
{
    var configuration = new ConfigurationBuilder()
        .SetBasePath(AppContext.BaseDirectory)
        .AddJsonFile("appsettings.json", optional: true)
        .AddEnvironmentVariables()
        .Build();
    return await CliProgram.RunAsync(args, configuration, new SystemConsole());
}

try
{
    var app = await ServerHost.BuildAsync(args);
    await app.RunAsync();
    return 0;
}
catch (InvalidOperationException ex) when (ex.Message.StartsWith("App__", StringComparison.Ordinal))
{
    // A configuration mistake deserves one clear line instead of a stack trace.
    await Console.Error.WriteLineAsync($"Configuration error: {ex.Message}");
    return 2;
}

/// <summary>Visible to the integration tests.</summary>
public sealed partial class Program;
