using System.Net.Sockets;
using EMailCP.Core.Data;
using EMailCP.Core.Mail;
using EMailCP.Core.Security;
using EMailCP.Tests.Fakes;
using MailKit.Security;
using Microsoft.EntityFrameworkCore;

namespace EMailCP.Tests;

public sealed class MailAccountServiceTests
{
    [Fact]
    public async Task Saves_with_defaults_and_encrypted_password()
    {
        await using var fixture = await CoreFixture.CreateAsync();
        var account = await fixture.AccountAsync(await fixture.AddAccountAsync(CoreFixture.Input()));

        Assert.Equal(5, account.CheckIntervalMinutes);
        Assert.Equal(2, account.RetentionDays);
        Assert.False(account.SendEnabled);
        Assert.DoesNotContain(FakeServer.Password, account.IncomingPasswordProtected, StringComparison.Ordinal);
        Assert.Equal(FakeServer.Password, fixture.Get<ISecretProtector>().Unprotect(account.IncomingPasswordProtected));
        Assert.Equal(DateTimeKind.Utc, account.NextCheckUtc.Kind);
    }

    [Fact]
    public async Task Users_cannot_reach_each_others_accounts()
    {
        await using var fixture = await CoreFixture.CreateAsync();
        var service = fixture.Get<MailAccountService>();
        var id = await fixture.AddAccountAsync(CoreFixture.Input());
        var stranger = await fixture.AddUserAsync("eve");

        Assert.Empty(await service.ListAsync(stranger, fixture.Ct));
        Assert.Null(await service.FindAsync(stranger, id, fixture.Ct));
        Assert.NotEmpty(await service.SaveAsync(stranger, id, CoreFixture.Input(), fixture.Ct));
        Assert.False(await service.DeleteAsync(stranger, id, fixture.Ct));
        Assert.Single(await service.ListAsync(fixture.UserId, fixture.Ct));
        Assert.True(await service.DeleteAsync(fixture.UserId, id, fixture.Ct));
    }

    [Fact]
    public async Task Rejects_invalid_input()
    {
        await using var fixture = await CoreFixture.CreateAsync();
        async Task<IEnumerable<string>> Errors(Action<MailAccountInput> change)
        {
            var input = CoreFixture.Input();
            change(input);
            return (await fixture.Get<MailAccountService>().SaveAsync(fixture.UserId, null, input, fixture.Ct)).Select(e => e.Field);
        }

        Assert.Contains("EmailAddress", await Errors(i => i.EmailAddress = "nope"));
        Assert.Contains("IncomingHost", await Errors(i => i.IncomingHost = "http://mail.example.com"));
        Assert.Contains("SmtpHost", await Errors(i => i.SmtpHost = "bad host"));
        Assert.Contains("SmtpHost", await Errors(i => i.SendEnabled = true));
        Assert.Contains("IncomingPassword", await Errors(i => i.IncomingPassword = ""));
        Assert.Contains("SmtpPassword", await Errors(i => (i.SmtpHost, i.SmtpUsername) = ("smtp.example.com", "other")));
        Assert.Contains("CheckIntervalMinutes", await Errors(i => i.CheckIntervalMinutes = 0));
        Assert.Contains("RetentionDays", await Errors(i => i.RetentionDays = 91));
        Assert.Contains("IncomingPort", await Errors(i => i.IncomingPort = 70000));
        Assert.Contains("Protocol", await Errors(i => i.Protocol = (IncomingProtocol)9));
        Assert.Empty(await fixture.Db.MailAccounts.ToListAsync());
    }

    [Fact]
    public async Task Stored_password_never_follows_to_another_server()
    {
        await using var fixture = await CoreFixture.CreateAsync();
        var service = fixture.Get<MailAccountService>();
        var start = CoreFixture.Input(smtpPort: 25);
        var id = await fixture.AddAccountAsync(start);
        async Task<IReadOnlyList<FieldError>> Change(Action<MailAccountInput> change)
        {
            fixture.Db.ChangeTracker.Clear();
            var input = MailAccountInput.From(await fixture.AccountAsync(id));
            change(input);
            return await service.SaveAsync(fixture.UserId, id, input, fixture.Ct);
        }

        Assert.Empty(await Change(i => i.DisplayName = "Renamed"));
        Assert.Equal("IncomingPassword", Assert.Single(await Change(i => i.IncomingHost = "evil.example.com")).Field);
        Assert.Equal("IncomingPassword", Assert.Single(await Change(i => i.IncomingPort = 1143)).Field);
        Assert.Equal("IncomingPassword", Assert.Single(await Change(i => i.IncomingSecurity = ConnectionSecurity.Tls)).Field);
        Assert.Equal("IncomingPassword", Assert.Single(await Change(i => i.SmtpHost = "evil.example.com")).Field);
        Assert.Equal("SmtpPassword", Assert.Single(await Change(i => i.SmtpUsername = "separate")).Field);

        Assert.Empty(await Change(i => (i.SmtpUsername, i.SmtpPassword) = ("separate", "other-password")));
        var stored = (await fixture.AccountAsync(id)).SmtpPasswordProtected!;
        Assert.Equal("other-password", fixture.Get<ISecretProtector>().Unprotect(stored));
        Assert.Equal("SmtpPassword", Assert.Single(await Change(i => i.SmtpPort = 26)).Field);
        Assert.Equal("IncomingPassword", Assert.Single(await Change(i => i.SmtpUsername = null)).Field);
        Assert.Empty(await Change(i => (i.SmtpUsername, i.IncomingPassword) = (null, "again")));
        Assert.Null((await fixture.AccountAsync(id)).SmtpPasswordProtected);
    }

    [Fact]
    public async Task Cache_is_cleared_only_when_it_is_another_mailbox()
    {
        await using var fixture = await CoreFixture.CreateAsync();
        var service = fixture.Get<MailAccountService>();
        var id = await fixture.AddAccountAsync(CoreFixture.Input());
        await fixture.AddMessageAsync(id, "x");

        var input = CoreFixture.Input();
        input.RetentionDays = 7;
        Assert.Empty(await service.SaveAsync(fixture.UserId, id, input, fixture.Ct));
        Assert.Equal(1, (await service.MessageCountsAsync(fixture.UserId, fixture.Ct))[id]);

        input.IncomingUsername = "someone-else";
        Assert.Empty(await service.SaveAsync(fixture.UserId, id, input, fixture.Ct));
        Assert.Empty(await fixture.MessagesAsync());
    }

    [Fact]
    public async Task Number_of_accounts_is_limited()
    {
        await using var fixture = await CoreFixture.CreateAsync();
        for (var i = 0; i < MailAccountService.MaxAccountsPerUser; i++)
        {
            fixture.Db.MailAccounts.Add(new MailAccount { Id = Guid.NewGuid(), UserId = fixture.UserId });
        }

        await fixture.Db.SaveChangesAsync();
        Assert.Single(await fixture.Get<MailAccountService>().SaveAsync(fixture.UserId, null, CoreFixture.Input(), fixture.Ct));
    }

    [Theory]
    [InlineData(IncomingProtocol.Imap)]
    [InlineData(IncomingProtocol.Pop3)]
    public async Task Connection_test_signs_in_without_saving(IncomingProtocol protocol)
    {
        using FakeServer incoming = protocol == IncomingProtocol.Imap ? new FakeImapServer() : new FakePop3Server();
        using var smtp = new FakeSmtpServer();
        await using var fixture = await CoreFixture.CreateAsync();
        var service = fixture.Get<MailAccountService>();
        var input = CoreFixture.Input(incoming.Port, protocol, smtp.Port);

        Assert.Empty(await service.TestAsync(fixture.UserId, null, input, fixture.Ct));
        Assert.Contains(smtp.Commands, c => c.StartsWith("AUTH", StringComparison.Ordinal));

        (input.SmtpUsername, input.SmtpPassword) = ("other", "wrong");
        Assert.Single(await service.TestAsync(fixture.UserId, null, input, fixture.Ct));
        input.IncomingPassword = null;
        Assert.Equal("IncomingPassword", Assert.Single(await service.TestAsync(fixture.UserId, null, input, fixture.Ct)).Field);
        Assert.Empty(await fixture.Db.MailAccounts.ToListAsync());
    }

    [Theory]
    [InlineData(ConnectionSecurity.Tls)]
    [InlineData(ConnectionSecurity.StartTls)]
    public async Task Required_encryption_never_falls_back_to_plain_text(ConnectionSecurity security)
    {
        using var server = new FakePop3Server();
        await using var fixture = await CoreFixture.CreateAsync();
        var input = CoreFixture.Input(server.Port, IncomingProtocol.Pop3);
        input.IncomingSecurity = security;

        Assert.Single(await fixture.Get<MailAccountService>().TestAsync(fixture.UserId, null, input, fixture.Ct));
        Assert.DoesNotContain(server.Commands, c => c.Contains("PASS", StringComparison.Ordinal) || c.Contains("USER", StringComparison.Ordinal));
    }
}

public sealed class MailQueryServiceTests
{
    [Fact]
    public async Task Filters_combine_and_respect_owner_and_pause()
    {
        await using var fixture = await CoreFixture.CreateAsync();
        var query = fixture.Get<MailQueryService>();
        var work = await fixture.AddAccountAsync(CoreFixture.Input());
        var otherInput = CoreFixture.Input();
        otherInput.DisplayName = "Home";
        var home = await fixture.AddAccountAsync(otherInput);
        var eve = await fixture.AddUserAsync("eve");
        var foreign = await fixture.AddAccountAsync(CoreFixture.Input(), eve);
        var now = fixture.Clock.Now.UtcDateTime;
        await fixture.AddMessageAsync(work, "Invoice 100%", m => m.IsRead = true);
        var newest = await fixture.AddMessageAsync(work, "Lunch", m => (m.ReceivedUtc, m.Folder, m.From) = (now, "Archive", "bob@example.org"));
        await fixture.AddMessageAsync(home, "Holiday invoice", m => m.ReceivedUtc = now.AddDays(-1));
        var secret = await fixture.AddMessageAsync(foreign, "Secret invoice");

        async Task<string> Find(MailQuery q) => string.Join(",",
            (await query.SearchAsync(fixture.UserId, q, fixture.Ct)).Items.Select(m => m.Subject));

        Assert.Equal("Lunch,Invoice 100%,Holiday invoice", await Find(new()));
        Assert.Equal("Invoice 100%,Holiday invoice", await Find(new() { Text = "INVOICE" }));
        Assert.Equal("Holiday invoice", await Find(new() { Text = "invoice holiday" }));
        Assert.Equal("Invoice 100%", await Find(new() { Text = "0%" }));
        Assert.Equal("", await Find(new() { Text = "_nvoice" }));
        Assert.Equal("Lunch", await Find(new() { From = "bob" }));
        Assert.Equal("Lunch", await Find(new() { Folder = "archive" }));
        Assert.Equal("Holiday invoice", await Find(new() { AccountId = home }));
        Assert.Equal("", await Find(new() { AccountId = foreign }));
        Assert.Equal("Lunch,Holiday invoice", await Find(new() { UnreadOnly = true }));
        Assert.Equal("Lunch", await Find(new() { SinceUtc = now.AddMinutes(-1) }));
        Assert.Equal("Holiday invoice", await Find(new() { BeforeUtc = now.AddHours(-2) }));
        Assert.Equal("Invoice 100%", await Find(new() { Offset = 1, Limit = 1 }));
        Assert.Equal("Lunch", await Find(new() { Offset = -5, Limit = 0 }));

        Assert.NotNull(await query.FindAsync(fixture.UserId, newest, fixture.Ct));
        Assert.Null(await query.FindAsync(fixture.UserId, secret, fixture.Ct));

        await fixture.Db.MailAccounts.Where(a => a.Id == work).ExecuteUpdateAsync(s => s.SetProperty(a => a.IsEnabled, false));
        Assert.Equal("Holiday invoice", await Find(new()));
        Assert.Equal("Home", Assert.Single(await query.AccountsAsync(fixture.UserId, fixture.Ct)).DisplayName);
    }
}

public sealed class MailSenderTests
{
    private static SendRequest Request(Guid account, params string[] to) =>
        new() { AccountId = account, To = to, Subject = "Hello", Body = "Text", ClientName = "Test client" };

    [Fact]
    public async Task Sends_and_records()
    {
        using var smtp = new FakeSmtpServer();
        await using var fixture = await CoreFixture.CreateAsync();
        var id = await fixture.AddAccountAsync(CoreFixture.Input(smtpPort: smtp.Port));
        var sender = fixture.Get<MailSender>();
        Assert.True(await sender.AnySendableAsync(fixture.UserId, fixture.Ct));

        var sent = await sender.SendAsync(fixture.UserId, Request(id, "Ann <ann@example.org>") with
        {
            Cc = ["carl@example.org"], Bcc = ["hidden@example.org"], Subject = "Hi\r\nBcc: injected@example.org",
        }, fixture.Ct);

        Assert.Equal(["ann@example.org", "carl@example.org", "hidden@example.org"], sent.Recipients);
        var raw = Assert.Single(smtp.Messages);
        Assert.Contains("Subject: Hi Bcc: injected@example.org", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("hidden@example.org", raw, StringComparison.Ordinal);
        Assert.DoesNotContain(smtp.Commands, c => c.StartsWith("RCPT", StringComparison.Ordinal) && c.Contains("injected", StringComparison.Ordinal));
        var log = await fixture.Db.SentMail.AsNoTracking().SingleAsync();
        Assert.True(log.Succeeded);
        Assert.Null(log.Error);
        Assert.Equal("Test client", log.ClientName);
        Assert.Contains("hidden@example.org", log.Recipients, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reply_links_to_the_original()
    {
        using var smtp = new FakeSmtpServer();
        await using var fixture = await CoreFixture.CreateAsync();
        var id = await fixture.AddAccountAsync(CoreFixture.Input(smtpPort: smtp.Port));
        var original = await fixture.AddMessageAsync(id, "Question", m => (m.InternetMessageId, m.References) = ("q@example.org", "root@example.org"));
        var second = await fixture.AddMessageAsync(id, "Re: Earlier", m => m.InternetMessageId = null);
        var sender = fixture.Get<MailSender>();

        var sent = await sender.SendAsync(fixture.UserId, Request(id, "ann@example.org") with { Subject = null, ReplyToMessageId = original }, fixture.Ct);
        Assert.Equal("Re: Question", sent.Subject);
        Assert.True(smtp.Messages.TryDequeue(out var raw));
        Assert.Contains("In-Reply-To: <q@example.org>", raw, StringComparison.Ordinal);
        Assert.Contains("<root@example.org>", raw, StringComparison.Ordinal);

        sent = await sender.SendAsync(fixture.UserId, Request(id, "ann@example.org") with { Subject = "", ReplyToMessageId = second }, fixture.Ct);
        Assert.Equal("Re: Earlier", sent.Subject);
    }

    [Theory]
    [InlineData("x@example.org>\r\nBcc: evil@example.org\r\nX: <y", false)]
    [InlineData("not an id", false)]
    [InlineData("good@example.org", true)]
    public async Task Reply_ignores_ids_that_could_change_the_headers(string id, bool expected)
    {
        using var smtp = new FakeSmtpServer();
        await using var fixture = await CoreFixture.CreateAsync();
        var account = await fixture.AddAccountAsync(CoreFixture.Input(smtpPort: smtp.Port));
        var original = await fixture.AddMessageAsync(account, "Question", m => (m.InternetMessageId, m.References) = (id, "ok@example.org a>\r\nBcc:b"));

        await fixture.Get<MailSender>().SendAsync(fixture.UserId, Request(account, "ann@example.org") with { ReplyToMessageId = original }, fixture.Ct);

        var raw = Assert.Single(smtp.Messages);
        Assert.DoesNotContain("Bcc", raw, StringComparison.Ordinal);
        Assert.Equal(expected, raw.Contains("In-Reply-To: <good@example.org>", StringComparison.Ordinal));
        Assert.Equal(expected, raw.Contains("<ok@example.org>", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Account_without_outgoing_server_cannot_send()
    {
        await using var fixture = await CoreFixture.CreateAsync();
        var id = await fixture.AddAccountAsync(CoreFixture.Input(smtpPort: 25));
        await fixture.Db.MailAccounts.ExecuteUpdateAsync(s => s.SetProperty(a => a.SmtpHost, (string?)null));

        var error = await Assert.ThrowsAsync<MailRuleException>(
            () => fixture.Get<MailSender>().SendAsync(fixture.UserId, Request(id, "ann@example.org"), fixture.Ct));
        Assert.Contains("No outgoing", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Refuses_everything_the_user_did_not_allow()
    {
        await using var fixture = await CoreFixture.CreateAsync(new() { ["Mail:MaxRecipients"] = "2" });
        var sender = fixture.Get<MailSender>();
        var allowed = await fixture.AddAccountAsync(CoreFixture.Input(smtpPort: 25));
        var readOnlyInput = CoreFixture.Input();
        readOnlyInput.DisplayName = "Read only";
        var readOnly = await fixture.AddAccountAsync(readOnlyInput);
        var eve = await fixture.AddUserAsync("eve");
        Assert.False(await sender.AnySendableAsync(eve, fixture.Ct));

        async Task Refused(SendRequest request, string part, Guid? user = null)
        {
            var error = await Assert.ThrowsAsync<MailRuleException>(() => sender.SendAsync(user ?? fixture.UserId, request, fixture.Ct));
            Assert.Contains(part, error.Message, StringComparison.Ordinal);
        }

        var good = Request(allowed, "ann@example.org");
        await Refused(Request(readOnly, "ann@example.org"), "turned off");
        await Refused(good, "Unknown mail account", eve);
        await Refused(good with { AccountId = Guid.NewGuid() }, "Unknown mail account");
        await Refused(good with { Body = " " }, "body");
        await Refused(good with { Subject = null }, "subject");
        await Refused(good with { Subject = new string('x', 501) }, "subject");
        await Refused(good with { To = [] }, "recipients");
        await Refused(good with { To = null! }, "recipients");
        await Refused(good with { To = ["a@x.org", "b@x.org", "c@x.org"] }, "recipients");
        await Refused(good with { ReplyToMessageId = Guid.NewGuid() }, "reply");
        foreach (var bad in new[] { "", "nobody", "a@x.org\r\nBcc: b@x.org", "@x.org" })
        {
            await Refused(good with { To = [bad] }, "not a valid");
        }

        Assert.Empty(await fixture.Db.SentMail.ToListAsync());
    }

    [Fact]
    public async Task Hourly_limit_applies_per_account()
    {
        using var smtp = new FakeSmtpServer();
        await using var fixture = await CoreFixture.CreateAsync(new() { ["Mail:MaxSendsPerHour"] = "1" });
        var id = await fixture.AddAccountAsync(CoreFixture.Input(smtpPort: smtp.Port));
        var sender = fixture.Get<MailSender>();

        await sender.SendAsync(fixture.UserId, Request(id, "ann@example.org"), fixture.Ct);
        var error = await Assert.ThrowsAsync<MailRuleException>(() => sender.SendAsync(fixture.UserId, Request(id, "ann@example.org"), fixture.Ct));
        Assert.Contains("per hour", error.Message, StringComparison.Ordinal);
        fixture.Clock.Now = fixture.Clock.Now.AddMinutes(61);
        await sender.SendAsync(fixture.UserId, Request(id, "ann@example.org"), fixture.Ct);
        Assert.Equal(2, smtp.Messages.Count);
    }

    [Fact]
    public async Task Failure_is_reported_and_recorded()
    {
        using var smtp = new FakeSmtpServer { RejectRecipient = "unknown@example.org" };
        await using var fixture = await CoreFixture.CreateAsync();
        var id = await fixture.AddAccountAsync(CoreFixture.Input(smtpPort: smtp.Port));

        await Assert.ThrowsAsync<MailRuleException>(
            () => fixture.Get<MailSender>().SendAsync(fixture.UserId, Request(id, "unknown@example.org"), fixture.Ct));

        Assert.Empty(smtp.Messages);
        var log = await fixture.Db.SentMail.AsNoTracking().SingleAsync();
        Assert.False(log.Succeeded);
        Assert.NotNull(log.Error);
    }

    [Fact]
    public async Task One_refused_recipient_stops_the_whole_message()
    {
        using var smtp = new FakeSmtpServer { RejectRecipient = "unknown@example.org" };
        await using var fixture = await CoreFixture.CreateAsync();
        var id = await fixture.AddAccountAsync(CoreFixture.Input(smtpPort: smtp.Port));

        var error = await Assert.ThrowsAsync<MailRuleException>(() => fixture.Get<MailSender>().SendAsync(
            fixture.UserId, Request(id, "ann@example.org", "unknown@example.org"), fixture.Ct));

        Assert.Contains("refused the recipient unknown@example.org", error.Message, StringComparison.Ordinal);
        Assert.Empty(smtp.Messages);
        Assert.False((await fixture.Db.SentMail.AsNoTracking().SingleAsync()).Succeeded);
    }

    [Fact]
    public async Task Lost_connection_after_acceptance_still_counts_as_sent()
    {
        using var smtp = new FakeSmtpServer { DropAfterData = true };
        await using var fixture = await CoreFixture.CreateAsync();
        var id = await fixture.AddAccountAsync(CoreFixture.Input(smtpPort: smtp.Port));

        await fixture.Get<MailSender>().SendAsync(fixture.UserId, Request(id, "ann@example.org"), fixture.Ct);
        Assert.True((await fixture.Db.SentMail.AsNoTracking().SingleAsync()).Succeeded);
    }
}

public sealed class SmallMailTests
{
    [Theory]
    [InlineData(null, "")]
    [InlineData("  ", "")]
    [InlineData("<html><head><title>T</title><style>p{}</style><script>x()</script></head><body><p>One &amp; two</p><p>Three</p></body></html>", "One & two\n\nThree")]
    [InlineData("<a href=\"https://x.org/a\">link</a> and <a href=\"mailto:x\">mail</a>", "link (https://x.org/a) and mail")]
    [InlineData("<table><tr><td>a</td><td>b</td></tr></table>", "a b")]
    [InlineData("a<br>b", "a\nb")]
    [InlineData("<script><b></b></style>hidden</script>seen", "seen")]
    [InlineData("<a name=\"top\">anchor</a>", "anchor")]
    public void Html_becomes_readable_text(string? html, string expected) =>
        Assert.Equal(expected, HtmlToText.Convert(html));

    [Fact]
    public void Errors_are_explained_without_internals()
    {
        Assert.Contains("refused", MailErrors.Describe(new AuthenticationException("secret detail")), StringComparison.Ordinal);
        Assert.Contains("certificate", MailErrors.Describe(new SslHandshakeException("x")), StringComparison.Ordinal);
        Assert.Contains("reached", MailErrors.Describe(new SocketException(1)), StringComparison.Ordinal);
        Assert.Contains("in time", MailErrors.Describe(new TimeoutException()), StringComparison.Ordinal);
        Assert.Contains("log", MailErrors.Describe(new InvalidOperationException("secret detail")), StringComparison.Ordinal);
        Assert.Contains("decrypted", MailErrors.Describe(new SecretUnreadableException()), StringComparison.Ordinal);
        Assert.Contains("rejected", MailErrors.Describe(new MailKit.Net.Pop3.Pop3ProtocolException("x")), StringComparison.Ordinal);
    }

    [Fact]
    public void Folder_list_is_cleaned()
    {
        Assert.Equal(["A", "b"], new MailAccount { Folders = " A, b,,a " }.FolderList());
        Assert.Equal(["INBOX"], new MailAccount { Folders = "" }.FolderList());
        Assert.Equal(["INBOX"], new MailAccount { Folders = "X", Protocol = IncomingProtocol.Pop3 }.FolderList());
    }
}
