using EMailCP.Core.Data;
using EMailCP.Core.Mail;
using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;

namespace EMailCP.Core.Dav;

/// <summary>The participants of events.</summary>
internal static class CalendarPeople
{
    private const string NoAnswer = "NEEDS-ACTION";

    /// <summary>Only plain addresses. Anything else could change the meaning of the line it is written in.</summary>
    public static bool IsAddress(string? text) =>
        text is { Length: <= 254 } && MailSender.ParseAddress(text)?.Address == text
        && text.All(c => char.IsAsciiLetterOrDigit(c) || "@.!#$&'*+-/=^_`{|}~".Contains(c, StringComparison.Ordinal));

    public static bool IsUser(Uri? person, DavAccount account) =>
        account.EmailAddress.Length > 0
        && CalendarContent.Address(person).Equals(account.EmailAddress, StringComparison.OrdinalIgnoreCase);

    /// <summary>Everyone but the user.</summary>
    public static IReadOnlyList<string> In(Calendar content, DavAccount account) =>
        content.Events.SelectMany(e => e.Attendees).Where(a => !IsUser(a.Value, account))
            .Select(a => CalendarContent.Address(a.Value)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Replaces the list, but keeps the answers of people who stay.</summary>
    public static void Set(CalendarEvent item, IReadOnlyList<string>? addresses, DavAccount account)
    {
        if (addresses is null)
        {
            return;
        }

        var wanted = addresses.Select(a => (a ?? "").Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (wanted.Exists(a => !IsAddress(a)))
        {
            throw new RuleException("One of the participants is not a valid e-mail address. Give only the address, without a name.");
        }

        wanted.RemoveAll(a => a.Equals(account.EmailAddress, StringComparison.OrdinalIgnoreCase));
        var known = item.Attendees.ToList();
        item.Attendees.Clear();
        item.Organizer = null;
        if (wanted.Count == 0)
        {
            return;
        }

        item.Organizer = new Organizer("mailto:" + account.EmailAddress);
        foreach (var address in wanted)
        {
            item.Attendees.Add(known.Find(a => CalendarContent.Address(a.Value).Equals(address, StringComparison.OrdinalIgnoreCase))
                ?? new Attendee("mailto:" + address) { Role = "REQ-PARTICIPANT", ParticipationStatus = NoAnswer, Rsvp = true });
        }
    }

    /// <summary>Someone who accepted another time did not accept this one.</summary>
    public static void AskAgain(CalendarEvent item, DavAccount account)
    {
        foreach (var person in item.Attendees.Where(a => !IsUser(a.Value, account)))
        {
            person.ParticipationStatus = NoAnswer;
        }
    }
}
