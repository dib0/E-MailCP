using System.Collections.Concurrent;
using EMailCP.Core.Data;
using EMailCP.Core.Mail;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NodaTime;

namespace EMailCP.Core.Dav;

/// <summary>Points to an event (or another item) on a server. Comes back from AI clients, so it proves nothing.</summary>
public sealed record ItemId(Guid CalendarId, string Name)
{
    public override string ToString() => $"{CalendarId:N}.{Name}";

    /// <exception cref="RuleException">The text is not an id.</exception>
    public static ItemId Parse(string? text)
    {
        var dot = text?.IndexOf('.', StringComparison.Ordinal) ?? -1;
        return dot > 0 && Guid.TryParseExact(text![..dot], "N", out var id) && DavClient.IsSafeName(text[(dot + 1)..])
            ? new ItemId(id, text[(dot + 1)..])
            : throw new RuleException("This is not a valid id. Use an id from a search.");
    }
}

public sealed record EventQuery
{
    public Guid? CalendarId { get; init; }
    public required DateTime FromUtc { get; init; }
    public required DateTime ToUtc { get; init; }
    public string? Text { get; init; }
}

/// <param name="Problems">What is missing from the answer, in words for the user.</param>
public sealed record EventResult(IReadOnlyList<CalendarEntry> Entries, IReadOnlyList<string> Problems);

public sealed record FreeTimeQuery
{
    public required DateTime FromUtc { get; init; }
    public required DateTime ToUtc { get; init; }
    public required TimeSpan Length { get; init; }
    public required DateTimeZone Zone { get; init; }
    public TimeOnly DayStart { get; init; } = new(9, 0);
    public TimeOnly DayEnd { get; init; } = new(17, 0);
    public bool Weekends { get; init; }
}

/// <summary>Read side for AI clients: only calendars of the caller that the user made visible. Nothing is stored.</summary>
public sealed class CalendarReader(AppDbContext db, DavClient client, IOptions<DavOptions> options)
{
    private const int MaxParallel = 4;
    private const int MaxTerms = 10;
    private const int MaxSlots = 100;

    private readonly DavOptions _options = options.Value;

    public async Task<IReadOnlyList<DavCollection>> CalendarsAsync(Guid userId, CancellationToken ct) =>
        await Visible(userId).OrderBy(c => c.Account!.DisplayName).ThenBy(c => c.Name).ThenBy(c => c.Id).ToListAsync(ct);

    /// <summary>True when there is a calendar with at least this in it, that the user made visible.</summary>
    public Task<bool> AnyAsync(Guid userId, CancellationToken ct, bool events = false, bool tasks = false, bool writable = false) =>
        Visible(userId).AnyAsync(c => (!events || c.HasEvents) && (!tasks || c.HasTasks) && (!writable || c.WriteEnabled), ct);

    /// <exception cref="RuleException">The calendar does not exist, or the user did not make it visible.</exception>
    public async Task<DavCollection> CalendarAsync(Guid userId, Guid calendarId, CancellationToken ct) =>
        await Visible(userId).FirstOrDefaultAsync(c => c.Id == calendarId, ct)
            ?? throw new RuleException("Unknown calendar. Use an id from list_calendars.");

    /// <exception cref="RuleException">The calendar does not exist, or the user does not allow changes in it.</exception>
    public async Task<DavCollection> WritableAsync(Guid userId, Guid calendarId, CancellationToken ct)
    {
        var calendar = await CalendarAsync(userId, calendarId, ct);
        return calendar.WriteEnabled ? calendar
            : throw new RuleException("Changes are turned off for this calendar. The user can turn them on in the portal.");
    }

    /// <summary>The zone for times without one: that of the calendar, or of the first calendar.</summary>
    public async Task<DateTimeZone> ZoneAsync(Guid userId, string? wanted, Guid? calendarId, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(wanted))
        {
            return CalendarTime.Zone(wanted);
        }

        var calendars = await CalendarsAsync(userId, ct);
        return CalendarTime.Zone(
            (calendars.FirstOrDefault(c => c.Id == calendarId) ?? calendars.FirstOrDefault())?.Account!.TimeZone ?? "UTC");
    }

    public async Task<EventResult> SearchAsync(Guid userId, EventQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        CheckPeriod(query.FromUtc, query.ToUtc);
        IReadOnlyList<DavCollection> calendars = query.CalendarId is { } id ? [await CalendarAsync(userId, id, ct)] :
            (await CalendarsAsync(userId, ct)).Where(c => c.HasEvents).ToList();
        var entries = new ConcurrentBag<CalendarEntry>();
        var problems = new ConcurrentBag<string>();
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = MaxParallel, CancellationToken = ct };
        await Parallel.ForEachAsync(calendars, parallel, async (calendar, token) =>
        {
            try
            {
                var (found, unreadable) = await ReadAsync(calendar, query.FromUtc, query.ToUtc, token);
                found.ForEach(entries.Add);
                if (unreadable > 0)
                {
                    problems.Add($"{calendar.Name}: {unreadable} event(s) could not be read and are missing.");
                }
            }
            catch (RuleException ex)
            {
                // One broken server must not hide the calendars that do work, but the gap has to be visible.
                problems.Add($"{calendar.Name}: {ex.Message}");
            }
        });

        var terms = (query.Text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Take(MaxTerms).ToList();
        var matches = entries
            .Where(e => terms.TrueForAll(t => Contains(e, t)))
            .OrderBy(e => e.StartUtc).ThenBy(e => e.EndUtc).ThenBy(e => e.Title, StringComparer.Ordinal).ToList();
        if (matches.Count > _options.MaxEvents)
        {
            problems.Add($"Only the first {_options.MaxEvents} events are shown. Ask for a shorter period for the rest.");
        }

        return new EventResult(matches.Take(_options.MaxEvents).ToList(), problems.Order(StringComparer.Ordinal).ToList());
    }

    /// <exception cref="RuleException">The event does not exist or cannot be read.</exception>
    public async Task<CalendarEntry> FindAsync(Guid userId, ItemId id, string? occurrence, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(id);
        var calendar = await CalendarAsync(userId, id.CalendarId, ct);
        var resource = await client.GetAsync(calendar, id.Name, ct)
            ?? throw new RuleException("This event no longer exists.");
        var entry = CalendarContent.TryParse(resource.Content) is { } content
            ? CalendarContent.Find(content, Clean(occurrence), CalendarTime.Zone(calendar.Account!.TimeZone))
            : null;
        return entry is null
            ? throw new RuleException("This event does not exist, or it cannot be read.")
            : entry with { CalendarId = calendar.Id, CalendarName = calendar.Name, ResourceName = id.Name };
    }

    /// <summary>
    /// Gaps of at least the given length within working hours. Refuses to answer when a calendar cannot be read
    /// completely, because then a gap may not be a gap.
    /// </summary>
    public async Task<IReadOnlyList<(DateTime StartUtc, DateTime EndUtc)>> FreeTimeAsync(
        Guid userId, FreeTimeQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Length < TimeSpan.FromMinutes(1) || query.Length > TimeSpan.FromDays(1) || query.DayEnd <= query.DayStart)
        {
            throw new RuleException("Give a length of 1 to 1440 minutes, and a day that starts before it ends.");
        }

        var result = await SearchAsync(userId, new EventQuery { FromUtc = query.FromUtc, ToUtc = query.ToUtc }, ct);
        if (result.Problems.Count > 0)
        {
            throw new RuleException("Free time cannot be determined. " + string.Join(' ', result.Problems));
        }

        // Sorted by start, so one pass over the days is enough.
        var busy = result.Entries.Where(e => e.IsBusy && e.EndUtc > e.StartUtc).ToList();
        var free = new List<(DateTime, DateTime)>();
        var day = DateOnly.FromDateTime(CalendarTime.ToLocal(query.FromUtc, query.Zone));
        for (; free.Count < MaxSlots; day = day.AddDays(1))
        {
            var start = Later(CalendarTime.ToUtc(day.ToDateTime(query.DayStart), query.Zone), query.FromUtc);
            var end = CalendarTime.ToUtc(day.ToDateTime(query.DayEnd), query.Zone);
            if (CalendarTime.StartOfDay(day, query.Zone) >= query.ToUtc)
            {
                break;
            }

            if (!query.Weekends && day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            {
                continue;
            }

            end = end < query.ToUtc ? end : query.ToUtc;
            foreach (var item in busy.Where(e => e.EndUtc > start && e.StartUtc < end))
            {
                AddGap(start, item.StartUtc);
                start = Later(start, item.EndUtc);
            }

            AddGap(start, end);
        }

        return free;

        void AddGap(DateTime from, DateTime to)
        {
            if (to - from >= query.Length && free.Count < MaxSlots)
            {
                free.Add((from, to));
            }
        }
    }

    private async Task<(List<CalendarEntry> Entries, int Unreadable)> ReadAsync(
        DavCollection calendar, DateTime fromUtc, DateTime toUtc, CancellationToken ct)
    {
        var zone = CalendarTime.Zone(calendar.Account!.TimeZone);
        var all = new List<CalendarEntry>();
        var unreadable = 0;
        foreach (var resource in await client.QueryAsync(calendar, "VEVENT", (fromUtc, toUtc), ct))
        {
            ct.ThrowIfCancellationRequested();
            if (CalendarContent.TryParse(resource.Content) is not { } content)
            {
                unreadable++;
                continue;
            }

            // One more than is shown, so the caller can see that there is more.
            var (entries, bad) = CalendarContent.Expand(content, fromUtc, toUtc, zone, _options.MaxEvents + 1);
            unreadable += bad;
            all.AddRange(entries.Select(e => e with
            {
                CalendarId = calendar.Id, CalendarName = calendar.Name, ResourceName = resource.Name,
            }));
        }

        return (all, unreadable);
    }

    private void CheckPeriod(DateTime fromUtc, DateTime toUtc)
    {
        if (toUtc <= fromUtc || toUtc - fromUtc > TimeSpan.FromDays(_options.MaxRangeDays))
        {
            throw new RuleException($"Give an end after the start, and a period of at most {_options.MaxRangeDays} days.");
        }
    }

    private IQueryable<DavCollection> Visible(Guid userId) => db.DavCollections.AsNoTracking().Include(c => c.Account)
        .Where(c => !c.HasContacts && c.ReadEnabled && c.Account!.IsEnabled && c.Account.UserId == userId);

    private static bool Contains(CalendarEntry entry, string term) =>
        new[] { entry.Title, entry.Location, entry.Description }
            .Concat(entry.Attendees.Append(entry.Organizer).OfType<Participant>().SelectMany(p => new[] { p.Name, p.Address }))
            .Any(v => v.Contains(term, StringComparison.CurrentCultureIgnoreCase));

    internal static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static DateTime Later(DateTime a, DateTime b) => a > b ? a : b;
}
