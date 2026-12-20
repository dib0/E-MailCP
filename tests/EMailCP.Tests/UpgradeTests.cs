using EMailCP.Core.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace EMailCP.Tests;

public sealed class UpgradeTests
{
    /// <summary>SQLite rebuilds whole tables for some changes. That must not take the content along.</summary>
    [Fact]
    public async Task Database_of_an_older_version_keeps_its_content()
    {
        var folder = Directory.CreateTempSubdirectory("emailcp-upgrade").FullName;
        try
        {
            var connection = $"Data Source={Path.Combine(folder, "old.db")};Foreign Keys=True";
            await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
            var migrator = db.GetService<IMigrator>();
            var all = db.Database.GetMigrations().ToList();
            var (user, mail, dav) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

            // Version 1.1 had no calendars yet.
            var calendars = all.FindIndex(m => m.EndsWith("_Calendars", StringComparison.Ordinal));
            await migrator.MigrateAsync(all[calendars - 1]);
            await AddAsync(db, "AspNetUsers", new() { ["Id"] = user, ["UserName"] = "bas" });
            await AddAsync(db, "MailAccounts", new() { ["Id"] = mail, ["UserId"] = user, ["IncomingPasswordProtected"] = "secret" });
            await AddAsync(db, "Messages", new() { ["Id"] = Guid.NewGuid(), ["MailAccountId"] = mail, ["Subject"] = "Kept" });
            await migrator.MigrateAsync(all[calendars]);
            await AddAsync(db, "DavAccounts", new() { ["Id"] = dav, ["UserId"] = user });
            await AddAsync(db, "DavCollections", new() { ["Id"] = Guid.NewGuid(), ["DavAccountId"] = dav, ["Name"] = "Work" });

            await db.Database.MigrateAsync();

            var account = await db.MailAccounts.Include(a => a.Messages).SingleAsync();
            Assert.Equal(("secret", "Kept", "", false, false, null), (account.IncomingPasswordProtected, account.Messages.Single().Subject,
                account.AllowedRecipients, account.DraftsEnabled, account.SaveSentCopy, account.LoginId));
            var calendar = (await db.DavAccounts.Include(a => a.Collections).SingleAsync()).Collections.Single();
            Assert.True(calendar is { Name: "Work", HasEvents: true, HasTasks: false, HasContacts: false });
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>Adds a row with empty values for everything that is not given.</summary>
    private static async Task AddAsync(AppDbContext db, string table, Dictionary<string, object> values)
    {
        await db.Database.OpenConnectionAsync();
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        await using (var info = connection.CreateCommand())
        {
            info.CommandText = $"SELECT name, type FROM pragma_table_info('{table}') WHERE \"notnull\" = 1";
            await using var reader = await info.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var (name, isNumber) = (reader.GetString(0), reader.GetString(1) == "INTEGER");
                values.TryAdd(name, name.EndsWith("Utc", StringComparison.Ordinal) ? "2026-01-01 00:00:00" : isNumber ? 0 : "");
            }
        }

        await using var insert = connection.CreateCommand();
        insert.CommandText = $"INSERT INTO {table} ({string.Join(',', values.Keys.Select(k => $"\"{k}\""))}) VALUES ({string.Join(',', values.Keys.Select(k => "$" + k))})";
        foreach (var (key, value) in values)
        {
            insert.Parameters.AddWithValue("$" + key, value);
        }

        Assert.Equal(1, await insert.ExecuteNonQueryAsync());
    }
}
