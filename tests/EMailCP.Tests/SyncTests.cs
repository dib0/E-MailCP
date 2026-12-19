using EMailCP.Core.Data;
using EMailCP.Core.Mail;
using EMailCP.Tests.Fakes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;

namespace EMailCP.Tests;

public sealed class ImapSyncTests
{
    [Fact]
    public async Task Caches_recent_mail_without_touching_the_mailbox()
    {
        using var server = new FakeImapServer();
        await using var fixture = await CoreFixture.CreateAsync();
        var now = fixture.Clock.Now;
        server.Inbox.Add(new(1, now.AddDays(-5), "too old"));
        server.Inbox.Add(new(2, now.AddDays(-2).AddMinutes(-5), "just too old"));
        server.Inbox.Add(new(3, now.AddDays(-2).AddMinutes(5), "a plain") { Attachment = true, Body = "Caf\u00e9 at noon" });
        server.Inbox.Add(new(4, now.AddHours(-1), "b html") { Html = true, Body = "<p>Hi <b>there</b></p>", Seen = true });
        server.Inbox.Add(new(5, now.AddMinutes(-1), "c attachment only") { Empty = true });
        server.Inbox.Add(new(6, now.AddMinutes(-1), "d huge") { ClaimedOctets = 99_000_000 });
        server.Inbox.Add(new(7, now.AddMinutes(-1), "e damaged") { Damaged = true, Body = "" });
        var id = await fixture.AddAccountAsync(CoreFixture.Input(server.Port));

        Assert.Equal(SyncOutcome.Success, await fixture.Get<MailSyncService>().SyncAsync(id, fixture.Ct));

        var mails = await fixture.MessagesAsync();
        Assert.Equal(["a plain", "b html", "c attachment only", "d huge", "e damaged"], mails.Select(m => m.Subject));
        Assert.Equal("Caf\u00e9 at noon", mails[0].Body);
        Assert.Equal("invoice.pdf (application/pdf, 1234 bytes)", mails[0].Attachments);
        Assert.Equal("\"Ann\" <ann@example.org>", mails[0].From);
        Assert.Equal("replies@example.org", mails[0].ReplyTo);
        Assert.Equal("3@example.org", mails[0].InternetMessageId);
        Assert.Equal("root@example.org", mails[0].References);
        Assert.Equal("7:3", mails[0].RemoteId);
        Assert.False(mails[0].IsRead);
        Assert.Equal("Hi there", mails[1].Body);
        Assert.True(mails[1].IsRead);
        Assert.Equal("", mails[2].Body);
        Assert.Contains("too large", mails[3].Body, StringComparison.Ordinal);
        Assert.Contains("damaged", mails[4].Body, StringComparison.Ordinal);

        // EXAMINE opens a folder read-only, and only PEEK leaves the unread flag alone.
        Assert.Contains(server.Commands, c => c.Contains("EXAMINE", StringComparison.Ordinal));
        Assert.DoesNotContain(server.Commands, c => c.Contains("SELECT", StringComparison.Ordinal)
            || c.Contains("STORE", StringComparison.Ordinal) || c.Contains("EXPUNGE", StringComparison.Ordinal)
            || c.Contains("BODY[", StringComparison.Ordinal));

        var account = await fixture.AccountAsync(id);
        Assert.Null(account.LastError);
        Assert.Equal(now.UtcDateTime, account.LastSuccessUtc);
        Assert.Equal(now.UtcDateTime.AddMinutes(5), account.NextCheckUtc);
    }

    [Fact]
    public async Task Second_check_follows_flags_deletions_and_new_mail()
    {
        using var server = new FakeImapServer();
        await using var fixture = await CoreFixture.CreateAsync();
        var now = fixture.Clock.Now;
        server.Inbox.Add(new(1, now.AddHours(-3), "a deleted"));
        server.Inbox.Add(new(2, now.AddHours(-2), "b becomes read"));
        server.Inbox.Add(new(3, now.AddHours(-1), "c becomes unread") { Seen = true });
        var id = await fixture.AddAccountAsync(CoreFixture.Input(server.Port));
        var sync = fixture.Get<MailSyncService>();
        await sync.SyncAsync(id, fixture.Ct);
        var firstIds = (await fixture.MessagesAsync()).ToDictionary(m => m.Subject, m => m.Id);

        server.Inbox.RemoveAt(0);
        server.Inbox[0].Seen = true;
        server.Inbox[1].Seen = false;
        server.Inbox.Add(new(4, now, "d new"));
        await sync.SyncAsync(id, fixture.Ct);

        var mails = await fixture.MessagesAsync();
        Assert.Equal(["b becomes read", "c becomes unread", "d new"], mails.Select(m => m.Subject));
        Assert.True(mails[0].IsRead);
        Assert.False(mails[1].IsRead);
        Assert.Equal(firstIds["b becomes read"], mails[0].Id);

        // Renumbered mailbox: everything is fetched again and the old copies go.
        server.UidValidity = 8;
        await sync.SyncAsync(id, fixture.Ct);
        Assert.All(await fixture.MessagesAsync(), m => Assert.StartsWith("8:", m.RemoteId, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Expired_mail_leaves_the_cache()
    {
        using var server = new FakeImapServer();
        await using var fixture = await CoreFixture.CreateAsync();
        server.Inbox.Add(new(1, fixture.Clock.Now, "x"));
        var id = await fixture.AddAccountAsync(CoreFixture.Input(server.Port));
        var sync = fixture.Get<MailSyncService>();
        await sync.SyncAsync(id, fixture.Ct);
        Assert.Single(await fixture.MessagesAsync());

        Assert.Equal(0, await sync.PurgeExpiredAsync(fixture.Ct));
        fixture.Clock.Now = fixture.Clock.Now.AddDays(2).AddMinutes(1);
        Assert.Equal(1, await sync.PurgeExpiredAsync(fixture.Ct));
        await sync.SyncAsync(id, fixture.Ct);
        Assert.Empty(await fixture.MessagesAsync());
    }

    [Fact]
    public async Task Reads_several_folders_and_reports_a_missing_one()
    {
        using var server = new FakeImapServer();
        await using var fixture = await CoreFixture.CreateAsync();
        server.Folders["Invoices"] = [new(1, fixture.Clock.Now, "from invoices")];
        server.Inbox.Add(new(1, fixture.Clock.Now, "from inbox"));
        var input = CoreFixture.Input(server.Port);
        input.Folders = "INBOX, Missing, Invoices";
        var id = await fixture.AddAccountAsync(input);
        var sync = fixture.Get<MailSyncService>();

        Assert.Equal(SyncOutcome.Failed, await sync.SyncAsync(id, fixture.Ct));
        Assert.Equal(["INBOX", "Invoices"], (await fixture.MessagesAsync()).Select(m => m.Folder));
        Assert.Contains("Missing", (await fixture.AccountAsync(id)).LastError, StringComparison.Ordinal);

        // A folder that is no longer selected disappears from the cache.
        input.Folders = "INBOX";
        input.IncomingPassword = null;
        Assert.Empty(await fixture.Get<MailAccountService>().SaveAsync(fixture.UserId, id, input, fixture.Ct));
        Assert.Equal(SyncOutcome.Success, await sync.SyncAsync(id, fixture.Ct));
        Assert.Equal("from inbox", Assert.Single(await fixture.MessagesAsync()).Subject);
    }

    [Fact]
    public async Task Large_backlog_is_spread_over_checks_newest_first()
    {
        using var server = new FakeImapServer();
        await using var fixture = await CoreFixture.CreateAsync(new() { ["Mail:MaxNewMessagesPerCheck"] = "2" });
        for (uint i = 1; i <= 3; i++)
        {
            server.Inbox.Add(new(i, fixture.Clock.Now.AddHours(-4 + i), $"mail {i}"));
        }

        var id = await fixture.AddAccountAsync(CoreFixture.Input(server.Port));
        var sync = fixture.Get<MailSyncService>();
        await sync.SyncAsync(id, fixture.Ct);
        Assert.Equal(["mail 2", "mail 3"], (await fixture.MessagesAsync()).Select(m => m.Subject));
        await sync.SyncAsync(id, fixture.Ct);
        Assert.Equal(3, (await fixture.MessagesAsync()).Count);
    }
}

public sealed class Pop3SyncTests
{
    private static MailAccountInput Input(FakeServer server) => CoreFixture.Input(server.Port, IncomingProtocol.Pop3);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Caches_recent_mail_with_and_without_top(bool top)
    {
        using var server = new FakePop3Server { SupportsTop = top };
        await using var fixture = await CoreFixture.CreateAsync();
        var now = fixture.Clock.Now;
        server.Add("u1", now.AddDays(-3), "old");
        server.Add("u2", now.AddDays(-1), "a first");
        server.Add("u3", now.AddHours(-1), "b html", "<p>Rich</p>", "Content-Type: text/html\r\n");
        server.Add("u4", now, "c file",
            "--x\r\nContent-Type: text/plain\r\n\r\nSee file\r\n--x\r\nContent-Type: application/pdf; name=\"f.pdf\"\r\n"
            + "Content-Disposition: attachment; filename=\"f.pdf\"\r\n\r\nzz\r\n--x--", "Content-Type: multipart/mixed; boundary=x\r\n");
        var id = await fixture.AddAccountAsync(Input(server));
        var sync = fixture.Get<MailSyncService>();

        Assert.Equal(SyncOutcome.Success, await sync.SyncAsync(id, fixture.Ct));

        var mails = await fixture.MessagesAsync();
        Assert.Equal(["a first", "b html", "c file"], mails.Select(m => m.Subject));
        Assert.Equal("Hello from POP3", mails[0].Body.Trim());
        Assert.Equal("Rich", mails[1].Body);
        Assert.Equal("f.pdf (application/pdf)", mails[2].Attachments);
        Assert.DoesNotContain(server.Commands, c => c.StartsWith("DELE", StringComparison.Ordinal));

        // Known messages are not downloaded again, and stay cached when another client empties the mailbox.
        server.Commands.Clear();
        await sync.SyncAsync(id, fixture.Ct);
        Assert.DoesNotContain(server.Commands, c => c.StartsWith("RETR", StringComparison.Ordinal) && c != "RETR 1");
        server.Mails.Clear();
        await sync.SyncAsync(id, fixture.Ct);
        Assert.Equal(3, (await fixture.MessagesAsync()).Count);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task Oversized_mail_is_never_downloaded(bool top, int expected)
    {
        using var server = new FakePop3Server { SupportsTop = top };
        await using var fixture = await CoreFixture.CreateAsync(new() { ["Mail:MaxMessageBytes"] = "1024" });
        server.Add("big", fixture.Clock.Now, "big", new string('x', 2000));
        var id = await fixture.AddAccountAsync(Input(server));

        await fixture.Get<MailSyncService>().SyncAsync(id, fixture.Ct);

        var mails = await fixture.MessagesAsync();
        Assert.Equal(expected, mails.Count);
        Assert.All(mails, m => Assert.Contains("too large", m.Body, StringComparison.Ordinal));
        Assert.DoesNotContain(server.Commands, c => c.StartsWith("RETR", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Long_text_is_cut_and_marked()
    {
        using var server = new FakePop3Server();
        await using var fixture = await CoreFixture.CreateAsync(new() { ["Mail:MaxBodyChars"] = "1000" });
        server.Add("long", fixture.Clock.Now, "long", string.Join("\r\n", Enumerable.Repeat(new string('x', 70), 30)));
        var id = await fixture.AddAccountAsync(Input(server));

        await fixture.Get<MailSyncService>().SyncAsync(id, fixture.Ct);

        var mail = Assert.Single(await fixture.MessagesAsync());
        Assert.True(mail.BodyTruncated);
        Assert.Equal(1000, mail.Body.Length);
    }

    [Fact]
    public async Task Damaged_mail_does_not_block_the_rest()
    {
        using var server = new FakePop3Server();
        await using var fixture = await CoreFixture.CreateAsync();
        server.Add("ok", fixture.Clock.Now, "fine");
        server.Mails.Add(("bad", "\u0001\u0002 no headers\r\n\r\n"));
        var id = await fixture.AddAccountAsync(Input(server));

        var sync = fixture.Get<MailSyncService>();
        Assert.Equal(SyncOutcome.Success, await sync.SyncAsync(id, fixture.Ct));
        Assert.Equal(SyncOutcome.Success, await sync.SyncAsync(id, fixture.Ct));
        Assert.Equal(["(damaged message)", "fine"], (await fixture.MessagesAsync()).Select(m => m.Subject));
    }

    [Fact]
    public async Task Server_without_uidl_gives_a_clear_error()
    {
        using var server = new FakePop3Server { SupportsUidl = false };
        await using var fixture = await CoreFixture.CreateAsync();
        var id = await fixture.AddAccountAsync(Input(server));

        Assert.Equal(SyncOutcome.Failed, await fixture.Get<MailSyncService>().SyncAsync(id, fixture.Ct));
        Assert.Contains("UIDL", (await fixture.AccountAsync(id)).LastError, StringComparison.Ordinal);
    }

    [Fact]
    public void Received_date_prefers_the_own_server_and_never_lies_in_the_future()
    {
        var now = new DateTime(2026, 5, 20, 12, 0, 0, DateTimeKind.Utc);
        var headers = new HeaderList
        {
            { HeaderId.Received, "from x by y; Wed, 20 May 2026 10:00:00 +0000" },
            { HeaderId.Date, "Fri, 01 Jan 2010 10:00:00 +0000" },
        };
        Assert.Equal(now.AddHours(-2), MailReceiver.ReceivedDate(headers, now));

        headers[HeaderId.Received] = "nonsense";
        Assert.Equal(2010, MailReceiver.ReceivedDate(headers, now).Year);
        headers[HeaderId.Date] = "Fri, 01 Jan 2100 10:00:00 +0000";
        Assert.Equal(now, MailReceiver.ReceivedDate(headers, now));
        Assert.Equal(now, MailReceiver.ReceivedDate([], now));
    }
}

public sealed class SyncRuleTests
{
    /// <summary>Runs test code at the moment the mail server would be contacted.</summary>
    private sealed class StubReceiver : IMailReceiver
    {
        public Func<CancellationToken, Task> OnFetch { get; set; } = _ => Task.CompletedTask;

        public async Task<IReadOnlyList<FolderResult>> FetchAsync(
            MailAccount account, DateTime cutoffUtc, ILookup<string, string> knownByFolder, CancellationToken ct)
        {
            await OnFetch(ct);
            return [new FolderResult("INBOX", [new CachedMessage { RemoteId = "1", ReceivedUtc = cutoffUtc.AddHours(1) }], null)];
        }
    }

    private static Task<CoreFixture> CreateAsync(StubReceiver stub, Dictionary<string, string?>? settings = null) =>
        CoreFixture.CreateAsync(settings, s => s.AddSingleton<IMailReceiver>(stub));

    [Fact]
    public async Task Wrong_password_is_reported_and_waits_longer_each_time()
    {
        using var server = new FakeImapServer();
        await using var fixture = await CoreFixture.CreateAsync();
        var input = CoreFixture.Input(server.Port);
        input.IncomingPassword = "wrong";
        var id = await fixture.AddAccountAsync(input);
        var sync = fixture.Get<MailSyncService>();

        Assert.Equal(SyncOutcome.Failed, await sync.SyncAsync(id, fixture.Ct));
        Assert.Equal(SyncOutcome.Failed, await sync.SyncAsync(id, fixture.Ct));

        var account = await fixture.AccountAsync(id);
        Assert.Equal("The mail server refused the user name or password.", account.LastError);
        Assert.Equal(2, account.ConsecutiveFailures);
        Assert.Null(account.LastSuccessUtc);
        Assert.Equal(fixture.Clock.Now.UtcDateTime.AddMinutes(10), account.NextCheckUtc);
    }

    [Theory]
    [InlineData(5, 0, 5)]
    [InlineData(5, 1, 5)]
    [InlineData(5, 3, 20)]
    [InlineData(5, 50, 60)]
    [InlineData(120, 9, 120)]
    public void Backoff_is_bounded(int interval, int failures, int expected) =>
        Assert.Equal(expected, MailSyncService.NextDelayMinutes(interval, failures));

    [Fact]
    public async Task Only_due_active_accounts_of_active_users_are_checked()
    {
        await using var fixture = await CoreFixture.CreateAsync();
        var sync = fixture.Get<MailSyncService>();
        var due = await fixture.AddAccountAsync(CoreFixture.Input());
        var paused = CoreFixture.Input();
        (paused.DisplayName, paused.IsEnabled) = ("Paused", false);
        await fixture.AddAccountAsync(paused);

        Assert.Equal([due], await sync.DueAccountsAsync(fixture.Ct));
        await fixture.Db.Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.IsDisabled, true));
        Assert.Empty(await sync.DueAccountsAsync(fixture.Ct));
        await fixture.Db.Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.IsDisabled, false));
        await fixture.Db.MailAccounts.ExecuteUpdateAsync(s => s.SetProperty(a => a.NextCheckUtc, fixture.Clock.Now.UtcDateTime.AddMinutes(1)));
        Assert.Empty(await sync.DueAccountsAsync(fixture.Ct));
    }

    [Fact]
    public async Task One_account_is_never_checked_twice_at_once()
    {
        var stub = new StubReceiver();
        await using var fixture = await CreateAsync(stub);
        var id = await fixture.AddAccountAsync(CoreFixture.Input());
        var inner = SyncOutcome.Success;
        stub.OnFetch = async _ =>
        {
            await using var scope = fixture.NewScope();
            inner = await scope.ServiceProvider.GetRequiredService<MailSyncService>().SyncAsync(id, fixture.Ct);
        };

        Assert.Equal(SyncOutcome.Success, await fixture.Get<MailSyncService>().SyncAsync(id, fixture.Ct));
        Assert.Equal(SyncOutcome.AlreadyRunning, inner);
        Assert.Equal(SyncOutcome.NotFound, await fixture.Get<MailSyncService>().SyncAsync(Guid.NewGuid(), fixture.Ct));
    }

    [Fact]
    public async Task Result_is_dropped_when_the_account_changed_or_vanished_meanwhile()
    {
        var stub = new StubReceiver();
        await using var fixture = await CreateAsync(stub);
        var id = await fixture.AddAccountAsync(CoreFixture.Input());
        var sync = fixture.Get<MailSyncService>();

        var edited = fixture.Clock.Now.UtcDateTime.AddSeconds(5);
        stub.OnFetch = _ => fixture.Db.MailAccounts.ExecuteUpdateAsync(s => s
            .SetProperty(a => a.IncomingHost, "other.example.com").SetProperty(a => a.NextCheckUtc, edited));
        await sync.SyncAsync(id, fixture.Ct);
        Assert.Empty(await fixture.MessagesAsync());
        Assert.Equal(edited, (await fixture.AccountAsync(id)).NextCheckUtc);

        stub.OnFetch = _ => fixture.Db.MailAccounts.ExecuteDeleteAsync();
        await sync.SyncAsync(id, fixture.Ct);
        Assert.Empty(await fixture.MessagesAsync());
    }

    [Fact]
    public async Task Stopping_the_server_is_not_an_account_error()
    {
        var stub = new StubReceiver();
        await using var fixture = await CreateAsync(stub);
        var id = await fixture.AddAccountAsync(CoreFixture.Input());
        using var stop = new CancellationTokenSource();
        stub.OnFetch = ct =>
        {
            stop.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Get<MailSyncService>().SyncAsync(id, stop.Token));
        Assert.Null((await fixture.AccountAsync(id)).LastError);
    }
}
