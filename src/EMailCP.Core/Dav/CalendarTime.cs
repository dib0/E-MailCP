using System.Globalization;
using EMailCP.Core.Mail;
using Ical.Net.DataTypes;
using NodaTime;

namespace EMailCP.Core.Dav;

/// <summary>A time as somebody typed it: a whole day, or a moment.</summary>
public sealed record GivenTime(bool IsDate, DateTime Local, DateTime Utc);

/// <summary>Conversions between calendars, text and UTC. Time zones come from NodaTime, not from the host.</summary>
public static class CalendarTime
{
    private static readonly string[] LocalFormats =
        ["yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF"];

    private static readonly string[] OffsetFormats = LocalFormats.Select(f => f + "K").ToArray();

    /// <exception cref="RuleException">The time zone does not exist.</exception>
    public static DateTimeZone Zone(string id) => DateTimeZoneProviders.Tzdb.GetZoneOrNull(id.Trim())
        ?? throw new RuleException("Unknown time zone. Use an IANA name, for example Europe/Amsterdam.");

    /// <summary>Reads an ISO 8601 date or time. Without an offset it is a local time in <paramref name="zone"/>.</summary>
    public static GivenTime Parse(string text, DateTimeZone zone, string name)
    {
        ArgumentNullException.ThrowIfNull(zone);
        var value = (text ?? "").Trim().Replace(' ', 'T');
        var culture = CultureInfo.InvariantCulture;
        GivenTime? given = null;
        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", culture, DateTimeStyles.None, out var date) && InRange(date.Year))
        {
            given = Day(date, zone);
        }
        else if (DateTime.TryParseExact(value, LocalFormats, culture, DateTimeStyles.None, out var local) && InRange(local.Year))
        {
            given = new GivenTime(false, local, ToUtc(local, zone));
        }
        else if (DateTimeOffset.TryParseExact(value, OffsetFormats, culture, DateTimeStyles.None, out var exact) && InRange(exact.Year))
        {
            given = Moment(exact.UtcDateTime, zone);
        }

        return given ?? throw new RuleException(
            $"{name} is not a valid time. Use 2026-05-31 for a whole day, or 2026-05-31T09:00 for a time.");
    }

    internal static GivenTime Day(DateOnly date, DateTimeZone zone) =>
        new(true, date.ToDateTime(TimeOnly.MinValue), StartOfDay(date, zone));

    internal static GivenTime Moment(DateTime utc, DateTimeZone zone) => new(false, ToLocal(utc, zone), utc);

    public static DateTime StartOfDay(DateOnly date, DateTimeZone zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        return LocalDate.FromDateOnly(date).AtStartOfDayInZone(zone).ToDateTimeUtc();
    }

    /// <summary>A time that does not exist, because the clock goes forward, moves along with the clock.</summary>
    public static DateTime ToUtc(DateTime local, DateTimeZone zone) =>
        LocalDateTime.FromDateTime(DateTime.SpecifyKind(local, DateTimeKind.Unspecified)).InZoneLeniently(zone).ToDateTimeUtc();

    public static DateTime ToLocal(DateTime utc, DateTimeZone zone) =>
        Instant.FromDateTimeUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).InZone(zone).ToDateTimeUnspecified();

    public static string Format(DateTime utc, DateTimeZone zone) =>
        Instant.FromDateTimeUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).InZone(zone).ToDateTimeOffset()
            .ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    /// <param name="zone">For whole days, and for times without a zone.</param>
    internal static DateTime ToUtc(CalDateTime time, DateTimeZone zone) =>
        !time.HasTime ? StartOfDay(time.Date, zone)
        : time.IsFloating ? ToUtc(time.Value, zone)
        : DateTime.SpecifyKind(time.AsUtc, DateTimeKind.Utc);

    /// <summary>Identifies one time of a series by its original start.</summary>
    internal static string Key(CalDateTime time, DateTimeZone zone) => time.HasTime
        ? DavClient.Stamp(ToUtc(time, zone))
        : time.Date.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    // Room to add or subtract a few years without leaving the range of DateTime.
    private static bool InRange(int year) => year is > 1900 and < 2200;
}
