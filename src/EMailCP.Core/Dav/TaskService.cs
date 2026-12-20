using System.Collections.Concurrent;
using EMailCP.Core.Data;
using EMailCP.Core.Mail;
using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using Microsoft.Extensions.Options;
using NodaTime;

namespace EMailCP.Core.Dav;

public sealed record TaskEntry
{
    public Guid ListId { get; init; }
    public string ListName { get; init; } = "";
    public string ResourceName { get; init; } = "";
    public string Title { get; init; } = "";
    public string Description { get; init; } = "";
    public DateTime? DueUtc { get; init; }

    /// <summary>Set when the task is due on a day, without a time.</summary>
    public DateOnly? DueDay { get; init; }

    /// <summary>high, normal, low, or empty.</summary>
    public string Priority { get; init; } = "";
    public bool IsCompleted { get; init; }
    public DateTime? CompletedUtc { get; init; }
    public bool Repeats { get; init; }
}

/// <summary>What to store. Null means: not given, so a change leaves it as it is.</summary>
public sealed record TaskInput
{
    public string? Title { get; init; }
    public string? Description { get; init; }

    /// <summary>ISO 8601 date or time. An empty text removes it.</summary>
    public string? Due { get; init; }
    public string? Priority { get; init; }
    public bool? Completed { get; init; }
}

/// <param name="Problems">What is missing from the answer, in words for the user.</param>
public sealed record TaskResult(IReadOnlyList<TaskEntry> Tasks, IReadOnlyList<string> Problems);

/// <summary>Tasks (VTODO) on calendar servers, with the same switches and limits as events.</summary>
public sealed class TaskService(
    CalendarReader reader, DavClient client, ChangeRecorder recorder, IOptions<DavOptions> options, TimeProvider time)
{
    private const int MaxParallel = 4;
    private const int MaxTerms = 10;

    private readonly DavOptions _options = options.Value;

    public async Task<TaskResult> SearchAsync(
        Guid userId, Guid? listId, string? text, bool includeCompleted, CancellationToken ct)
    {
        IReadOnlyList<DavCollection> lists = listId is { } id
            ? [await reader.CalendarAsync(userId, id, ct)]
            : (await reader.CalendarsAsync(userId, ct)).Where(c => c.HasTasks).ToList();
        var tasks = new ConcurrentBag<TaskEntry>();
        var problems = new ConcurrentBag<string>();
        await Parallel.ForEachAsync(lists, new ParallelOptions { MaxDegreeOfParallelism = MaxParallel, CancellationToken = ct }, async (list, token) =>
        {
            try
            {
                var unreadable = 0;
                foreach (var resource in await client.QueryAsync(list, "VTODO", null, token))
                {
                    if (TryRead(resource, list) is { } task)
                    {
                        tasks.Add(task);
                    }
                    else
                    {
                        unreadable++;
                    }
                }

                if (unreadable > 0)
                {
                    problems.Add($"{list.Name}: {unreadable} task(s) could not be read and are missing.");
                }
            }
            catch (RuleException ex)
            {
                problems.Add($"{list.Name}: {ex.Message}");
            }
        });

        var terms = (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Take(MaxTerms).ToList();
        var matches = tasks
            .Where(t => (includeCompleted || !t.IsCompleted) && terms.TrueForAll(term =>
                t.Title.Contains(term, StringComparison.CurrentCultureIgnoreCase)
                || t.Description.Contains(term, StringComparison.CurrentCultureIgnoreCase)))
            .OrderBy(t => t.IsCompleted).ThenBy(t => t.DueUtc ?? DateTime.MaxValue).ThenBy(t => t.Title, StringComparer.Ordinal).ToList();
        if (matches.Count > _options.MaxEvents)
        {
            problems.Add($"Only the first {_options.MaxEvents} tasks are shown.");
        }

        return new TaskResult(matches.Take(_options.MaxEvents).ToList(), problems.Order(StringComparer.Ordinal).ToList());
    }

    /// <exception cref="RuleException">The request is refused or the calendar server did not accept it.</exception>
    public async Task<TaskEntry> CreateAsync(Guid userId, Guid listId, TaskInput input, string clientName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        var list = await reader.WritableAsync(userId, listId, ct);
        if (!list.HasTasks)
        {
            throw new RuleException("This calendar cannot hold tasks. Use one from list_calendars where tasks is true.");
        }

        if (CalendarReader.Clean(input.Title) is null)
        {
            throw new RuleException("Give the task a title.");
        }

        var content = new Calendar { ProductId = "-//E-MailCP//EN" };
        var item = new Todo { Uid = Guid.NewGuid().ToString(), Created = Now, Status = TodoStatus.NeedsAction };
        content.Todos.Add(item);
        Apply(content, item, input, CalendarTime.Zone(list.Account!.TimeZone));
        var name = item.Uid + ".ics";
        await RunAsync(userId, list, clientName, "Task created", item,
            () => client.PutAsync(list, name, CalendarWriter.Serialize(content), null, ct), ct);
        return Describe(item, list, name);
    }

    /// <exception cref="RuleException">The request is refused or the calendar server did not accept it.</exception>
    public async Task<TaskEntry> UpdateAsync(Guid userId, ItemId id, TaskInput input, string clientName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        var (list, resource, content, item) = await LoadAsync(userId, id, ct);
        if (CalendarContent.Repeats(item) && (input.Due is not null || input.Completed is not null))
        {
            // Programs differ in how they move a repeating task to its next time.
            throw new RuleException("This task repeats. Only the user can complete it or move it, in their own program.");
        }

        Apply(content, item, input, CalendarTime.Zone(list.Account!.TimeZone));
        var action = input.Completed switch { true => "Task completed", false => "Task reopened", _ => "Task changed" };
        await RunAsync(userId, list, clientName, action, item,
            () => client.PutAsync(list, id.Name, CalendarWriter.Serialize(content), resource, ct), ct);
        return Describe(item, list, id.Name);
    }

    /// <returns>The title of the deleted task.</returns>
    /// <exception cref="RuleException">The request is refused or the calendar server did not accept it.</exception>
    public async Task<string> DeleteAsync(Guid userId, ItemId id, string clientName, CancellationToken ct)
    {
        var (list, resource, _, item) = await LoadAsync(userId, id, ct);
        await RunAsync(userId, list, clientName, "Task deleted", item, () => client.DeleteAsync(list, resource, ct), ct);
        return item.Summary ?? "";
    }

    private CalDateTime Now
    {
        get
        {
            var now = time.GetUtcNow().UtcDateTime;
            return new CalDateTime(now.AddTicks(-(now.Ticks % TimeSpan.TicksPerSecond)), CalDateTime.UtcTzId, true);
        }
    }

    private Task RunAsync(
        Guid userId, DavCollection list, string clientName, string action, Todo item, Func<Task> work, CancellationToken ct) =>
        recorder.RunAsync(new Change(userId, list.DavAccountId, clientName, action, list.Name, item.Summary ?? ""),
            _options.MaxChangesPerHour, work, ct);

    private async Task<(DavCollection List, DavResource Resource, Calendar Content, Todo Item)> LoadAsync(
        Guid userId, ItemId id, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(id);
        var list = await reader.WritableAsync(userId, id.CalendarId, ct);
        var resource = await client.GetAsync(list, id.Name, ct) ?? throw new RuleException("This task no longer exists.");
        if (CalendarContent.TryParse(resource.Content) is not { Todos.Count: 1 } content)
        {
            throw new RuleException("This is not a task that can be changed here.");
        }

        var item = content.Todos.Single();
        return item.Attendees.Count == 0 ? (list, resource, content, item)
            : throw new RuleException("This task is shared with participants. Only the user can change it, because they may get a message about it.");
    }

    private void Apply(Calendar content, Todo item, TaskInput input, DateTimeZone zone)
    {
        if (input.Title is not null)
        {
            item.Summary = CalendarWriter.Title(input.Title);
        }

        if (input.Description is not null)
        {
            item.Description = CalendarWriter.Description(input.Description);
        }

        if (input.Priority is not null)
        {
            item.Priority = input.Priority.Trim().ToLowerInvariant() switch
            {
                "high" => 1,
                "normal" => 5,
                "low" => 9,
                "" => 0,
                _ => throw new RuleException("Priority is high, normal or low."),
            };
        }

        if (input.Due is not null)
        {
            SetDue(content, item, input.Due, zone);
        }

        if (input.Completed is { } completed)
        {
            item.Status = completed ? TodoStatus.Completed : TodoStatus.NeedsAction;
            if (completed)
            {
                item.Completed = Now;
                item.PercentComplete = 100;
            }
            else
            {
                item.Properties.Remove("COMPLETED");
                item.Properties.Remove("PERCENT-COMPLETE");
            }
        }

        item.DtStamp = Now;
        item.LastModified = Now;
        item.Sequence++;
    }

    private static void SetDue(Calendar content, Todo item, string text, DateTimeZone zone)
    {
        // The library loses a value that is set after its property was removed, so only remove what stays away.
        item.Properties.Remove("DURATION");
        if (CalendarReader.Clean(text) is not { } value)
        {
            item.Properties.Remove("DUE");
            return;
        }

        var due = CalendarTime.Parse(value, zone, "due");

        // A start must be of the same kind and not after the end. It means little for a task, so the new end wins.
        if (item.Start is { } start && (start.HasTime == due.IsDate || CalendarTime.ToUtc(start, zone) > due.Utc))
        {
            item.Properties.Remove("DTSTART");
        }

        item.Due = due.IsDate
            ? new CalDateTime(DateOnly.FromDateTime(due.Local))
            : CalendarWriter.Time(content, due, zone);
    }

    private static TaskEntry? TryRead(DavResource resource, DavCollection list)
    {
        try
        {
            // Of a repeating task the part without a changed time is the task itself.
            var item = CalendarContent.TryParse(resource.Content)?.Todos.FirstOrDefault(t => t.RecurrenceIdentifier is null);
            return item is null ? null : Describe(item, list, resource.Name);
        }
        catch (Exception ex) when (CalendarContent.IsBadContent(ex))
        {
            return null;
        }
    }

    private static TaskEntry Describe(Todo item, DavCollection list, string name)
    {
        var zone = CalendarTime.Zone(list.Account!.TimeZone);
        return new TaskEntry
        {
            ListId = list.Id,
            ListName = list.Name,
            ResourceName = name,
            Title = item.Summary ?? "",
            Description = item.Description ?? "",
            DueUtc = item.Due is { } due ? CalendarTime.ToUtc(due, zone) : null,
            DueDay = item.Due is { HasTime: false } day ? day.Date : null,
            Priority = item.Priority switch { >= 1 and <= 4 => "high", 5 => "normal", >= 6 and <= 9 => "low", _ => "" },
            IsCompleted = item.Completed is not null || item.Status?.ToUpperInvariant() is "COMPLETED" or "CANCELLED",
            CompletedUtc = item.Completed is { } completed ? CalendarTime.ToUtc(completed, zone) : null,
            Repeats = CalendarContent.Repeats(item),
        };
    }
}
