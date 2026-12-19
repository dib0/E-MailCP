using System.Text;
using EMailCP.Core.Data;
using EMailCP.Core.Mail;
using EMailCP.Tests.Fakes;
using Microsoft.EntityFrameworkCore;
using MimeKit;

namespace EMailCP.Tests;

public sealed class AttachmentTests
{
    private static async Task<(Guid Account, Guid Message)> SyncedAsync(CoreFixture fixture, MailAccountInput input)
    {
        var account = await fixture.AddAccountAsync(input);
        Assert.Equal(SyncOutcome.Success, await fixture.Get<MailSyncService>().SyncAsync(account, fixture.Ct));
        return (account, (await fixture.MessagesAsync()).Single().Id);
    }

    private static async Task RefusedAsync(CoreFixture fixture, Guid message, string reason, int number = 1, Guid? user = null)
    {
        var error = await Assert.ThrowsAsync<MailRuleException>(
            () => fixture.Get<AttachmentService>().GetAsync(user ?? fixture.UserId, message, number, fixture.Ct));
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Imap_downloads_only_the_requested_part_and_only_for_the_owner()
    {
        using var server = new FakeImapServer();
        await using var fixture = await CoreFixture.CreateAsync();
        server.Inbox.Add(new(5, fixture.Clock.Now, "a") { Attachment = true });
        var (account, message) = await SyncedAsync(fixture, CoreFixture.Input(server.Port));
        server.Commands.Clear();

        // Refused before any connection is made.
        await RefusedAsync(fixture, message, "does not exist", user: await fixture.AddUserAsync("eve"));
        await RefusedAsync(fixture, message, "from 1 to 1", number: 0);
        await RefusedAsync(fixture, message, "from 1 to 1", number: 2);
        await RefusedAsync(fixture, await fixture.AddMessageAsync(account, "none"), "no attachments");
        Assert.Empty(server.Commands);

        var file = await fixture.Get<AttachmentService>().GetAsync(fixture.UserId, message, 1, fixture.Ct);
        Assert.Equal(("invoice.pdf", "application/pdf", null), (file.Name, file.ContentType, file.Text));
        Assert.Equal("%PDF-fake", Encoding.UTF8.GetString(file.Content.Span));
        Assert.Contains(server.Commands, c => c.Contains("EXAMINE", StringComparison.Ordinal));
        Assert.DoesNotContain(server.Commands, c => c.Contains("BODY[", StringComparison.Ordinal));

        await fixture.Db.MailAccounts.ExecuteUpdateAsync(s => s.SetProperty(a => a.IsEnabled, false));
        await RefusedAsync(fixture, message, "does not exist");
    }

    [Fact]
    public async Task Imap_never_returns_another_message()
    {
        using var server = new FakeImapServer();
        await using var fixture = await CoreFixture.CreateAsync();
        server.Inbox.Add(new(5, fixture.Clock.Now, "a") { Attachment = true });
        var (_, message) = await SyncedAsync(fixture, CoreFixture.Input(server.Port));

        server.UidValidity++;
        await RefusedAsync(fixture, message, "no longer in the mailbox");
        server.UidValidity--;
        server.Inbox.Clear();
        await RefusedAsync(fixture, message, "no longer in the mailbox");
        server.Dispose();
        await RefusedAsync(fixture, message, "could not be reached");
    }

    [Theory]
    [InlineData(2000, "x")]
    [InlineData(10, null)]
    public async Task Size_limit_holds_even_when_the_server_lies(int claimed, string? content)
    {
        using var server = new FakeImapServer();
        await using var fixture = await CoreFixture.CreateAsync(new() { ["Mail:MaxAttachmentBytes"] = "1024" });
        server.Inbox.Add(new(5, fixture.Clock.Now, "a") { Attachment = true, FileOctets = claimed, FileContent = content ?? new string('x', 1025) });
        var (_, message) = await SyncedAsync(fixture, CoreFixture.Input(server.Port));

        await RefusedAsync(fixture, message, "limit of 1 KB");
        Assert.Equal(content is null, server.Commands.Any(c => c.Contains("BODY.PEEK[2]", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Pop3_finds_the_message_again()
    {
        using var server = new FakePop3Server();
        await using var fixture = await CoreFixture.CreateAsync();
        server.Add("u1", fixture.Clock.Now, "a",
            "--x\r\nContent-Type: text/plain; charset=windows-1252\r\nContent-Transfer-Encoding: quoted-printable\r\n\r\nOnly =80 5\r\n"
            + "--x\r\nContent-Type: text/plain; charset=windows-1252\r\nContent-Transfer-Encoding: base64\r\nContent-Disposition: attachment; filename=\"..\\\\price.txt\"\r\n\r\ngDU=\r\n"
            + "--x\r\nContent-Type: message/rfc822\r\nContent-Disposition: attachment\r\n\r\nSubject: Inner\r\n\r\nText\r\n--x--",
            "Content-Type: multipart/mixed; boundary=x\r\n");
        var (_, message) = await SyncedAsync(fixture, CoreFixture.Input(server.Port, IncomingProtocol.Pop3));
        var service = fixture.Get<AttachmentService>();
        Assert.Equal("Only \u20ac 5", (await fixture.MessagesAsync()).Single().Body.Trim());

        var price = await service.GetAsync(fixture.UserId, message, 1, fixture.Ct);
        Assert.Equal(("price.txt", "\u20ac5"), (price.Name, price.Text));
        var mail = await service.GetAsync(fixture.UserId, message, 2, fixture.Ct);
        Assert.Equal(("unnamed", "message/rfc822"), (mail.Name, mail.ContentType));
        Assert.Contains("Subject: Inner", mail.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(server.Commands, c => c.StartsWith("DELE", StringComparison.Ordinal));

        server.Mails[0] = ("other", server.Mails[0].Raw);
        await RefusedAsync(fixture, message, "no longer in the mailbox");
        server.Mails.Clear();
        await RefusedAsync(fixture, message, "no longer in the mailbox");
    }

    [Theory]
    [InlineData(null, "unnamed")]
    [InlineData("..", "unnamed")]
    [InlineData("C:\\temp\\a.txt", "a.txt")]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData("a\r\nb\u202efdp.exe", "abfdp.exe")]
    public void Names_are_harmless(string? name, string expected) => Assert.Equal(expected, AttachmentService.CleanName(name));

    [Fact]
    public void Long_names_keep_their_extension() =>
        Assert.EndsWith("x.pdf", AttachmentService.CleanName(new string('x', 500) + ".pdf"), StringComparison.Ordinal);

    [Fact]
    public async Task Sends_files_with_safe_names_and_types()
    {
        using var smtp = new FakeSmtpServer();
        await using var fixture = await CoreFixture.CreateAsync();
        var id = await fixture.AddAccountAsync(CoreFixture.Input(smtpPort: smtp.Port));
        static OutgoingAttachment File(string name, string? type = null) => new() { FileName = name, ContentType = type, Content = new byte[] { 0, 13, 10, 46, 13, 10 } };

        var sent = await fixture.Get<MailSender>().SendAsync(fixture.UserId, new SendRequest
        {
            AccountId = id, To = ["ann@example.org"], Subject = "Hi", Body = "Text",
            Attachments = [File("../a.pdf"), File("b.eml"), File("c.x", "nonsense"), File("d.x", "image/png; name=evil")],
        }, fixture.Ct);

        Assert.Equal(["a.pdf", "b.eml", "c.x", "d.x"], sent.Attachments);
        using var mail = await MimeMessage.LoadAsync(new MemoryStream(Encoding.UTF8.GetBytes(Assert.Single(smtp.Messages))));
        Assert.Equal("Text", mail.TextBody!.Trim());
        var parts = mail.Attachments.Cast<MimePart>().ToList();
        Assert.Equal(["application/pdf", "application/octet-stream", "application/octet-stream", "image/png"], parts.Select(p => p.ContentType.MimeType));
        Assert.Equal(sent.Attachments, parts.Select(p => p.FileName));
        using var content = new MemoryStream();
        await parts[0].Content!.DecodeToAsync(content);
        Assert.Equal(new byte[] { 0, 13, 10, 46, 13, 10 }, content.ToArray());
        Assert.Equal("a.pdf, b.eml, c.x, d.x", (await fixture.Db.SentMail.AsNoTracking().SingleAsync()).Attachments);
    }

    [Fact]
    public async Task Refuses_attachments_outside_the_rules()
    {
        await using var fixture = await CoreFixture.CreateAsync(new() { ["Mail:MaxAttachmentBytes"] = "1024", ["Mail:MaxAttachments"] = "2" });
        var id = await fixture.AddAccountAsync(CoreFixture.Input(smtpPort: 25));
        var eve = await fixture.AddUserAsync("eve");
        var evesAccount = await fixture.AddAccountAsync(CoreFixture.Input(), eve);
        var evesMail = await fixture.AddMessageAsync(evesAccount, "Secret", m => m.Attachments = "secret.pdf (application/pdf)");
        async Task Refused(string reason, params OutgoingAttachment[] files)
        {
            var error = await Assert.ThrowsAsync<MailRuleException>(() => fixture.Get<MailSender>().SendAsync(fixture.UserId,
                new SendRequest { AccountId = id, To = ["ann@example.org"], Subject = "Hi", Body = "Text", Attachments = files }, fixture.Ct));
            Assert.Contains(reason, error.Message, StringComparison.Ordinal);
        }

        var half = new OutgoingAttachment { FileName = "a.bin", Content = new byte[600] };
        await Refused("at most 2", half, half, half);
        await Refused("limit of 1 KB", half, half);
        await Refused("file name", half with { FileName = " " });
        await Refused("not both", half with { FromMessageId = evesMail });
        await Refused("not both", new OutgoingAttachment { FileName = "a" });
        await Refused("not both", [null!]);
        await Refused("does not exist", new OutgoingAttachment { FromMessageId = evesMail, Number = 1 });
        Assert.Empty(await fixture.Db.SentMail.ToListAsync());
    }
}
