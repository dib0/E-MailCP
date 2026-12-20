using EMailCP.Core.Data;
using EMailCP.Core.Mail;
using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using Ical.Net.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NodaTime;

namespace EMailCP.Core.Dav;

/// <summary>What to store. Null means: not given, so a change leaves it as it is.</summary>
public sealed record EventInput
{
    public string? Title { get; init; }

    /// <summary>ISO 8601. A date without a time makes it a whole-day event.</summary>
    public string? Start { get; init; }

    /// <summary>ISO 8601. For whole days this is the last day.</summary>
    public string? End { get; init; }
    public string? TimeZone { get; init; }
    public string? Location { get; init; }
    public string? Description { get; init; }

    /// <summary>An iCalendar rule such as FREQ=WEEKLY;BYDAY=MO, or "none" to stop repeating.</summary>
    public string? Recurrence { get; init; }
}

/// <summary>
/// Changes events for AI clients. All rules are enforced here, whatever the caller claims. An event is always read
/// first and changed in place, so details this program does not know are kept.
/// </summary>
public sealed class CalendarWriter(
    AppDbContext db, CalendarReader reader, DavClient client, ChangeRecorder recorder, IOptions<DavOptions> options, TimeProvider time)
{
    private const int MaxLine = 500;
    private const int MaxDescription = 20_000;
    private const string NoRepeat = "none";

    private readonly DavOptions _options = options.Value;

    private sealed record Loaded(DavCollection Calendar, DavResource Resource, Calendar Content, DateTimeZone Zone);

    /// <summary>True when the user allows changes in at least one calendar.</summary>
    public Task<bool> AnyAsync(Guid userId, CancellationToken ct) => db.DavCollections.AnyAsync(c =>
        c.ReadEnabled && c.WriteEnabled && c.Account!.IsEnabled && c.Account.UserId == userId, ct);

    /// <exception cref="RuleException">The request is refused or the calendar server did not accept it.</exception>
    public async Task<CalendarEntry> CreateAsync(
        Guid userId, Guid calendarId, EventInput input, string clientName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        var calendar = await WritableAsync(userId, calendarId, ct);
        var zone = CalendarTime.Zone(input.TimeZone ?? calendar.Account!.TimeZone);
        if (CalendarReader.Clean(input.Title) is null || CalendarReader.Clean(input.Start) is null)
        {
            throw new RuleException("Give the event a title and a start.");
        }

        var content = new Calendar { ProductId = "-//E-MailCP//EN" };
        var item = new CalendarEvent { Uid = Guid.NewGuid().ToString(), Created = new CalDateTime(Now, CalDateTime.UtcTzId, true) };
        content.Events.Add(item);
        SetTexts(item, input);
        var start = CalendarTime.Parse(input.Start!, zone, "start");
        SetTimes(content, item, start, EndFor(start, input.End, zone), zone);
        SetRecurrence(item, input.Recurrence);
        Touch(item);

        var name = item.Uid + ".ics";
        await recorder.RunAsync(
            new Change(userId, calendar.DavAccountId, clientName, "Event created", calendar.Name, item.Summary!),
            _options.MaxChangesPerHour, () => client.PutAsync(calendar, name, Serialize(content), null, ct), ct);
        return Result(content, null, calendar, name);
    }

    /// <param name="occurrence">Only this time of a repeating event, or null for the event as a whole.</param>
    /// <exception cref="RuleException">The request is refused or the calendar server did not accept it.</exception>
    public async Task<CalendarEntry> UpdateAsync(
        Guid userId, ItemId id, string? occurrence, EventInput input, string clientName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        occurrence = CalendarReader.Clean(occurrence);
        var loaded = await LoadAsync(userId, id, ct);
        var main = Main(loaded.Content);
        var item = occurrence is null ? main : Changeable(loaded, main, occurrence);
        if (occurrence is not null && input.Recurrence is not null)
        {
            throw new RuleException("One time of a series cannot repeat by itself. Leave out the occurrence to change the series.");
        }

        SetTexts(item, input);
        if (input.Start is not null || input.End is not null)
        {
            Move(loaded, item, input);
        }

        if (input.Recurrence is not null)
        {
            EnsureNoExceptions(loaded.Content, item);
            SetRecurrence(item, input.Recurrence);
        }

        Touch(item);
        await SaveAsync(loaded, userId, clientName, "Event changed", item.Summary ?? "", ct);
        return Result(loaded.Content, occurrence, loaded.Calendar, id.Name);
    }

    /// <param name="occurrence">Only this time of a repeating event, or null for the event as a whole.</param>
    /// <returns>The title of what was deleted.</returns>
    /// <exception cref="RuleException">The request is refused or the calendar server did not accept it.</exception>
    public async Task<string> DeleteAsync(Guid userId, ItemId id, string? occurrence, string clientName, CancellationToken ct)
    {
        occurrence = CalendarReader.Clean(occurrence);
        var loaded = await LoadAsync(userId, id, ct);
        var main = Main(loaded.Content);
        var title = main.Summary ?? "";
        if (occurrence is null)
        {
            await recorder.RunAsync(
                new Change(userId, loaded.Calendar.DavAccountId, clientName, "Event deleted", loaded.Calendar.Name, title),
                _options.MaxChangesPerHour, () => client.DeleteAsync(loaded.Calendar, loaded.Resource, ct), ct);
            return title;
        }

        // A time is removed from a series by naming it as an exception.
        var item = Changeable(loaded, main, occurrence);
        main.ExceptionDates.Add(item.RecurrenceIdentifier!.StartTime);
        Remove(loaded.Content, item);
        Touch(main);
        await SaveAsync(loaded, userId, clientName, "One time of an event deleted", title, ct);
        return title;
    }

    private DateTime Now
    {
        get
        {
            var now = time.GetUtcNow().UtcDateTime;
            return now.AddTicks(-(now.Ticks % TimeSpan.TicksPerSecond));
        }
    }

    private async Task<DavCollection> WritableAsync(Guid userId, Guid calendarId, CancellationToken ct)
    {
        var calendar = await reader.CalendarAsync(userId, calendarId, ct);
        return calendar.WriteEnabled ? calendar
            : throw new RuleException("Changes are turned off for this calendar. The user can turn them on in the portal.");
    }

    private async Task<Loaded> LoadAsync(Guid userId, ItemId id, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(id);
        var calendar = await WritableAsync(userId, id.CalendarId, ct);
        var resource = await client.GetAsync(calendar, id.Name, ct) ?? throw new RuleException("This event no longer exists.");
        if (CalendarContent.TryParse(resource.Content) is not { } content
            || content.Events.Any(e => e.Start is null || !CalendarContent.IsReasonable(e)))
        {
            throw new RuleException("This event cannot be read completely, so it cannot be changed safely.");
        }

        // The server of the calendar may send mail to everyone in the list when such an event changes.
        if (content.Events.Any(e => e.Attendees.Count > 0))
        {
            throw new RuleException("This event has participants. Only the user can change it, because they may get a message about it.");
        }

        return new Loaded(calendar, resource, content, CalendarTime.Zone(calendar.Account!.TimeZone));
    }

    private static CalendarEvent Main(Calendar content) =>
        content.Events.FirstOrDefault(e => e.RecurrenceIdentifier is null)
            ?? throw new RuleException("Only a part of this event is in the calendar, so it cannot be changed.");

    /// <summary>The component for one time of a series. It is added when that time was never changed before.</summary>
    private static CalendarEvent Changeable(Loaded loaded, CalendarEvent main, string occurrence)
    {
        var existing = loaded.Content.Events.FirstOrDefault(e => e.RecurrenceIdentifier is { } original
            && CalendarTime.Key(original.StartTime, loaded.Zone) == occurrence);
        if (existing is not null)
        {
            return existing;
        }

        var planned = CalendarContent.FindTime(main, occurrence, loaded.Zone)
            ?? throw new RuleException("This event does not take place at that time. Use occurrence from search_events.");
        var item = main.Copy<CalendarEvent>()!;
        foreach (var name in new[] { "RRULE", "RDATE", "EXDATE", "EXRULE" })
        {
            item.Properties.Remove(name);
        }

        item.RecurrenceIdentifier = new RecurrenceIdentifier(planned.StartTime);
        item.Properties.Remove("DURATION");
        item.Start = planned.StartTime;
        item.End = planned.EffectiveEndTime ?? planned.StartTime;
        loaded.Content.Events.Add(item);
        return item;
    }

    /// <summary>The library compares events by their UID, which all parts of a series share. So not with its own Remove.</summary>
    private static void Remove(Calendar content, CalendarEvent item)
    {
        var others = content.Events.Where(e => !ReferenceEquals(e, item)).ToList();
        content.Events.Clear();
        others.ForEach(content.Events.Add);
    }

    private static void Move(Loaded loaded, CalendarEvent item, EventInput input)
    {
        // Times are given in the zone of the user. The event keeps its own zone, unless the caller names another.
        var given = CalendarTime.Zone(input.TimeZone ?? loaded.Zone.Id);
        var stored = input.TimeZone is null && item.Start!.TzId is { } own
            ? DateTimeZoneProviders.Tzdb.GetZoneOrNull(own) ?? given : given;
        var old = CalendarContent.Describe(item, loaded.Zone);
        var start = input.Start is null ? Existing(old, given) : CalendarTime.Parse(input.Start, given, "start");
        GivenTime end;
        if (input.End is not null)
        {
            end = EndFor(start, input.End, given);
        }
        else if (start.IsDate == old.Days is not null)
        {
            // Moved to another moment, with the same length.
            end = old.Days is { } days
                ? CalendarTime.Day(DateOnly.FromDateTime(start.Local).AddDays(days.Last.DayNumber - days.First.DayNumber), given)
                : CalendarTime.Moment(start.Utc + (old.EndUtc - old.StartUtc), given);
        }
        else
        {
            end = EndFor(start, null, given);
        }

        if (CalendarContent.Repeats(item) && (start.Utc != old.StartUtc || start.IsDate != old.Days is not null))
        {
            EnsureNoExceptions(loaded.Content, item);
            var days = item.RecurrenceRule is { } rule
                && rule.ByDay.Count + rule.ByMonthDay.Count + rule.ByYearDay.Count + rule.ByMonth.Count + rule.ByWeekNo.Count > 0;
            var sameDay = CalendarTime.ToLocal(start.Utc, stored).Date == CalendarTime.ToLocal(old.StartUtc, stored).Date;
            if (days && !sameDay && input.Recurrence is null)
            {
                throw new RuleException("This series repeats on fixed days. Also give the new recurrence when it moves to another day.");
            }
        }

        SetTimes(loaded.Content, item, start, end, stored);
    }

    private static GivenTime Existing(CalendarEntry old, DateTimeZone zone) =>
        old.Days is { } days ? CalendarTime.Day(days.First, zone) : CalendarTime.Moment(old.StartUtc, zone);

    /// <summary>Without an end, an event lasts an hour or a day.</summary>
    private static GivenTime EndFor(GivenTime start, string? text, DateTimeZone zone)
    {
        var end = !string.IsNullOrWhiteSpace(text) ? CalendarTime.Parse(text, zone, "end")
            : start.IsDate ? start : CalendarTime.Moment(start.Utc.AddHours(1), zone);
        if (end.IsDate != start.IsDate)
        {
            throw new RuleException("Give start and end both as a date, or both with a time.");
        }

        return end.Utc > start.Utc || (end.IsDate && end.Utc == start.Utc) ? end
            : throw new RuleException("The event must end after it starts.");
    }

    private static void SetTimes(Calendar content, CalendarEvent item, GivenTime start, GivenTime end, DateTimeZone zone)
    {
        item.Properties.Remove("DURATION");
        if (start.IsDate)
        {
            item.Start = new CalDateTime(DateOnly.FromDateTime(start.Local));
            item.End = new CalDateTime(DateOnly.FromDateTime(end.Local).AddDays(1));
            return;
        }

        item.Start = new CalDateTime(CalendarTime.ToLocal(start.Utc, zone), zone.Id, true);
        item.End = new CalDateTime(CalendarTime.ToLocal(end.Utc, zone), zone.Id, true);
        if (zone.Id != CalDateTime.UtcTzId && content.TimeZones.All(z => z.TzId != zone.Id))
        {
            content.AddTimeZone(zone.Id, new DateTime(start.Local.Year, 1, 1, 0, 0, 0, DateTimeKind.Unspecified), false);
        }
    }

    private static void SetTexts(CalendarEvent item, EventInput input)
    {
        if (input.Title is not null)
        {
            item.Summary = Text(input.Title.ReplaceLineEndings(" "), MaxLine, "title")
                ?? throw new RuleException("The title cannot be empty.");
        }

        if (input.Location is not null)
        {
            item.Location = Text(input.Location.ReplaceLineEndings(" "), MaxLine, "location");
        }

        if (input.Description is not null)
        {
            item.Description = Text(input.Description.ReplaceLineEndings("\n"), MaxDescription, "description");
        }
    }

    private static string? Text(string value, int max, string name)
    {
        var clean = new string(value.Where(c => c is '\n' or '\t' || !char.IsControl(c)).ToArray()).Trim();
        return clean.Length > max ? throw new RuleException($"The {name} can have at most {max} characters.")
            : clean.Length == 0 ? null : clean;
    }

    private static void SetRecurrence(CalendarEvent item, string? text)
    {
        if (CalendarReader.Clean(text) is not { } value)
        {
            return;
        }

        if (value.Equals(NoRepeat, StringComparison.OrdinalIgnoreCase))
        {
            item.RecurrenceRule = null;
            return;
        }

        RecurrenceRule rule;
        try
        {
            rule = new RecurrenceRule(value.StartsWith("RRULE:", StringComparison.OrdinalIgnoreCase) ? value[6..] : value);
        }
        catch (Exception ex) when (CalendarContent.IsBadContent(ex))
        {
            throw new RuleException("The recurrence is not valid. Use an iCalendar rule, for example FREQ=WEEKLY;BYDAY=MO;COUNT=10.");
        }

        item.RecurrenceRule = CalendarContent.IsReasonable(rule) ? rule
            : throw new RuleException("This event would repeat too often.");
    }

    /// <summary>Exceptions are tied to the planned times. Moving those would silently bring deleted times back.</summary>
    private static void EnsureNoExceptions(Calendar content, CalendarEvent item)
    {
        if (item.ExceptionDates.GetAllDates().Any() || content.Events.Count > 1)
        {
            throw new RuleException("Some times of this series were changed or deleted, so its times and recurrence cannot be changed. "
                + "Change single times, or let the user do this.");
        }
    }

    private void Touch(CalendarEvent item)
    {
        var now = new CalDateTime(Now, CalDateTime.UtcTzId, true);
        item.DtStamp = now;
        item.LastModified = now;
        item.Sequence++;
    }

    private Task SaveAsync(Loaded loaded, Guid userId, string clientName, string action, string title, CancellationToken ct) =>
        recorder.RunAsync(
            new Change(userId, loaded.Calendar.DavAccountId, clientName, action, loaded.Calendar.Name, title),
            _options.MaxChangesPerHour,
            () => client.PutAsync(loaded.Calendar, loaded.Resource.Name, Serialize(loaded.Content), loaded.Resource, ct), ct);

    private static string Serialize(Calendar content) => new CalendarSerializer().SerializeToString(content)
        ?? throw new RuleException("The event could not be written.");

    private static CalendarEntry Result(Calendar content, string? occurrence, DavCollection calendar, string name) =>
        CalendarContent.Find(content, occurrence, CalendarTime.Zone(calendar.Account!.TimeZone))! with
        {
            CalendarId = calendar.Id,
            CalendarName = calendar.Name,
            ResourceName = name,
        };
}
