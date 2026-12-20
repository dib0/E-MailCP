using EMailCP.Core.Data;
using EMailCP.Core.Dav;
using EMailCP.Core.Mail;
using EMailCP.Tests.Fakes;
using Microsoft.EntityFrameworkCore;
using static EMailCP.Tests.CalendarReadTests;

namespace EMailCP.Tests;

public sealed class CalendarWriteTests : IAsyncLifetime
{
    private const string Weekly =
        """
        DTSTART;TZID=Europe/Amsterdam:20260504T090000
        DTEND;TZID=Europe/Amsterdam:20260504T100000
        RRULE:FREQ=WEEKLY;BYDAY=MO
        SUMMARY:Weekly
        X-CUSTOM:keep me
        """;

    private FakeDavServer _server = null!;
    private CoreFixture _fixture = null!;
    private Guid _work;

    public async Task InitializeAsync()
    {
        _server = await FakeDavServer.StartAsync();
        _fixture = await CoreFixture.CreateAsync();
        _work = (await Ics.AddCalendarsAsync(_fixture, _server))["Work"];
        await _fixture.Db.DavCollections.Where(c => c.Id == _work).ExecuteUpdateAsync(s => s.SetProperty(c => c.WriteEnabled, true));
    }

    public async Task DisposeAsync()
    {
        await _fixture.DisposeAsync();
        await _server.DisposeAsync();
    }

    private CalendarWriter Writer => _fixture.Get<CalendarWriter>();

    private ItemId Id(string name) => new(_work, name);

    private string Stored(string name) => _server.Folders["work"].Items[name].Content;

    private Task<CalendarEntry> CreateAsync(EventInput input) => Writer.CreateAsync(_fixture.UserId, _work, input, new("Claude"), _fixture.Ct);

    private Task<CalendarEntry> UpdateAsync(string name, EventInput input, string? occurrence = null) =>
        Writer.UpdateAsync(_fixture.UserId, Id(name), occurrence, input, new("Claude"), _fixture.Ct);

    private static async Task RefusedAsync(string expected, Func<Task> action) =>
        Assert.Contains(expected, (await Assert.ThrowsAsync<RuleException>(action)).Message, StringComparison.Ordinal);

    private static DateTime Utc(int month, int day, int hour = 0) => new(2026, month, day, hour, 0, 0, DateTimeKind.Utc);

    private async Task<List<DateTime>> StartsAsync(DateTime from, DateTime to) =>
        (await _fixture.Get<CalendarReader>().SearchAsync(_fixture.UserId, new EventQuery { FromUtc = from, ToUtc = to }, _fixture.Ct))
            .Entries.Select(e => e.StartUtc).ToList();

    [Fact]
    public async Task Creates_events_in_the_zone_of_the_user()
    {
        var one = await CreateAsync(new() { Title = "Lunch\r\nwith; Ann, \u0007", Start = "2026-05-06T12:00", Location = "Caf\u00e9", Description = "a\nb" });
        Assert.Equal(("Lunch with; Ann,", Utc(5, 6, 10), Utc(5, 6, 11)), (one.Title, one.StartUtc, one.EndUtc));
        var text = Stored(one.ResourceName);
        Assert.Contains("DTSTART;TZID=Europe/Amsterdam:20260506T120000", text, StringComparison.Ordinal);
        Assert.Contains("BEGIN:VTIMEZONE", text, StringComparison.Ordinal);
        Assert.Contains("a\\nb", text, StringComparison.Ordinal);

        var days = await CreateAsync(new() { Title = "Away", Start = "2026-05-07", End = "2026-05-08" });
        Assert.Equal((new DateOnly(2026, 5, 7), new DateOnly(2026, 5, 8)), days.Days);
        Assert.Contains("DTEND;VALUE=DATE:20260509", Stored(days.ResourceName), StringComparison.Ordinal);

        var utc = await CreateAsync(new() { Title = "Call", Start = "2026-05-07T10:00", TimeZone = "UTC" });
        Assert.DoesNotContain("VTIMEZONE", Stored(utc.ResourceName), StringComparison.Ordinal);

        // Stays at nine o'clock when the clock changes in October.
        await CreateAsync(new() { Title = "Series", Start = "2026-10-19T09:00", Recurrence = "RRULE:FREQ=WEEKLY;COUNT=2" });
        Assert.Equal([Utc(10, 19, 7), Utc(10, 26, 8)], await StartsAsync(Utc(10, 18), Utc(11, 30)));

        var log = await _fixture.Db.Changes.AsNoTracking().OrderBy(c => c.Id).FirstAsync();
        Assert.Equal(("Claude", "Event created", "Work", "Lunch with; Ann,", true, null), (log.ClientName, log.Action, log.Target, log.Title, log.Succeeded, log.Error));
    }

    [Fact]
    public async Task Refuses_unclear_events()
    {
        var good = new EventInput { Title = "x", Start = "2026-05-06T12:00" };
        await RefusedAsync("title and a start", () => CreateAsync(good with { Title = " " }));
        await RefusedAsync("title and a start", () => CreateAsync(good with { Start = null }));
        await RefusedAsync("end after", () => CreateAsync(good with { End = "2026-05-06T12:00" }));
        await RefusedAsync("both", () => CreateAsync(good with { End = "2026-05-07" }));
        await RefusedAsync("end after", () => CreateAsync(good with { Start = "2026-05-06", End = "2026-05-05" }));
        await RefusedAsync("at most", () => CreateAsync(good with { Title = new string('x', 501) }));
        await RefusedAsync("time zone", () => CreateAsync(good with { TimeZone = "Mars" }));
        await RefusedAsync("not valid", () => CreateAsync(good with { Recurrence = "every monday" }));
        await RefusedAsync("too often", () => CreateAsync(good with { Recurrence = "FREQ=SECONDLY" }));
        Assert.Empty(_server.Folders["work"].Items);
        Assert.Empty(await _fixture.Db.Changes.ToListAsync());
    }

    [Fact]
    public async Task Changes_keep_what_was_not_mentioned()
    {
        _server.Put("work", "a.ics", Ics.Event("a", "DTSTART;TZID=America/New_York:20260504T090000\nDURATION:PT45M\nSUMMARY:Old\nLOCATION:Here\nX-CUSTOM:keep me"));

        var entry = await UpdateAsync("a.ics", new() { Title = "New", Location = "" });
        Assert.Equal(("New", "", Utc(5, 4, 13)), (entry.Title, entry.Location, entry.StartUtc));
        Assert.Contains("X-CUSTOM:keep me", Stored("a.ics"), StringComparison.Ordinal);

        // Given in Amsterdam time, kept in New York time, with the same length.
        entry = await UpdateAsync("a.ics", new() { Start = "2026-05-05T17:00" });
        Assert.Equal((Utc(5, 5, 15), Utc(5, 5, 15).AddMinutes(45)), (entry.StartUtc, entry.EndUtc));
        Assert.Contains("DTSTART;TZID=America/New_York:20260505T110000", Stored("a.ics"), StringComparison.Ordinal);
        entry = await UpdateAsync("a.ics", new() { End = "2026-05-05T19:00", TimeZone = "Europe/London" });
        Assert.Equal((Utc(5, 5, 15), Utc(5, 5, 18)), (entry.StartUtc, entry.EndUtc));
        Assert.Contains("TZID=Europe/London", Stored("a.ics"), StringComparison.Ordinal);

        entry = await UpdateAsync("a.ics", new() { Start = "2026-05-06" });
        Assert.Equal((new DateOnly(2026, 5, 6), new DateOnly(2026, 5, 6)), entry.Days);
        await UpdateAsync("a.ics", new() { End = "2026-05-08" });
        entry = await UpdateAsync("a.ics", new() { Start = "2026-05-11" });
        Assert.Equal((new DateOnly(2026, 5, 11), new DateOnly(2026, 5, 13)), entry.Days);
        entry = await UpdateAsync("a.ics", new() { Start = "2026-05-12T10:00" });
        Assert.Equal((Utc(5, 12, 8), Utc(5, 12, 9)), (entry.StartUtc, entry.EndUtc));
        await RefusedAsync("cannot be empty", () => UpdateAsync("a.ics", new() { Title = "" }));
    }

    [Fact]
    public async Task One_time_of_a_series_changes_without_the_rest()
    {
        _server.Put("work", "s.ics", Ics.Event("s", Weekly));

        var entry = await UpdateAsync("s.ics", new() { Title = "Later", Start = "2026-05-11T11:00" }, "20260511T070000Z");
        Assert.Equal(("Later", Utc(5, 11, 9), "20260511T070000Z"), (entry.Title, entry.StartUtc, entry.Occurrence));
        Assert.Equal([Utc(5, 4, 7), Utc(5, 11, 9), Utc(5, 18, 7)], await StartsAsync(Utc(5, 1), Utc(5, 20)));
        await UpdateAsync("s.ics", new() { Location = "Room" }, "20260511T070000Z");
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Count(Stored("s.ics"), "BEGIN:VEVENT"));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(Stored("s.ics"), "RRULE:FREQ=WEEKLY"));

        Assert.Equal("Weekly", await Writer.DeleteAsync(_fixture.UserId, Id("s.ics"), "20260511T070000Z", new("Claude"), _fixture.Ct));
        await Writer.DeleteAsync(_fixture.UserId, Id("s.ics"), "20260518T070000Z", new("Claude"), _fixture.Ct);
        Assert.Equal([Utc(5, 4, 7), Utc(5, 25, 7)], await StartsAsync(Utc(5, 1), Utc(5, 30)));

        await RefusedAsync("does not take place", () => UpdateAsync("s.ics", new() { Title = "x" }, "20260518T070000Z"));
        await RefusedAsync("does not take place", () => UpdateAsync("s.ics", new() { Title = "x" }, "20260512T070000Z"));
        await RefusedAsync("cannot repeat by itself", () => UpdateAsync("s.ics", new() { Recurrence = "FREQ=DAILY" }, "20260504T070000Z"));

        // Moving the series would bring the deleted times back.
        await RefusedAsync("changed or deleted", () => UpdateAsync("s.ics", new() { Start = "2026-05-04T10:00" }));
        await RefusedAsync("changed or deleted", () => UpdateAsync("s.ics", new() { Recurrence = "none" }));
        Assert.Equal("All", (await UpdateAsync("s.ics", new() { Title = "All" })).Title);
        Assert.Contains("X-CUSTOM:keep me", Stored("s.ics"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Whole_series_moves_only_when_the_rule_still_fits()
    {
        _server.Put("work", "s.ics", Ics.Event("s", Weekly));
        await UpdateAsync("s.ics", new() { Start = "2026-05-04T10:00" });
        Assert.Equal([Utc(5, 4, 8), Utc(5, 11, 8)], await StartsAsync(Utc(5, 1), Utc(5, 15)));
        await RefusedAsync("fixed days", () => UpdateAsync("s.ics", new() { Start = "2026-05-05T10:00" }));
        await UpdateAsync("s.ics", new() { Start = "2026-05-05T10:00", Recurrence = "FREQ=WEEKLY;BYDAY=TU" });
        Assert.Equal([Utc(5, 5, 8), Utc(5, 12, 8)], await StartsAsync(Utc(5, 1), Utc(5, 15)));
        await UpdateAsync("s.ics", new() { Recurrence = "none" });
        Assert.Equal([Utc(5, 5, 8)], await StartsAsync(Utc(5, 1), Utc(5, 15)));

        await Writer.DeleteAsync(_fixture.UserId, Id("s.ics"), null, new("Claude"), _fixture.Ct);
        Assert.Empty(_server.Folders["work"].Items);
        await RefusedAsync("no longer exists", () => UpdateAsync("s.ics", new() { Title = "x" }));
    }

    [Fact]
    public async Task Refuses_what_is_not_allowed_or_not_safe()
    {
        _server.Put("work", "a.ics", Ics.Event("a", "DTSTART:20260504T090000Z\nSUMMARY:x"));
        _server.Put("work", "invited.ics", Ics.Event("b", "DTSTART:20260504T090000Z\nSUMMARY:x\nATTENDEE:mailto:ann@example.org"));
        _server.Put("work", "broken.ics", "nonsense");
        _server.Put("work", "fast.ics", Ics.Event("c", "DTSTART:20260504T090000Z\nRRULE:FREQ=SECONDLY\nSUMMARY:x"));
        _server.Put("work", "part.ics", Ics.Event("d", "DTSTART:20260504T090000Z\nRECURRENCE-ID:20260504T080000Z\nSUMMARY:x"));
        var title = new EventInput { Title = "y" };

        await RefusedAsync("participants", () => UpdateAsync("invited.ics", title));
        await RefusedAsync("participants", () => Writer.DeleteAsync(_fixture.UserId, Id("invited.ics"), null, new(""), _fixture.Ct));
        await RefusedAsync("cannot be read", () => UpdateAsync("broken.ics", title));
        await RefusedAsync("cannot be read", () => UpdateAsync("fast.ics", title));
        await RefusedAsync("Only a part", () => UpdateAsync("part.ics", title));

        _server.HideETags = true;
        await RefusedAsync("version", () => UpdateAsync("a.ics", title));
        _server.HideETags = false;

        // Somebody else changes the event between reading and storing.
        _server.Intercept = c =>
        {
            if (c.Request.Method is "PUT" or "DELETE")
            {
                _server.Put("work", "a.ics", Ics.Event("a", "DTSTART:20260504T090000Z\nSUMMARY:theirs"));
            }

            return Task.FromResult(false);
        };
        await RefusedAsync("someone else", () => UpdateAsync("a.ics", title));
        await RefusedAsync("someone else", () => Writer.DeleteAsync(_fixture.UserId, Id("a.ics"), null, new(""), _fixture.Ct));
        _server.Intercept = null;
        Assert.Contains("theirs", Stored("a.ics"), StringComparison.Ordinal);
        Assert.Contains("someone else", (await _fixture.Db.Changes.AsNoTracking().OrderBy(c => c.Id).LastAsync()).Error, StringComparison.Ordinal);

        var eve = await _fixture.AddUserAsync("eve");
        await RefusedAsync("Unknown calendar", () => Writer.UpdateAsync(eve, Id("a.ics"), null, title, new(""), _fixture.Ct));
        Assert.False(await Writer.AnyAsync(eve, _fixture.Ct));
        Assert.True(await Writer.AnyAsync(_fixture.UserId, _fixture.Ct));
        await _fixture.Db.DavCollections.ExecuteUpdateAsync(s => s.SetProperty(c => c.WriteEnabled, false));
        await RefusedAsync("turned off", () => UpdateAsync("a.ics", title));
        await RefusedAsync("turned off", () => CreateAsync(title with { Start = "2026-05-06" }));
    }

    [Fact]
    public async Task Number_of_changes_is_limited()
    {
        for (var i = 0; i < new DavOptions().MaxChangesPerHour; i++)
        {
            _fixture.Db.Changes.Add(new ChangeLog
            {
                UserId = _fixture.UserId, AccountId = (await _fixture.Db.DavAccounts.SingleAsync()).Id, CreatedUtc = _fixture.Clock.Now.UtcDateTime,
            });
        }

        await _fixture.Db.SaveChangesAsync();
        var input = new EventInput { Title = new string('t', 500), Start = "2026-05-06" };
        await RefusedAsync("60 changes per hour", () => CreateAsync(input));
        _fixture.Clock.Now = _fixture.Clock.Now.AddHours(2);
        Assert.Equal(500, (await CreateAsync(input)).Title.Length);
    }

    [Fact]
    public async Task Client_changes_calendars_only_with_permission()
    {
        using var portal = new PortalFixture();
        var browser = await portal.SignedInAsync();
        var userId = await portal.UserIdAsync("bas");
        await portal.InScopeAsync<DavAccountService, object>(async s =>
            await s.SaveAsync(userId, null, DavAccountTests.Input(_server.Url), default));
        var work = await portal.InScopeAsync<AppDbContext, Guid>(db => db.DavCollections.Where(c => c.Name == "Work").Select(c => c.Id).SingleAsync());
        var create = new Dictionary<string, object?> { ["calendarId"] = work.ToString(), ["title"] = "Lunch <b>", ["start"] = "2026-05-06T12:00" };

        await using var reader = await portal.ConnectAsync(browser, name: "Reader", allow: "allow_calendar");
        await using var client = await portal.ConnectAsync(browser, name: "Planner", allow: "allow_calendar_write");
        Assert.Contains("permission", await ErrorAsync(reader, "create_event", create), StringComparison.Ordinal);
        Assert.DoesNotContain(await client.ListToolsAsync(), t => t.Name == "create_event");
        Assert.Contains("turned off", await ErrorAsync(client, "create_event", create), StringComparison.Ordinal);

        await portal.InScopeAsync<AppDbContext, int>(db => db.DavCollections.Where(c => c.Id == work)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.WriteEnabled, true)));
        Assert.DoesNotContain(await reader.ListToolsAsync(), t => t.Name == "create_event");
        var tools = (await client.ListToolsAsync()).ToDictionary(t => t.Name);
        Assert.True(tools["delete_event"].ProtocolTool.Annotations!.DestructiveHint);
        var calendars = (await CallAsync(client, "list_calendars", [])).GetProperty("calendars").EnumerateArray();
        Assert.Equal("Work", Assert.Single(calendars, c => c.GetProperty("canChange").GetBoolean()).GetProperty("name").GetString());

        var created = await CallAsync(client, "create_event", create);
        Assert.Equal("2026-05-06T12:00:00+02:00", created.GetProperty("start").GetString());
        var id = created.GetProperty("eventId").GetString();
        var changed = await CallAsync(client, "update_event", new() { ["eventId"] = id, ["title"] = "Dinner", ["start"] = "2026-05-06T18:00" });
        Assert.Equal(("Dinner", "2026-05-06T19:00:00+02:00"), (changed.GetProperty("title").GetString(), changed.GetProperty("end").GetString()));
        Assert.Equal("Dinner", (await CallAsync(client, "delete_event", new() { ["eventId"] = id })).GetProperty("deletedTitle").GetString());
        Assert.Contains("no longer exists", await ErrorAsync(client, "delete_event", new() { ["eventId"] = id }), StringComparison.Ordinal);

        var activity = await browser.TextAsync("/Activity");
        Assert.All(["Planner", "Event created", "Event changed", "Event deleted", "Lunch <b>", "Done."],
            text => Assert.Contains(text, activity, StringComparison.Ordinal));
        Assert.Contains("Change calendars", await browser.TextAsync("/Apps"), StringComparison.Ordinal);
    }
}
