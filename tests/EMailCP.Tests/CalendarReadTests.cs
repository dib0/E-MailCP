using System.Text.Json;
using EMailCP.Core.Data;
using EMailCP.Core.Dav;
using EMailCP.Core.Mail;
using EMailCP.Tests.Fakes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace EMailCP.Tests;

internal static class Ics
{
    public static string Event(string uid, string lines) =>
        $"BEGIN:VCALENDAR\nVERSION:2.0\nPRODID:-//test\n{Part(uid, lines)}\nEND:VCALENDAR\n";

    public static string Part(string uid, string lines) =>
        $"BEGIN:VEVENT\nUID:{uid}\nDTSTAMP:20260101T000000Z\n{lines}\nEND:VEVENT";

    public static string Series(string master, string changed) =>
        Event("series", master).Replace("END:VCALENDAR", Part("series", changed) + "\nEND:VCALENDAR", StringComparison.Ordinal);

    /// <summary>Adds the account of the fake server and returns the ids of its calendars by name.</summary>
    public static async Task<Dictionary<string, Guid>> AddCalendarsAsync(CoreFixture fixture, FakeDavServer server)
    {
        var (_, errors) = await fixture.Get<DavAccountService>().SaveAsync(fixture.UserId, null, DavAccountTests.Input(server.Url), fixture.Ct);
        Assert.Empty(errors);
        return await fixture.Db.DavCollections.AsNoTracking().ToDictionaryAsync(c => c.Name, c => c.Id);
    }
}

public sealed class CalendarReadTests
{
    private static DateTime Utc(int month, int day, int hour = 0, int minute = 0) => new(2026, month, day, hour, minute, 0, DateTimeKind.Utc);

    private static Task<EventResult> SearchAsync(CoreFixture fixture, DateTime from, DateTime to, string? text = null, Guid? calendar = null) =>
        fixture.Get<CalendarReader>().SearchAsync(fixture.UserId, new EventQuery { FromUtc = from, ToUtc = to, Text = text, CalendarId = calendar }, fixture.Ct);

    [Fact]
    public async Task Series_keep_their_clock_time_and_their_exceptions()
    {
        await using var server = await FakeDavServer.StartAsync();
        server.Put("work", "series.ics", Ics.Series(
            """
            DTSTART;TZID=Europe/Amsterdam:20260323T090000
            DTEND;TZID=Europe/Amsterdam:20260323T100000
            RRULE:FREQ=WEEKLY
            EXDATE;TZID=Europe/Amsterdam:20260406T090000
            SUMMARY:Weekly
            """,
            """
            RECURRENCE-ID:20260413T070000Z
            DTSTART;TZID=Europe/Amsterdam:20260414T110000
            DTEND;TZID=Europe/Amsterdam:20260414T120000
            SUMMARY:Moved
            """));
        await using var fixture = await CoreFixture.CreateAsync();
        await Ics.AddCalendarsAsync(fixture, server);

        var result = await SearchAsync(fixture, Utc(3, 20), Utc(4, 21));

        Assert.Empty(result.Problems);
        Assert.Equal(
            [("Weekly", Utc(3, 23, 8)), ("Weekly", Utc(3, 30, 7)), ("Moved", Utc(4, 14, 9)), ("Weekly", Utc(4, 20, 7))],
            result.Entries.Select(e => (e.Title, e.StartUtc)));
        Assert.Equal(["20260323T080000Z", "20260330T070000Z", "20260413T070000Z", "20260420T070000Z"], result.Entries.Select(e => e.Occurrence));

        var reader = fixture.Get<CalendarReader>();
        var id = new ItemId(result.Entries[0].CalendarId, "series.ics");
        Assert.Equal("Moved", (await reader.FindAsync(fixture.UserId, id, "20260413T070000Z", fixture.Ct)).Title);
        Assert.Equal(Utc(4, 20, 7), (await reader.FindAsync(fixture.UserId, id, " 20260420T070000Z ", fixture.Ct)).StartUtc);
        var series = await reader.FindAsync(fixture.UserId, id, null, fixture.Ct);
        Assert.Equal(("FREQ=WEEKLY", null), (series.Recurrence, series.Occurrence));
        await Assert.ThrowsAsync<RuleException>(() => reader.FindAsync(fixture.UserId, id, "20260406T070000Z", fixture.Ct));
        await Assert.ThrowsAsync<RuleException>(() => reader.FindAsync(fixture.UserId, id, "rubbish", fixture.Ct));
    }

    [Fact]
    public async Task All_kinds_of_times_are_understood()
    {
        await using var server = await FakeDavServer.StartAsync();
        server.Put("work", "days.ics", Ics.Event("a", "DTSTART;VALUE=DATE:20260501\nDTEND;VALUE=DATE:20260503\nSUMMARY:Days"));
        server.Put("work", "day.ics", Ics.Event("b", "DTSTART;VALUE=DATE:20260504\nSUMMARY:Day"));
        server.Put("work", "floating.ics", Ics.Event("c", "DTSTART:20260505T100000\nDURATION:PT30M\nSUMMARY:Floating"));
        server.Put("work", "windows.ics", Ics.Event("d", "DTSTART;TZID=W. Europe Standard Time:20260506T100000\nDTEND;TZID=W. Europe Standard Time:20260506T110000\nSUMMARY:Windows"));
        server.Put("work", "point.ics", Ics.Event("e", "DTSTART:20260507T100000Z\nSUMMARY:Point"));
        server.Put("work", "long.ics", Ics.Event("f", "DTSTART:20260401T100000Z\nDTEND:20260508T100000Z\nSUMMARY:Long"));
        server.Put("work", "old.ics", Ics.Event("g", "DTSTART:19990101T100000Z\nDTEND:19990101T110000Z\nRRULE:FREQ=DAILY\nSUMMARY:Old"));
        await using var fixture = await CoreFixture.CreateAsync();
        await Ics.AddCalendarsAsync(fixture, server);

        var result = await SearchAsync(fixture, Utc(5, 1), Utc(5, 8));
        Assert.Empty(result.Problems);
        var one = result.Entries.Where(e => e.Title != "Old").ToDictionary(e => e.Title);

        Assert.Equal((new DateOnly(2026, 5, 1), new DateOnly(2026, 5, 2)), one["Days"].Days);
        Assert.Equal((Utc(4, 30, 22), Utc(5, 2, 22)), (one["Days"].StartUtc, one["Days"].EndUtc));
        Assert.Equal((new DateOnly(2026, 5, 4), new DateOnly(2026, 5, 4)), one["Day"].Days);
        Assert.Equal((Utc(5, 5, 8), Utc(5, 5, 8, 30)), (one["Floating"].StartUtc, one["Floating"].EndUtc));
        Assert.Equal(Utc(5, 6, 8), one["Windows"].StartUtc);
        Assert.Equal(one["Point"].StartUtc, one["Point"].EndUtc);
        Assert.Contains("Long", one.Keys);
        Assert.Equal(7, result.Entries.Count(e => e.Title == "Old"));
    }

    [Fact]
    public async Task Broken_and_hostile_events_are_reported_and_do_not_stop_the_rest()
    {
        await using var server = await FakeDavServer.StartAsync();
        server.Put("work", "good.ics", Ics.Event("a", "DTSTART:20260505T100000Z\nDTEND:20260505T110000Z\nSUMMARY:Good"));
        server.Put("work", "zone.ics", Ics.Event("b", "DTSTART;TZID=Nowhere/Land:20260505T100000\nSUMMARY:x"));
        server.Put("work", "seconds.ics", Ics.Event("c", "DTSTART:19700101T000000Z\nRRULE:FREQ=SECONDLY\nSUMMARY:x"));
        server.Put("work", "minutes.ics", Ics.Event("d", $"DTSTART:19700101T000000Z\nRRULE:FREQ=HOURLY;BYMINUTE={string.Join(',', Enumerable.Range(0, 60))}\nSUMMARY:x"));
        server.Put("work", "never.ics", Ics.Event("e", "DTSTART:20260101T000000Z\nRRULE:FREQ=YEARLY;BYMONTH=2;BYMONTHDAY=30\nSUMMARY:x"));
        server.Put("work", "nostart.ics", Ics.Event("f", "SUMMARY:x"));
        server.Put("work", "garbage.ics", "BEGIN:VEVENT garbage");
        await using var fixture = await CoreFixture.CreateAsync();
        var ids = await Ics.AddCalendarsAsync(fixture, server);

        var result = await SearchAsync(fixture, Utc(5, 1), Utc(5, 8)).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal("Good", Assert.Single(result.Entries).Title);
        Assert.Contains("could not be read", Assert.Single(result.Problems), StringComparison.Ordinal);

        var reader = fixture.Get<CalendarReader>();
        foreach (var name in new[] { "zone.ics", "garbage.ics", "gone.ics" })
        {
            await Assert.ThrowsAsync<RuleException>(() => reader.FindAsync(fixture.UserId, new ItemId(ids["Work"], name), null, fixture.Ct));
        }

        // A gap between events that cannot be read is not free time.
        var free = new FreeTimeQuery { FromUtc = Utc(5, 1), ToUtc = Utc(5, 8), Length = TimeSpan.FromHours(1), Zone = CalendarTime.Zone("UTC") };
        Assert.Contains("cannot be determined", (await Assert.ThrowsAsync<RuleException>(
            () => reader.FreeTimeAsync(fixture.UserId, free, fixture.Ct))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Search_respects_owner_switches_text_and_limits()
    {
        await using var server = await FakeDavServer.StartAsync();
        server.Put("work", "a.ics", Ics.Event("a", "DTSTART:20260505T100000Z\nSUMMARY:Budget\nLOCATION:Utrecht\nORGANIZER;CN=Ann:mailto:ann@example.org\nATTENDEE;PARTSTAT=ACCEPTED:mailto:ben@example.org"));
        server.Put("home", "b.ics", Ics.Event("b", "DTSTART:20260505T110000Z\nSUMMARY:Dentist"));
        server.Put("home", "c.ics", Ics.Event("c", "DTSTART:20260506T110000Z\nRRULE:FREQ=HOURLY\nSUMMARY:Often"));
        await using var fixture = await CoreFixture.CreateAsync(new() { ["Calendar:MaxEvents"] = "5" });
        var ids = await Ics.AddCalendarsAsync(fixture, server);
        async Task<IEnumerable<string>> Titles(string? text = null, Guid? calendar = null) =>
            (await SearchAsync(fixture, Utc(5, 5), Utc(5, 6), text, calendar)).Entries.Select(e => e.Title);

        Assert.Equal(["Budget", "Dentist"], await Titles());
        Assert.Equal(["Budget"], await Titles("utrecht ANN ben@"));
        Assert.Empty(await Titles("utrecht nobody"));
        Assert.Equal(["Dentist"], await Titles(calendar: ids["Home"]));
        var many = await SearchAsync(fixture, Utc(5, 5), Utc(5, 8));
        Assert.Equal(5, many.Entries.Count);
        Assert.Contains("first 5", Assert.Single(many.Problems), StringComparison.Ordinal);
        await Assert.ThrowsAsync<RuleException>(() => SearchAsync(fixture, Utc(5, 5), Utc(5, 5)));
        await Assert.ThrowsAsync<RuleException>(() => SearchAsync(fixture, Utc(1, 1), Utc(1, 1).AddYears(2)));

        var reader = fixture.Get<CalendarReader>();
        var eve = await fixture.AddUserAsync("eve");
        Assert.Empty(await reader.CalendarsAsync(eve, fixture.Ct));
        Assert.Equal("UTC", (await reader.ZoneAsync(eve, null, null, fixture.Ct)).Id);
        await Assert.ThrowsAsync<RuleException>(() => reader.FindAsync(eve, new ItemId(ids["Work"], "a.ics"), null, fixture.Ct));

        await fixture.Db.DavCollections.Where(c => c.Id == ids["Home"]).ExecuteUpdateAsync(s => s.SetProperty(c => c.ReadEnabled, false));
        Assert.Equal(["Budget"], await Titles());
        await Assert.ThrowsAsync<RuleException>(() => SearchAsync(fixture, Utc(5, 5), Utc(5, 6), calendar: ids["Home"]));
        server.Folders.TryRemove("work", out _);
        Assert.Contains("no longer exists", Assert.Single((await SearchAsync(fixture, Utc(5, 5), Utc(5, 6))).Problems), StringComparison.Ordinal);
        await fixture.Db.DavAccounts.ExecuteUpdateAsync(s => s.SetProperty(a => a.IsEnabled, false));
        Assert.False(await reader.AnyAsync(fixture.UserId, fixture.Ct));
    }

    [Fact]
    public async Task Free_time_is_what_remains_of_working_hours()
    {
        await using var server = await FakeDavServer.StartAsync();
        // Monday 4 May 2026 until Sunday 10 May. Amsterdam is UTC+2.
        server.Put("work", "a.ics", Ics.Event("a", "DTSTART:20260504T080000Z\nDTEND:20260504T090000Z\nSUMMARY:x"));
        server.Put("home", "b.ics", Ics.Event("b", "DTSTART:20260504T083000Z\nDTEND:20260504T100000Z\nSUMMARY:overlap"));
        server.Put("home", "c.ics", Ics.Event("c", "DTSTART;VALUE=DATE:20260505\nSUMMARY:whole day"));
        server.Put("home", "d.ics", Ics.Event("d", "DTSTART;VALUE=DATE:20260506\nTRANSP:TRANSPARENT\nSUMMARY:birthday"));
        server.Put("home", "e.ics", Ics.Event("e", "DTSTART:20260506T070000Z\nDTEND:20260506T150000Z\nSTATUS:CANCELLED\nSUMMARY:cancelled"));
        await using var fixture = await CoreFixture.CreateAsync();
        await Ics.AddCalendarsAsync(fixture, server);
        Task<IReadOnlyList<(DateTime, DateTime)>> Free(FreeTimeQuery query) =>
            fixture.Get<CalendarReader>().FreeTimeAsync(fixture.UserId, query, fixture.Ct);
        var query = new FreeTimeQuery { FromUtc = Utc(5, 4, 6), ToUtc = Utc(5, 6, 12), Length = TimeSpan.FromMinutes(60), Zone = CalendarTime.Zone("Europe/Amsterdam") };

        Assert.Equal([(Utc(5, 4, 7), Utc(5, 4, 8)), (Utc(5, 4, 10), Utc(5, 4, 15)), (Utc(5, 6, 7), Utc(5, 6, 12))], await Free(query));
        Assert.Equal(2, (await Free(query with { Length = TimeSpan.FromMinutes(61) })).Count);
        Assert.Empty(await Free(query with { FromUtc = Utc(5, 8, 22), ToUtc = Utc(5, 10, 22) }));
        Assert.Equal(2, (await Free(query with { FromUtc = Utc(5, 8, 22), ToUtc = Utc(5, 10, 22), Weekends = true })).Count);
        Assert.Equal(100, (await Free(query with { ToUtc = Utc(12, 31) })).Count);
        await Assert.ThrowsAsync<RuleException>(() => Free(query with { Length = TimeSpan.Zero }));
        await Assert.ThrowsAsync<RuleException>(() => Free(query with { DayEnd = new TimeOnly(8, 0) }));
    }

    [Theory]
    [InlineData("2026-03-29", true, "2026-03-28T23:00:00Z")]
    [InlineData("2026-03-29T02:30", false, "2026-03-29T01:30:00Z")]
    [InlineData("2026-05-01 09:00", false, "2026-05-01T07:00:00Z")]
    [InlineData("2026-05-01T09:00:00Z", false, "2026-05-01T09:00:00Z")]
    [InlineData("2026-05-01T09:00:00.123+05:30", false, "2026-05-01T03:30:00Z")]
    public void Times_are_read_in_the_zone_of_the_user(string text, bool isDate, string utc)
    {
        var zone = CalendarTime.Zone("Europe/Amsterdam");
        var given = CalendarTime.Parse(text, zone, "start");
        Assert.Equal((isDate, utc), (given.IsDate, given.Utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture)));
        Assert.Equal(given.Utc, CalendarTime.ToUtc(CalendarTime.ToLocal(given.Utc, zone), zone));
    }

    [Theory]
    [InlineData("")]
    [InlineData("tomorrow")]
    [InlineData("0001-01-01")]
    [InlineData("9999-12-31T10:00")]
    [InlineData("9999-12-31T10:00Z")]
    [InlineData("01/02/2026")]
    public void Unclear_times_are_refused(string text) =>
        Assert.Throws<RuleException>(() => CalendarTime.Parse(text, CalendarTime.Zone("UTC"), "start"));

    [Theory]
    [InlineData("a.ics", true)]
    [InlineData("user%40example.com.ics", true)]
    [InlineData("", false)]
    [InlineData("..", false)]
    [InlineData("%2e%2E", false)]
    [InlineData("a/b", false)]
    [InlineData("a%2Fb", false)]
    [InlineData("a%5cb", false)]
    [InlineData("a\\b", false)]
    [InlineData("a?b", false)]
    [InlineData("a#b", false)]
    [InlineData("a b", false)]
    [InlineData("caf\u00e9", false)]
    public void Ids_cannot_leave_their_calendar(string name, bool expected)
    {
        Assert.Equal(expected, DavClient.IsSafeName(name));
        var text = $"{Guid.Empty:N}.{name}";
        if (expected)
        {
            Assert.Equal(text, ItemId.Parse(text).ToString());
        }
        else
        {
            Assert.Throws<RuleException>(() => ItemId.Parse(text));
        }

        Assert.Throws<RuleException>(() => ItemId.Parse(name));
    }

    [Fact]
    public void Unsafe_ids_are_refused_again_before_the_request() =>
        Assert.False(DavClient.IsSafeName(null));

    [Fact]
    public async Task Client_reads_calendars_only_with_permission()
    {
        await using var server = await FakeDavServer.StartAsync();
        server.Put("work", "a.ics", Ics.Event("a",
            "DTSTART;TZID=Europe/Amsterdam:20260505T100000\nDTEND;TZID=Europe/Amsterdam:20260505T110000\nSUMMARY:Budget\nSTATUS:CONFIRMED\n"
            + "LOCATION:Room 1\nORGANIZER;CN=Ann:mailto:ann@example.org\nATTENDEE;CN=Ben:mailto:ben@example.org\nDESCRIPTION:" + new string('d', 10_001)));
        server.Put("home", "b.ics", Ics.Event("b", "DTSTART;VALUE=DATE:20260520\nSUMMARY:Holiday"));
        using var portal = new PortalFixture { Configure = s => s.AddSingleton<TimeProvider>(new FixedClock()) };
        var browser = await portal.SignedInAsync();
        var userId = await portal.UserIdAsync("bas");
        await using var first = await portal.ConnectAsync(browser, allow: "allow_calendar");
        Assert.DoesNotContain(await first.ListToolsAsync(), t => t.Name == "search_events");
        await portal.InScopeAsync<DavAccountService, object>(async s =>
            await s.SaveAsync(userId, null, DavAccountTests.Input(server.Url), default));

        await using var refused = await portal.ConnectAsync(browser);
        Assert.DoesNotContain(await refused.ListToolsAsync(), t => t.Name == "list_calendars");
        Assert.Contains("permission", await ErrorAsync(refused, "list_calendars", []), StringComparison.Ordinal);

        var tools = (await first.ListToolsAsync()).ToDictionary(t => t.Name);
        Assert.All(["list_calendars", "search_events", "get_event", "find_free_time"],
            name => Assert.True(tools[name].ProtocolTool.Annotations!.ReadOnlyHint));
        Assert.Contains("Read calendars", await browser.TextAsync("/Apps"), StringComparison.Ordinal);

        var calendars = await CallAsync(first, "list_calendars", []);
        Assert.Equal("Europe/Amsterdam", calendars.GetProperty("timeZone").GetString());
        Assert.EndsWith("+02:00", calendars.GetProperty("now").GetString(), StringComparison.Ordinal);
        var work = calendars.GetProperty("calendars").EnumerateArray().Single(c => c.GetProperty("name").GetString() == "Work").GetProperty("calendarId").GetString();

        var found = (await CallAsync(first, "search_events", new() { ["start"] = "2026-05-05", ["end"] = "2026-05-05", ["calendarId"] = work })).GetProperty("events");
        Assert.Equal(1, found.GetArrayLength());
        Assert.Equal("2026-05-05T10:00:00+02:00", found[0].GetProperty("start").GetString());
        var upcoming = (await CallAsync(first, "search_events", [])).GetProperty("events");
        Assert.Equal(("2026-05-20", "2026-05-20", true), (upcoming[0].GetProperty("start").GetString(), upcoming[0].GetProperty("end").GetString(), upcoming[0].GetProperty("allDay").GetBoolean()));

        var detail = await CallAsync(first, "get_event", new() { ["eventId"] = found[0].GetProperty("eventId").GetString(), ["timeZone"] = "UTC" });
        Assert.Equal("2026-05-05T08:00:00+00:00", detail.GetProperty("event").GetProperty("start").GetString());
        Assert.Equal("ann@example.org", detail.GetProperty("organizer").GetProperty("address").GetString());
        Assert.Equal("needs-action", detail.GetProperty("attendees")[0].GetProperty("status").GetString());
        Assert.Equal((10_000, true), (detail.GetProperty("description").GetString()!.Length, detail.GetProperty("descriptionCut").GetBoolean()));

        var free = await CallAsync(first, "find_free_time", new() { ["minutes"] = 60, ["start"] = "2026-05-05T08:00", ["end"] = "2026-05-05T14:00" });
        Assert.Equal([60, 180], free.GetProperty("slots").EnumerateArray().Select(s => s.GetProperty("minutes").GetInt32()));
        Assert.Contains("09:00", await ErrorAsync(first, "find_free_time", new() { ["minutes"] = 60, ["dayStart"] = "9" }), StringComparison.Ordinal);
        Assert.Contains("time zone", await ErrorAsync(first, "search_events", new() { ["timeZone"] = "Mars" }), StringComparison.Ordinal);
        Assert.Contains("not a valid id", await ErrorAsync(first, "get_event", new() { ["eventId"] = "x" }), StringComparison.Ordinal);
        Assert.Contains("not a valid id", await ErrorAsync(first, "search_events", new() { ["calendarId"] = "x" }), StringComparison.Ordinal);
    }

    internal sealed class FixedClock : TimeProvider
    {
        // Tokens are checked against the real clock, so only the date that matters for calendars is fixed.
        private readonly TimeSpan _shift = new DateTimeOffset(2026, 5, 19, 12, 0, 0, TimeSpan.Zero) - DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + _shift;
    }

    internal static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        var result = await client.CallToolAsync(tool, arguments);
        var text = Assert.IsType<TextContentBlock>(result.Content[0]).Text;
        Assert.False(result.IsError ?? false, text);
        return JsonDocument.Parse(text).RootElement;
    }

    internal static async Task<string> ErrorAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        var result = await client.CallToolAsync(tool, arguments);
        Assert.True(result.IsError);
        return Assert.IsType<TextContentBlock>(result.Content[0]).Text;
    }
}
