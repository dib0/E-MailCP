using EMailCP.Core.Data;
using EMailCP.Core.Mail;
using EMailCP.Tests.Fakes;
using Microsoft.EntityFrameworkCore;
using static EMailCP.Tests.CalendarReadTests;

namespace EMailCP.Tests;

public sealed class DraftAndSentTests
{
    private static SendRequest Request(Guid account, params string[] to) => new()
    {
        AccountId = account, To = to, Subject = "Plan", Body = "Hello", Bcc = to.Length > 0 ? ["hidden@example.org"] : [], ClientName = "Claude",
    };

    private static MailAccountInput Input(FakeImapServer imap, int? smtpPort = null)
    {
        var input = CoreFixture.Input(imap.Port, smtpPort: smtpPort);
        input.DraftsEnabled = true;
        input.SaveSentCopy = smtpPort is not null;
        return input;
    }

    [Theory]
    [InlineData("Concepten", true, null)]
    [InlineData("INBOX.Drafts", false, null)]
    [InlineData("Werk/Later", false, "Werk/Later")]
    public async Task Draft_ends_up_in_the_right_folder(string folder, bool announced, string? configured)
    {
        using var imap = new FakeImapServer();
        imap.Folders[folder] = [];
        if (announced)
        {
            imap.SpecialUse[folder] = "\\Drafts";
        }

        await using var fixture = await CoreFixture.CreateAsync();
        var input = Input(imap);
        input.DraftsFolder = configured;
        var id = await fixture.AddAccountAsync(input);

        var draft = await fixture.Get<MailSender>().SaveDraftAsync(fixture.UserId, Request(id, "ann@example.org"), fixture.Ct);

        Assert.Equal(folder, draft.Folder);
        Assert.Equal(["ann@example.org", "hidden@example.org"], draft.Recipients);
        var (where, flags, text) = Assert.Single(imap.Appended);
        Assert.Equal(folder, where);
        Assert.Contains("\\Draft", flags, StringComparison.Ordinal);
        Assert.Contains("Subject: Plan", text, StringComparison.Ordinal);
        Assert.Contains("Bcc: hidden@example.org", text, StringComparison.Ordinal);
        var log = await fixture.Db.Changes.AsNoTracking().SingleAsync();
        Assert.Equal(("Draft saved", "Plan", true), (log.Action, log.Title, log.Succeeded));
        Assert.Empty(await fixture.Db.SentMail.ToListAsync());
    }

    [Fact]
    public async Task Draft_problems_are_explained()
    {
        using var imap = new FakeImapServer();
        await using var fixture = await CoreFixture.CreateAsync();
        var id = await fixture.AddAccountAsync(Input(imap));
        async Task<string> Error(Guid user, SendRequest request) =>
            (await Assert.ThrowsAsync<MailRuleException>(() => fixture.Get<MailSender>().SaveDraftAsync(user, request, fixture.Ct))).Message;

        Assert.Contains("enter its name", await Error(fixture.UserId, Request(id)), StringComparison.Ordinal);
        Assert.Contains("folder for drafts", (await fixture.Db.Changes.AsNoTracking().SingleAsync()).Error, StringComparison.Ordinal);
        Assert.Contains("body", await Error(fixture.UserId, Request(id) with { Body = " " }), StringComparison.Ordinal);
        Assert.Contains("Unknown", await Error(await fixture.AddUserAsync("eve"), Request(id)), StringComparison.Ordinal);
        Assert.True(await fixture.Get<MailSender>().AnyDraftableAsync(fixture.UserId, fixture.Ct));
        await fixture.Db.MailAccounts.ExecuteUpdateAsync(s => s.SetProperty(a => a.DraftsEnabled, false));
        Assert.Contains("turned off", await Error(fixture.UserId, Request(id)), StringComparison.Ordinal);
        Assert.Empty(imap.Appended);
    }

    [Fact]
    public async Task Sent_copy_is_saved_and_never_makes_a_sent_message_fail()
    {
        using var imap = new FakeImapServer();
        using var smtp = new FakeSmtpServer();
        imap.Folders["Sent"] = [];
        await using var fixture = await CoreFixture.CreateAsync();
        var id = await fixture.AddAccountAsync(Input(imap, smtp.Port));
        var sender = fixture.Get<MailSender>();

        Assert.Null((await sender.SendAsync(fixture.UserId, Request(id, "ann@example.org"), fixture.Ct)).Warning);
        Assert.Equal(("Sent", "\\Seen"), (imap.Appended.Single().Folder, imap.Appended.Single().Flags));
        Assert.Contains("Bcc:", imap.Appended.Single().Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Bcc:", smtp.Messages.Single(), StringComparison.Ordinal);

        imap.Folders.Remove("Sent");
        var sent = await sender.SendAsync(fixture.UserId, Request(id, "ann@example.org"), fixture.Ct);
        Assert.Contains("was sent, but", sent.Warning, StringComparison.Ordinal);
        Assert.Equal(2, smtp.Messages.Count);
        Assert.True(await fixture.Db.SentMail.AllAsync(s => s.Succeeded));
    }

    [Theory]
    [InlineData("", "anyone@example.net", true)]
    [InlineData("ann@example.org", "ANN@example.org", true)]
    [InlineData("ann@example.org", "ben@example.org", false)]
    [InlineData("ann@example.org, example.com", "ben@example.com", true)]
    [InlineData("@example.com", "ben@EXAMPLE.com", true)]
    [InlineData("example.com", "ben@sub.example.com", false)]
    [InlineData("example.com", "ben@notexample.com", false)]
    [InlineData("example.com", "\"ben@example.com\"@evil.org", false)]
    public void Recipient_list_is_exact(string list, string address, bool expected) =>
        Assert.Equal(expected, new MailAccount { AllowedRecipients = list }.MaySendTo(address));

    [Fact]
    public async Task Nobody_gets_a_message_when_one_recipient_is_not_allowed()
    {
        using var smtp = new FakeSmtpServer();
        await using var fixture = await CoreFixture.CreateAsync();
        var input = CoreFixture.Input(smtpPort: smtp.Port);
        input.AllowedRecipients = "ann@example.org;\r\nexample.com";
        var id = await fixture.AddAccountAsync(input);
        Assert.Equal("ann@example.org, example.com", (await fixture.AccountAsync(id)).AllowedRecipients);
        var sender = fixture.Get<MailSender>();

        var error = await Assert.ThrowsAsync<MailRuleException>(() => sender.SendAsync(fixture.UserId, Request(id, "ann@example.org"), fixture.Ct));
        Assert.Contains("hidden@example.org", error.Message, StringComparison.Ordinal);
        Assert.Empty(smtp.Messages);
        await sender.SendAsync(fixture.UserId, Request(id, "ann@example.org") with { Bcc = ["x@example.com"] }, fixture.Ct);
        Assert.Single(smtp.Messages);
    }

    [Fact]
    public async Task Account_settings_are_checked()
    {
        await using var fixture = await CoreFixture.CreateAsync();
        async Task<IEnumerable<string>> Errors(Action<MailAccountInput> change)
        {
            var input = CoreFixture.Input();
            change(input);
            return (await fixture.Get<MailAccountService>().SaveAsync(fixture.UserId, null, input, fixture.Ct)).Select(e => e.Field);
        }

        Assert.Equal(["Protocol"], await Errors(i => (i.Protocol, i.DraftsEnabled) = (IncomingProtocol.Pop3, true)));
        Assert.Equal(["Protocol"], await Errors(i => (i.Protocol, i.SaveSentCopy) = (IncomingProtocol.Pop3, true)));
        Assert.Equal(["AllowedRecipients"], await Errors(i => i.AllowedRecipients = "ann"));
        Assert.Equal(["AllowedRecipients"], await Errors(i => i.AllowedRecipients = "a@b@example.org"));
        Assert.Equal(["AllowedRecipients"], await Errors(i => i.AllowedRecipients = "*.example.org"));
    }

    [Fact]
    public async Task Client_saves_drafts_only_with_permission()
    {
        using var imap = new FakeImapServer();
        imap.Folders["Drafts"] = [];
        using var portal = new PortalFixture();
        var browser = await portal.SignedInAsync();
        var id = await portal.AddAccountAsync("bas", Input(imap));
        var draft = new Dictionary<string, object?> { ["accountId"] = id.ToString(), ["body"] = "Hello", ["subject"] = "Plan" };

        await using var reader = await portal.ConnectAsync(browser);
        Assert.DoesNotContain(await reader.ListToolsAsync(), t => t.Name == "save_draft");
        Assert.Contains("permission", await ErrorAsync(reader, "save_draft", draft), StringComparison.Ordinal);

        await using var client = await portal.ConnectAsync(browser, allow: "allow_draft");
        Assert.Contains(await client.ListToolsAsync(), t => t.Name == "save_draft");
        Assert.True((await CallAsync(client, "list_accounts", []))[0].GetProperty("canSaveDrafts").GetBoolean());
        Assert.Equal("Drafts", (await CallAsync(client, "save_draft", draft)).GetProperty("folder").GetString());
        Assert.Single(imap.Appended);
        Assert.Contains("Draft saved", await browser.TextAsync("/Activity"), StringComparison.Ordinal);
        Assert.Contains("AI can save drafts", await browser.TextAsync("/"), StringComparison.Ordinal);
    }
}
