using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using Ical.Net.Evaluation;
using NodaTime;
using Period = Ical.Net.DataTypes.Period;

namespace EMailCP.Core.Dav;

public sealed record Participant(string Name, string Address, string Status);

/// <summary>One event, or one time that a repeating event takes place.</summary>
public sealed record CalendarEntry
{
    public Guid CalendarId { get; init; }
    public string CalendarName { get; init; } = "";

    /// <summary>Name of the resource on the server. Together with the calendar it identifies the event.</summary>
    public string ResourceName { get; init; } = "";

    /// <summary>Which time of a series this is. Null for an event that does not repeat.</summary>
    public string? Occurrence { get; init; }

    public string Title { get; init; } = "";
    public DateTime StartUtc { get; init; }
    public DateTime EndUtc { get; init; }

    /// <summary>For whole days: the first and the last day. Otherwise null.</summary>
    public (DateOnly First, DateOnly Last)? Days { get; init; }
    public string? TimeZone { get; init; }
    public string Location { get; init; } = "";
    public string Description { get; init; } = "";
    public string Status { get; init; } = "";
    public string? Recurrence { get; init; }

    /// <summary>The time is not available for something else.</summary>
    public bool IsBusy { get; init; }
    public Participant? Organizer { get; init; }
    public IReadOnlyList<Participant> Attendees { get; init; } = [];
}

/// <summary>Reads iCalendar text (RFC 5545). It comes from strangers, so every event is allowed to be broken.</summary>
internal static class CalendarContent
{
    // Nobody plans more often than this. Without a limit, one hostile event could keep the server busy for hours.
    private const int MaxTimesPerDay = 96;

    private static readonly EvaluationOptions Limits = new() { MaxUnmatchedIncrementsLimit = 10_000 };

    public static Calendar? TryParse(string text)
    {
        try
        {
            return Calendar.Load(text);
        }
        catch (Exception ex) when (IsBadContent(ex))
        {
            return null;
        }
    }

    /// <summary>Every event that touches the period, with repeating events written out.</summary>
    public static (List<CalendarEntry> Entries, int Unreadable) Expand(
        Calendar calendar, DateTime fromUtc, DateTime toUtc, DateTimeZone zone, int max)
    {
        var entries = new List<CalendarEntry>();
        var unreadable = 0;
        foreach (var series in calendar.Events.GroupBy(e => e.Uid))
        {
            var changed = new HashSet<string>();
            foreach (var item in series.OrderBy(e => e.RecurrenceIdentifier is null ? 1 : 0))
            {
                try
                {
                    if (item.RecurrenceIdentifier is { } original)
                    {
                        var key = CalendarTime.Key(original.StartTime, zone);
                        changed.Add(key);
                        Add(Describe(item, item.Start!, End(item), key, zone));
                        continue;
                    }

                    if (!IsReasonable(item))
                    {
                        unreadable++;
                        continue;
                    }

                    var repeats = Repeats(item);
                    var length = CalendarTime.ToUtc(End(item), zone) - CalendarTime.ToUtc(item.Start!, zone);
                    var from = new CalDateTime(fromUtc - length - TimeSpan.FromDays(1), "UTC", true);
                    foreach (var time in item.GetOccurrences(from, Limits))
                    {
                        var start = time.Period.StartTime;
                        if (CalendarTime.ToUtc(start, zone) >= toUtc || entries.Count >= max)
                        {
                            break;
                        }

                        var key = repeats ? CalendarTime.Key(start, zone) : null;
                        if (key is null || !changed.Contains(key))
                        {
                            Add(Describe(item, start, time.Period.EffectiveEndTime ?? start, key, zone));
                        }
                    }
                }
                catch (Exception ex) when (IsBadContent(ex))
                {
                    unreadable++;
                }
            }
        }

        return (entries, unreadable);

        void Add(CalendarEntry entry)
        {
            var touches = entry.StartUtc < toUtc
                && (entry.EndUtc > fromUtc || (entry.EndUtc == entry.StartUtc && entry.StartUtc >= fromUtc));
            if (touches && entries.Count < max)
            {
                entries.Add(entry);
            }
        }
    }

    /// <summary>The event itself, or one time of the series. Null when that does not exist or cannot be read.</summary>
    public static CalendarEntry? Find(Calendar calendar, string? occurrence, DateTimeZone zone)
    {
        try
        {
            var main = calendar.Events.FirstOrDefault(e => e.RecurrenceIdentifier is null);
            if (occurrence is null)
            {
                var first = main ?? calendar.Events.FirstOrDefault();
                return first is null ? null : Describe(first, zone);
            }

            var changed = calendar.Events.FirstOrDefault(e =>
                e.RecurrenceIdentifier is { } original && CalendarTime.Key(original.StartTime, zone) == occurrence);
            if (changed is not null)
            {
                return Describe(changed, changed.Start!, End(changed), occurrence, zone);
            }

            var time = main is null ? null : FindTime(main, occurrence, zone);
            return time is null ? null : Describe(main!, time.StartTime, time.EffectiveEndTime ?? time.StartTime, occurrence, zone);
        }
        catch (Exception ex) when (IsBadContent(ex))
        {
            return null;
        }
    }

    /// <summary>The planned time of a series that starts at <paramref name="occurrence"/>, when there is one.</summary>
    public static Period? FindTime(CalendarEvent main, string occurrence, DateTimeZone zone)
    {
        if (!IsReasonable(main) || !Repeats(main))
        {
            return null;
        }

        // The keys sort like times, so there is no need to look further than the one that was asked for.
        return main.GetOccurrences(null, Limits).Select(o => o.Period)
            .TakeWhile(p => string.CompareOrdinal(CalendarTime.Key(p.StartTime, zone), occurrence) <= 0)
            .FirstOrDefault(p => CalendarTime.Key(p.StartTime, zone) == occurrence);
    }

    public static bool Repeats(RecurringComponent item) =>
        item.RecurrenceRule is not null || item.RecurrenceDates.GetAllDates().Any() || item.RecurrenceDates.GetAllPeriods().Any();

    /// <summary>False for rules that would produce an extreme number of times.</summary>
    public static bool IsReasonable(RecurringComponent item) =>
        item.Start is not null && (item.RecurrenceRule is not { } rule || IsReasonable(rule));

    public static bool IsReasonable(RecurrenceRule rule)
    {
        if (rule.Frequency is FrequencyType.Secondly or FrequencyType.Minutely)
        {
            return false;
        }

        var hours = rule.Frequency == FrequencyType.Hourly ? 24 : Math.Max(1, rule.ByHour.Count);
        return (long)hours * Math.Max(1, rule.ByMinute.Count) * Math.Max(1, rule.BySecond.Count) <= MaxTimesPerDay;
    }

    /// <summary>
    /// The library throws many kinds of exceptions for broken content. None of them may stop the rest of a calendar.
    /// </summary>
    public static bool IsBadContent(Exception exception) =>
        exception is not (OutOfMemoryException or OperationCanceledException);

    private static CalDateTime End(CalendarEvent item) => item.End
        ?? (item.Duration is { } duration ? item.Start!.Add(duration)
        : item.Start!.HasTime ? item.Start : item.Start.AddDays(1));

    public static CalendarEntry Describe(CalendarEvent item, DateTimeZone zone) =>
        Describe(item, item.Start!, End(item), null, zone);

    private static CalendarEntry Describe(
        CalendarEvent item, CalDateTime start, CalDateTime end, string? occurrence, DateTimeZone zone)
    {
        var (startUtc, endUtc) = (CalendarTime.ToUtc(start, zone), CalendarTime.ToUtc(end, zone));
        (DateOnly, DateOnly)? days = null;
        if (!start.HasTime)
        {
            // In the file the end is the day after the last one, which confuses people and models alike.
            var last = end.Date > start.Date ? end.Date.AddDays(-1) : start.Date;
            days = (start.Date, last);
            endUtc = CalendarTime.StartOfDay(last.AddDays(1), zone);
        }

        var status = item.Status?.ToLowerInvariant() ?? "";
        return new CalendarEntry
        {
            Occurrence = occurrence,
            Title = item.Summary ?? "",
            StartUtc = startUtc,
            EndUtc = endUtc < startUtc ? startUtc : endUtc,
            Days = days,
            TimeZone = start.TzId,
            Location = item.Location ?? "",
            Description = item.Description ?? "",
            Status = status,
            Recurrence = item.RecurrenceRule?.ToString(),
            IsBusy = status != "cancelled" && !string.Equals(item.Transparency, "TRANSPARENT", StringComparison.OrdinalIgnoreCase),
            Organizer = item.Organizer is { } organizer
                ? new Participant(organizer.CommonName ?? "", Address(organizer.Value), "") : null,
            Attendees = item.Attendees.Select(a => new Participant(
                a.CommonName ?? "", Address(a.Value), (a.ParticipationStatus ?? "NEEDS-ACTION").ToLowerInvariant())).ToList(),
        };
    }

    internal static string Address(Uri? uri) =>
        uri is null ? ""
        : uri.Scheme == Uri.UriSchemeMailto ? Uri.UnescapeDataString(uri.OriginalString["mailto:".Length..])
        : uri.OriginalString;
}
