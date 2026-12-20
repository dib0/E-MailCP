using EMailCP.Core.Data;
using EMailCP.Core.Dav;
using EMailCP.Core.Mail;
using EMailCP.Tests.Fakes;
using Microsoft.EntityFrameworkCore;
using static EMailCP.Tests.CalendarReadTests;

namespace EMailCP.Tests;

public sealed class InvitationTests : IAsyncLifetime
{
    private const string Me = "bas@example.org";

    private const string Invited =
        """
        DTSTART:20260504T090000Z
        DTEND:20260504T100000Z
        RRULE:FREQ=WEEKLY
        SUMMARY:Review
        SEQUENCE:3
        ORGANIZER;CN=Ann:mailto:ann@example.org
        ATTENDEE;PARTSTAT=ACCEPTED:mailto:ann@example.org
        ATTENDEE;PARTSTAT=NEEDS-ACTION;X-KEEP=1:mailto:Bas@example.org
        """;

    private static readonly ChangeCaller Trusted = new("Claude", MayInvite: true);

    private FakeDavServer _server = null!;
    private CoreFixture _fixture = null!;
    private Guid _work;

    public async Task InitializeAsync()
    {
        _server = await FakeDavServer.StartAsync();
        _fixture = await CoreFixture.CreateAsync();
        _work = (await Ics.AddCalendarsAsync(_fixture, _server))["Work"];
        await _fixture.Db.DavCollections.Where(c => c.Id == _work).ExecuteUpdateAsync(s => s.SetProperty(c => c.WriteEnabled, true));
        await AllowAsync(true);
    }

    public async Task DisposeAsync()
    {
        await _fixture.DisposeAsync();
        await _server.DisposeAsync();
    }

    private Task AllowAsync(bool invitations) => _fixture.Db.DavAccounts.ExecuteUpdateAsync(s => s
        .SetProperty(a => a.InvitationsEnabled, invitations).SetProperty(a => a.EmailAddress, Me));

    private CalendarWriter Writer => _fixture.Get<CalendarWriter>();

    private ItemId Id(string name) => new(_work, name);

    private string Stored(string name) => _server.Folders["work"].Items[name].Content.Replace("\r\n ", "", StringComparison.Ordinal);

    private Task<CalendarEntry> CreateAsync(string[] people, ChangeCaller? caller = null) => Writer.CreateAsync(_fixture.UserId, _work,
        new() { Title = "Lunch", Start = "2026-05-06T12:00", Participants = people }, caller ?? Trusted, _fixture.Ct);

    private Task<CalendarEntry> UpdateAsync(string name, EventInput input, string? occurrence = null) =>
        Writer.UpdateAsync(_fixture.UserId, Id(name), occurrence, input, Trusted, _fixture.Ct);

    private Task<CalendarEntry> RespondAsync(string name, string answer, string? occurrence = null, ChangeCaller? caller = null) =>
        Writer.RespondAsync(_fixture.UserId, Id(name), occurrence, answer, caller ?? Trusted, _fixture.Ct);

    private static async Task RefusedAsync(string expected, Func<Task> action) =>
        Assert.Contains(expected, (await Assert.ThrowsAsync<RuleException>(action)).Message, StringComparison.Ordinal);

    [Fact]
    public async Task Organizer_manages_the_list()
    {
        var entry = await CreateAsync(["ann@example.org", " ANN@example.org", Me, "ben@example.org"]);
        Assert.Equal(Me, entry.Organizer!.Address);
        Assert.Equal(["ann@example.org", "ben@example.org"], entry.Attendees.Select(a => a.Address));
        Assert.All(entry.Attendees, a => Assert.Equal("needs-action", a.Status));
        Assert.Equal("Event created, 2 participant(s)", (await _fixture.Db.Changes.AsNoTracking().SingleAsync()).Action);

        // Ann accepts. That stays when Cas joins, but not when the time changes.
        var name = entry.ResourceName;
        _server.Put("work", name, Stored(name).Replace("NEEDS-ACTION", "ACCEPTED", StringComparison.Ordinal));
        entry = await UpdateAsync(name, new() { Participants = ["ann@example.org", "cas@example.org"] });
        Assert.Equal(["accepted", "needs-action"], entry.Attendees.Select(a => a.Status));
        entry = await UpdateAsync(name, new() { Title = "Dinner" });
        Assert.Equal("accepted", entry.Attendees[0].Status);
        entry = await UpdateAsync(name, new() { Start = "2026-05-06T18:00" });
        Assert.Equal("needs-action", entry.Attendees[0].Status);

        entry = await UpdateAsync(name, new() { Participants = [] });
        Assert.Empty(entry.Attendees);
        Assert.Null(entry.Organizer);
        Assert.EndsWith("2 participant(s)", (await _fixture.Db.Changes.AsNoTracking().OrderBy(c => c.Id).LastAsync()).Action, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Inviting_needs_both_permissions()
    {
        await RefusedAsync("permission to send mail", () => CreateAsync(["ann@example.org"], new("Claude")));
        var name = (await CreateAsync(["ann@example.org"])).ResourceName;
        await RefusedAsync("permission to send mail", () => Writer.DeleteAsync(_fixture.UserId, Id(name), null, new("Claude"), _fixture.Ct));
        await AllowAsync(false);
        await RefusedAsync("turned on invitations", () => CreateAsync(["ann@example.org"]));
        await RefusedAsync("turned on invitations", () => UpdateAsync(name, new() { Participants = [] }));
        Assert.False(await Writer.AnyInvitableAsync(_fixture.UserId, _fixture.Ct));
        Assert.Empty((await CreateAsync([Me])).Attendees);
        await AllowAsync(true);
        Assert.True(await Writer.AnyInvitableAsync(_fixture.UserId, _fixture.Ct));
        Assert.Equal("Lunch", await Writer.DeleteAsync(_fixture.UserId, Id(name), null, Trusted, _fixture.Ct));
    }

    [Theory]
    [InlineData("ann")]
    [InlineData("Ann <ann@example.org>")]
    [InlineData("ann@example.org\r\nX:1")]
    [InlineData("a;b@example.org")]
    [InlineData("\"a b\"@example.org")]
    [InlineData("")]
    public async Task Only_plain_addresses_are_accepted(string address) =>
        await RefusedAsync("not a valid", () => CreateAsync([address]));

    [Fact]
    public async Task Number_and_choice_of_people_are_limited()
    {
        await RefusedAsync("more than 20", () => CreateAsync(Enumerable.Range(0, 21).Select(i => $"p{i}@example.org").ToArray()));

        // The list of the mail account with the same address also counts here.
        var mail = CoreFixture.Input();
        (mail.EmailAddress, mail.AllowedRecipients) = (Me, "example.org");
        await _fixture.AddAccountAsync(mail);
        await RefusedAsync("does not allow sending to x@example.com", () => CreateAsync(["ann@example.org", "x@example.com"]));
        await CreateAsync(["ann@example.org"]);

        _fixture.Db.Changes.AddRange(Enumerable.Range(0, 19).Select(_ => new ChangeLog
        {
            UserId = _fixture.UserId, AccountId = _fixture.Db.DavAccounts.Single().Id, CreatedUtc = _fixture.Clock.Now.UtcDateTime,
        }).ToList());
        await _fixture.Db.SaveChangesAsync();
        await RefusedAsync("20 changes per hour", () => CreateAsync(["ann@example.org"]));
        await CreateAsync([]);
    }

    [Fact]
    public async Task Invitation_is_answered_for_the_user_only()
    {
        _server.Put("work", "i.ics", Ics.Event("i", Invited));
        var entry = await RespondAsync("i.ics", "Accepted");
        Assert.Equal(["accepted", "accepted"], entry.Attendees.Select(a => a.Status));
        Assert.Contains("SEQUENCE:3", Stored("i.ics"), StringComparison.Ordinal);
        Assert.Contains("X-KEEP=1", Stored("i.ics"), StringComparison.Ordinal);

        entry = await RespondAsync("i.ics", "declined", "20260511T090000Z");
        Assert.Equal(["accepted", "declined"], entry.Attendees.Select(a => a.Status));
        var first = await _fixture.Get<CalendarReader>().FindAsync(_fixture.UserId, Id("i.ics"), "20260504T090000Z", _fixture.Ct);
        Assert.Equal("accepted", first.Attendees[1].Status);

        // The answer for the whole series also replaces the answer for one time.
        await RespondAsync("i.ics", "tentative");
        Assert.DoesNotContain("DECLINED", Stored("i.ics"), StringComparison.Ordinal);
        Assert.Equal("Invitation answered: tentative", (await _fixture.Db.Changes.AsNoTracking().OrderBy(c => c.Id).LastAsync()).Action);

        await RefusedAsync("belongs to someone else", () => UpdateAsync("i.ics", new() { Title = "Mine" }));
        await RefusedAsync("belongs to someone else", () => Writer.DeleteAsync(_fixture.UserId, Id("i.ics"), null, Trusted, _fixture.Ct));
    }

    [Fact]
    public async Task Answers_that_make_no_sense_are_refused()
    {
        _server.Put("work", "i.ics", Ics.Event("i", Invited));
        _server.Put("work", "other.ics", Ics.Event("o", Invited.Replace("Bas@", "cas@", StringComparison.Ordinal)));
        _server.Put("work", "plain.ics", Ics.Event("p", "DTSTART:20260504T090000Z\nSUMMARY:x"));
        await RefusedAsync("accepted, declined", () => RespondAsync("i.ics", "maybe"));
        await RefusedAsync("not in the list", () => RespondAsync("other.ics", "accepted"));
        await RefusedAsync("not an invitation", () => RespondAsync("plain.ics", "accepted"));
        var own = (await CreateAsync(["ann@example.org"])).ResourceName;
        await RefusedAsync("not an invitation", () => RespondAsync(own, "accepted"));
        await RefusedAsync("permission to send mail", () => RespondAsync("i.ics", "accepted", caller: new("Claude")));
    }

    [Fact]
    public async Task Changed_series_keeps_its_participants()
    {
        _server.Put("work", "s.ics", Ics.Event("s", "DTSTART:20260504T090000Z\nRRULE:FREQ=WEEKLY\nSUMMARY:x"));
        var entry = await UpdateAsync("s.ics", new() { Participants = ["ann@example.org"] }, "20260511T090000Z");
        Assert.Single(entry.Attendees);
        await RefusedAsync("participants cannot be changed at once", () => UpdateAsync("s.ics", new() { Participants = ["ann@example.org"] }));
    }

    [Fact]
    public async Task Account_needs_an_address()
    {
        async Task<string> Field(Action<DavAccountInput> change)
        {
            var input = DavAccountTests.Input(_server.Url);
            change(input);
            return Assert.Single((await _fixture.Get<DavAccountService>().SaveAsync(_fixture.UserId, null, input, _fixture.Ct)).Errors).Field;
        }

        Assert.Equal("EmailAddress", await Field(i => i.InvitationsEnabled = true));
        Assert.Equal("EmailAddress", await Field(i => i.EmailAddress = "bas"));
    }

    [Fact]
    public async Task Client_invites_and_answers_with_permission()
    {
        using var portal = new PortalFixture();
        var browser = await portal.SignedInAsync();
        var userId = await portal.UserIdAsync("bas");
        var input = DavAccountTests.Input(_server.Url);
        (input.InvitationsEnabled, input.EmailAddress) = (true, Me);
        await portal.InScopeAsync<DavAccountService, object>(async s => await s.SaveAsync(userId, null, input, default));
        var work = await portal.InScopeAsync<AppDbContext, Guid>(async db =>
        {
            await db.DavCollections.ExecuteUpdateAsync(s => s.SetProperty(c => c.WriteEnabled, true));
            return await db.DavCollections.Where(c => c.Name == "Work").Select(c => c.Id).SingleAsync();
        });
        _server.Put("work", "i.ics", Ics.Event("i", Invited));
        var id = new ItemId(work, "i.ics").ToString();

        await using var writer = await portal.ConnectAsync(browser, name: "Writer", allow: "allow_calendar_write");
        Assert.DoesNotContain(await writer.ListToolsAsync(), t => t.Name == "respond_to_invitation");
        Assert.Contains("permission", await ErrorAsync(writer, "respond_to_invitation",
            new() { ["eventId"] = id, ["answer"] = "accepted" }), StringComparison.Ordinal);

        await using var client = await portal.ConnectAsync(browser, allowSend: true, name: "Sender", allow: "allow_calendar_write");
        Assert.Contains(await client.ListToolsAsync(), t => t.Name == "respond_to_invitation");
        await CallAsync(client, "respond_to_invitation", new() { ["eventId"] = id, ["answer"] = "accepted" });
        var created = await CallAsync(client, "create_event", new()
        {
            ["calendarId"] = work.ToString(), ["title"] = "Lunch", ["start"] = "2026-05-06T12:00", ["participants"] = new[] { "ann@example.org" },
        });
        var detail = await CallAsync(client, "get_event", new() { ["eventId"] = created.GetProperty("eventId").GetString() });
        Assert.Equal("ann@example.org", detail.GetProperty("attendees")[0].GetProperty("address").GetString());
    }
}
