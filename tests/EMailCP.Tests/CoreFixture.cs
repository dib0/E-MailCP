using EMailCP.Core;
using EMailCP.Core.Data;
using EMailCP.Core.Mail;
using EMailCP.Core.Security;
using EMailCP.Tests.Fakes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace EMailCP.Tests;

/// <summary>A clock the test can move.</summary>
public sealed class TestClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 5, 20, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>The real core services on a real SQLite file in a temporary folder.</summary>
public sealed class CoreFixture : IAsyncDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("emailcp-test").FullName;
    private readonly ServiceProvider _provider;
    private readonly AsyncServiceScope _scope;

    private CoreFixture(Dictionary<string, string?> settings, Action<IServiceCollection>? configure)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        services.AddEMailCPCore(configuration, Path.Combine(_folder, "test.db"));
        services.AddSingleton<TimeProvider>(Clock);
        configure?.Invoke(services);
        _provider = services.BuildServiceProvider(validateScopes: true);
        _scope = _provider.CreateAsyncScope();
    }

    public TestClock Clock { get; } = new();
    public Guid UserId { get; private set; }
    public AppDbContext Db => Get<AppDbContext>();
    public CancellationToken Ct => CancellationToken.None;

    public static async Task<CoreFixture> CreateAsync(
        Dictionary<string, string?>? settings = null, Action<IServiceCollection>? configure = null)
    {
        var fixture = new CoreFixture(settings ?? [], configure);
        await fixture.Db.Database.MigrateAsync();
        fixture.UserId = await fixture.AddUserAsync("bas");
        return fixture;
    }

    public T Get<T>() where T : notnull => _scope.ServiceProvider.GetRequiredService<T>();

    public AsyncServiceScope NewScope() => _provider.CreateAsyncScope();

    public async Task<Guid> AddUserAsync(string name)
    {
        var user = new AppUser { Id = Guid.NewGuid(), UserName = name, NormalizedUserName = name.ToUpperInvariant(), SecurityStamp = "s" };
        Db.Users.Add(user);
        await Db.SaveChangesAsync();
        Db.ChangeTracker.Clear();
        return user.Id;
    }

    public static MailAccountInput Input(int port = 143, IncomingProtocol protocol = IncomingProtocol.Imap, int? smtpPort = null) => new()
    {
        DisplayName = "Work",
        EmailAddress = FakeServer.User,
        Protocol = protocol,
        IncomingHost = "127.0.0.1",
        IncomingPort = port,
        IncomingSecurity = ConnectionSecurity.None,
        IncomingUsername = FakeServer.User,
        IncomingPassword = FakeServer.Password,
        SmtpHost = smtpPort is null ? null : "127.0.0.1",
        SmtpPort = smtpPort ?? 25,
        SmtpSecurity = ConnectionSecurity.None,
        SendEnabled = smtpPort is not null,
    };

    /// <summary>Saves an account and returns its id.</summary>
    public async Task<Guid> AddAccountAsync(MailAccountInput input, Guid? owner = null)
    {
        Assert.Empty(await Get<MailAccountService>().SaveAsync(owner ?? UserId, null, input, Ct));
        Db.ChangeTracker.Clear();
        return await Db.MailAccounts.Where(a => a.DisplayName == input.DisplayName && a.UserId == (owner ?? UserId))
            .Select(a => a.Id).SingleAsync();
    }

    public Task<MailAccount> AccountAsync(Guid id) => Db.MailAccounts.AsNoTracking().SingleAsync(a => a.Id == id);

    public Task<List<CachedMessage>> MessagesAsync() =>
        Db.Messages.AsNoTracking().OrderBy(m => m.Subject).ToListAsync();

    public async Task<Guid> AddMessageAsync(Guid accountId, string subject, Action<CachedMessage>? change = null)
    {
        var message = new CachedMessage
        {
            Id = Guid.NewGuid(),
            MailAccountId = accountId,
            RemoteId = Guid.NewGuid().ToString(),
            Subject = subject,
            From = "Ann <ann@example.org>",
            To = FakeServer.User,
            Body = "Text of " + subject,
            InternetMessageId = $"{Guid.NewGuid():N}@example.org",
            ReceivedUtc = Clock.Now.UtcDateTime.AddHours(-1),
        };
        change?.Invoke(message);
        Db.Messages.Add(message);
        await Db.SaveChangesAsync();
        Db.ChangeTracker.Clear();
        return message.Id;
    }

    public async ValueTask DisposeAsync()
    {
        await _scope.DisposeAsync();
        await _provider.DisposeAsync();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, recursive: true);
    }
}
