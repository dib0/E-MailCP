using EMailCP.Core.Data;
using EMailCP.Core.Mail;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace EMailCP.Core.Dav;

/// <param name="Problems">What is missing from the answer, in words for the user.</param>
public sealed record ContactResult(int Total, IReadOnlyList<Contact> Contacts, IReadOnlyList<string> Problems);

/// <summary>Searches the address books that the user made visible. Nothing is stored, and nothing is ever changed.</summary>
public sealed class ContactReader(AppDbContext db, DavClient client, IOptions<DavOptions> options)
{
    public const int MaxLimit = 100;
    private const int BatchSize = 100;
    private const int MaxTerms = 10;

    private readonly DavOptions _options = options.Value;

    public Task<bool> AnyAsync(Guid userId, CancellationToken ct) => Visible(userId).AnyAsync(ct);

    public async Task<ContactResult> SearchAsync(Guid userId, string? text, int limit, CancellationToken ct)
    {
        var terms = (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Take(MaxTerms).ToList();
        var found = new List<Contact>();
        var problems = new List<string>();
        foreach (var book in await Visible(userId).OrderBy(c => c.Name).ThenBy(c => c.Id).ToListAsync(ct))
        {
            try
            {
                // Not every server can search (Google cannot), and those that can differ in what they find.
                var names = await client.ListNamesAsync(book, ct);
                if (names.Count > _options.MaxContacts)
                {
                    problems.Add($"{book.Name}: only {_options.MaxContacts} of the {names.Count} contacts were searched.");
                }

                foreach (var batch in names.Take(_options.MaxContacts).Chunk(BatchSize))
                {
                    found.AddRange((await client.GetContactsAsync(book, batch, ct))
                        .Select(r => VCard.TryParse(r.Content)).OfType<Contact>()
                        .Where(c => terms.TrueForAll(t => Contains(c, t)))
                        .Select(c => c with { AddressBook = book.Name }));
                }
            }
            catch (RuleException ex)
            {
                problems.Add($"{book.Name}: {ex.Message}");
            }
        }

        return new ContactResult(found.Count, found.OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
            .Take(Math.Clamp(limit, 1, MaxLimit)).ToList(), problems);
    }

    private IQueryable<DavCollection> Visible(Guid userId) => db.DavCollections.AsNoTracking().Include(c => c.Account)
        .Where(c => c.HasContacts && c.ReadEnabled && c.Account!.IsEnabled && c.Account.UserId == userId);

    private static bool Contains(Contact contact, string term) =>
        new[] { contact.Name, contact.Organization, contact.JobTitle, contact.Note }
            .Concat(contact.Emails.Concat(contact.Phones).Concat(contact.Addresses).Select(d => d.Value))
            .Any(v => v.Contains(term, StringComparison.CurrentCultureIgnoreCase));
}
