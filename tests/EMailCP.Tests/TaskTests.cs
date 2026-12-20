using EMailCP.Core.Data;
using EMailCP.Core.Dav;
using EMailCP.Core.Mail;
using EMailCP.Tests.Fakes;
using Microsoft.EntityFrameworkCore;
using static EMailCP.Tests.CalendarReadTests;

namespace EMailCP.Tests;

public sealed class TaskTests : IAsyncLifetime
{
    private FakeDavServer _server = null!;
    private CoreFixture _fixture = null!;
    private Dictionary<string, Guid> _ids = null!;

    public async Task InitializeAsync()
    {
        _server = await FakeDavServer.StartAsync();
        _server.Folders["todo"] = new("Chores", "calendar") { Components = ["VTODO"] };
        _fixture = await CoreFixture.CreateAsync();
        _ids = await Ics.AddCalendarsAsync(_fixture, _server);
        await _fixture.Db.DavCollections.ExecuteUpdateAsync(s => s.SetProperty(c => c.WriteEnabled, true));
    }

    public async Task DisposeAsync()
    {
        await _fixture.DisposeAsync();
        await _server.DisposeAsync();
    }

    private TaskService Tasks => _fixture.Get<TaskService>();

    private ItemId Id(string name) => new(_ids["Chores"], name);

    private string Stored(string name) => _server.Folders["todo"].Items[name].Content;

    private void Put(string name, string lines) => _server.Put("todo", name,
        Ics.Event(name, lines).Replace("VEVENT", "VTODO", StringComparison.Ordinal));

    private Task<TaskEntry> CreateAsync(TaskInput input, string list = "Chores") =>
        Tasks.CreateAsync(_fixture.UserId, _ids[list], input, "Claude", _fixture.Ct);

    private Task<TaskEntry> UpdateAsync(string name, TaskInput input) =>
        Tasks.UpdateAsync(_fixture.UserId, Id(name), input, "Claude", _fixture.Ct);

    private Task<TaskResult> SearchAsync(string? text = null, bool all = false, Guid? list = null) =>
        Tasks.SearchAsync(_fixture.UserId, list, text, all, _fixture.Ct);

    private static async Task RefusedAsync(string expected, Func<Task> action) =>
        Assert.Contains(expected, (await Assert.ThrowsAsync<RuleException>(action)).Message, StringComparison.Ordinal);

    [Fact]
    public async Task Lists_open_tasks_in_order()
    {
        Put("later.ics", "SUMMARY:Later\nDUE;VALUE=DATE:20260601\nPRIORITY:1\nDESCRIPTION:with words");
        Put("now.ics", "SUMMARY:Now\nDUE;TZID=Europe/Amsterdam:20260504T090000\nPRIORITY:9");
        Put("some.ics", "SUMMARY:Some day\nRRULE:FREQ=DAILY\nPRIORITY:5");
        Put("done.ics", "SUMMARY:Done\nSTATUS:COMPLETED\nCOMPLETED:20260501T080000Z");
        Put("cancelled.ics", "SUMMARY:Cancelled\nSTATUS:CANCELLED");
        _server.Put("todo", "bad.ics", "BEGIN:VTODO nonsense");

        var result = await SearchAsync();
        Assert.Equal(["Now", "Later", "Some day"], result.Tasks.Select(t => t.Title));
        Assert.Equal(["low", "high", "normal"], result.Tasks.Select(t => t.Priority));
        Assert.Equal(new DateTime(2026, 5, 4, 7, 0, 0, DateTimeKind.Utc), result.Tasks[0].DueUtc);
        Assert.Equal((null, new DateOnly(2026, 6, 1)), (result.Tasks[0].DueDay, result.Tasks[1].DueDay));
        Assert.True(result.Tasks[2].Repeats);
        Assert.Contains("1 task(s) could not be read", Assert.Single(result.Problems), StringComparison.Ordinal);

        Assert.Equal(5, (await SearchAsync(all: true, list: _ids["Chores"])).Tasks.Count);
        Assert.Equal("Later", Assert.Single((await SearchAsync("WORDS later")).Tasks).Title);

        // Tasks are not events, and the other way around.
        var events = await _fixture.Get<CalendarReader>().SearchAsync(_fixture.UserId,
            new EventQuery { FromUtc = new(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), ToUtc = new(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc) }, _fixture.Ct);
        Assert.Empty(events.Entries);
        _server.Intercept = c =>
        {
            c.Response.StatusCode = 503;
            return Task.FromResult(true);
        };
        Assert.Contains("too busy", Assert.Single((await SearchAsync()).Problems), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Task_is_added_changed_and_completed()
    {
        var task = await CreateAsync(new() { Title = "Buy\nmilk", Due = "2026-05-06T12:00", Priority = "High", Description = "2 litres" });
        Assert.Equal(("Buy milk", "high", false), (task.Title, task.Priority, task.IsCompleted));
        Assert.Contains("DUE;TZID=Europe/Amsterdam:20260506T120000", Stored(task.ResourceName), StringComparison.Ordinal);
        Assert.Contains("BEGIN:VTIMEZONE", Stored(task.ResourceName), StringComparison.Ordinal);

        Put("a.ics", "SUMMARY:A\nDTSTART;VALUE=DATE:20260501\nDUE;VALUE=DATE:20260502\nX-CUSTOM:keep me\nPERCENT-COMPLETE:40");
        task = await UpdateAsync("a.ics", new() { Completed = true });
        Assert.True(task.IsCompleted);
        Assert.Equal(_fixture.Clock.Now.UtcDateTime, task.CompletedUtc!.Value, TimeSpan.FromSeconds(1));
        Assert.All(["X-CUSTOM:keep me", "PERCENT-COMPLETE:100", "STATUS:COMPLETED", "DTSTART"],
            text => Assert.Contains(text, Stored("a.ics"), StringComparison.Ordinal));
        task = await UpdateAsync("a.ics", new() { Completed = false, Due = "2026-04-01", Priority = "" });
        Assert.Equal((false, null, new DateOnly(2026, 4, 1)), (task.IsCompleted, task.CompletedUtc, task.DueDay));
        Assert.DoesNotContain("DTSTART", Stored("a.ics"), StringComparison.Ordinal);
        task = await UpdateAsync("a.ics", new() { Due = "", Priority = "low", Description = "x" });
        Assert.Equal((null, "low", "x"), (task.DueUtc, task.Priority, task.Description));

        Assert.Equal("A", await Tasks.DeleteAsync(_fixture.UserId, Id("a.ics"), "Claude", _fixture.Ct));
        Assert.False(_server.Folders["todo"].Items.ContainsKey("a.ics"));
        Assert.Equal(["Task created", "Task completed", "Task reopened", "Task changed", "Task deleted"],
            await _fixture.Db.Changes.OrderBy(c => c.Id).Select(c => c.Action).ToListAsync());
    }

    [Fact]
    public async Task Refuses_what_is_not_possible_or_not_allowed()
    {
        Put("daily.ics", "SUMMARY:Daily\nDUE:20260504T090000Z\nDTSTART:20260504T080000Z\nRRULE:FREQ=DAILY");
        Put("shared.ics", "SUMMARY:x\nATTENDEE:mailto:ann@example.org");
        Put("plain.ics", "SUMMARY:x");
        _server.Put("todo", "event.ics", Ics.Event("e", "DTSTART:20260504T090000Z\nSUMMARY:x"));

        await RefusedAsync("repeats", () => UpdateAsync("daily.ics", new() { Completed = true }));
        await RefusedAsync("repeats", () => UpdateAsync("daily.ics", new() { Due = "2026-05-05" }));
        Assert.Equal("New", (await UpdateAsync("daily.ics", new() { Title = "New" })).Title);
        await RefusedAsync("participants", () => UpdateAsync("shared.ics", new() { Title = "y" }));
        await RefusedAsync("not a task", () => UpdateAsync("event.ics", new() { Title = "y" }));
        await RefusedAsync("no longer exists", () => UpdateAsync("gone.ics", new() { Title = "y" }));
        await RefusedAsync("high, normal or low", () => UpdateAsync("plain.ics", new() { Priority = "urgent" }));
        await RefusedAsync("title", () => CreateAsync(new() { Title = "" }));
        await RefusedAsync("cannot hold tasks", () => CreateAsync(new() { Title = "x" }, "Work"));
        await RefusedAsync("cannot hold events", () => _fixture.Get<CalendarWriter>().CreateAsync(
            _fixture.UserId, _ids["Chores"], new() { Title = "x", Start = "2026-05-04" }, new("Claude"), _fixture.Ct));

        // A task is not an event, whatever tool its id is given to.
        await RefusedAsync("cannot be read", () => _fixture.Get<CalendarWriter>().DeleteAsync(
            _fixture.UserId, Id("plain.ics"), null, new("Claude"), _fixture.Ct));
        await _fixture.Db.DavCollections.ExecuteUpdateAsync(s => s.SetProperty(c => c.WriteEnabled, false));
        await RefusedAsync("turned off", () => UpdateAsync("plain.ics", new() { Title = "y" }));
        await RefusedAsync("Unknown calendar", async () =>
            await Tasks.DeleteAsync(await _fixture.AddUserAsync("eve"), Id("plain.ics"), "", _fixture.Ct));
    }

    [Fact]
    public async Task Client_handles_tasks_with_permission()
    {
        using var portal = new PortalFixture();
        var browser = await portal.SignedInAsync();
        var userId = await portal.UserIdAsync("bas");
        await portal.InScopeAsync<DavAccountService, object>(async s =>
            await s.SaveAsync(userId, null, DavAccountTests.Input(_server.Url), default));
        var list = await portal.InScopeAsync<AppDbContext, Guid>(async db =>
        {
            await db.DavCollections.ExecuteUpdateAsync(s => s.SetProperty(c => c.WriteEnabled, true));
            return await db.DavCollections.Where(c => c.Name == "Chores").Select(c => c.Id).SingleAsync();
        });

        await using var reader = await portal.ConnectAsync(browser, name: "Reader", allow: "allow_calendar");
        var names = (await reader.ListToolsAsync()).Select(t => t.Name).ToList();
        Assert.Contains("search_tasks", names);
        Assert.DoesNotContain("create_task", names);
        Assert.Contains("permission", await ErrorAsync(reader, "delete_task", new() { ["taskId"] = "x" }), StringComparison.Ordinal);

        await using var client = await portal.ConnectAsync(browser, name: "Planner", allow: "allow_calendar_write");
        var created = await CallAsync(client, "create_task",
            new() { ["calendarId"] = list.ToString(), ["title"] = "Milk", ["due"] = "2026-05-06", ["description"] = new string('a', 2001) });
        Assert.Equal(("2026-05-06", true), (created.GetProperty("due").GetString(), created.GetProperty("descriptionCut").GetBoolean()));
        var id = created.GetProperty("taskId").GetString();
        var moved = await CallAsync(client, "update_task", new() { ["taskId"] = id, ["due"] = "2026-05-06T12:00", ["completed"] = true });
        Assert.Equal("2026-05-06T12:00:00+02:00", moved.GetProperty("due").GetString());
        Assert.NotNull(moved.GetProperty("completedAt").GetString());
        Assert.Empty((await CallAsync(client, "search_tasks", [])).GetProperty("tasks").EnumerateArray());
        Assert.Single((await CallAsync(client, "search_tasks", new() { ["includeCompleted"] = true, ["calendarId"] = list.ToString() }))
            .GetProperty("tasks").EnumerateArray());
        Assert.Equal("Milk", (await CallAsync(client, "delete_task", new() { ["taskId"] = id })).GetProperty("deletedTitle").GetString());
    }
}
