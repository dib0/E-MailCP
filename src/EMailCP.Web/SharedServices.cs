using EMailCP.Core;
using EMailCP.Core.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace EMailCP.Web;

/// <summary>Setup shared by the server and the command line, so both use the same database and keys.</summary>
public static class SharedServices
{
    public static IServiceCollection AddShared(
        this IServiceCollection services, IConfiguration configuration, AppOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        CreatePrivateFolder(options.DataPath);
        CreatePrivateFolder(options.KeyPath);

        services.AddSingleton(options);
        services.AddDataProtection()
            .SetApplicationName("EMailCP")
            .PersistKeysToFileSystem(new DirectoryInfo(options.KeyPath));
        return services.AddEMailCPCore(configuration, options.DatabasePath);
    }

    public static async Task MigrateDatabaseAsync(this IServiceProvider services, CancellationToken ct = default)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync(ct);
    }

    private static void CreatePrivateFolder(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
        }
        else
        {
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }
}
