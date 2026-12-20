using System.ComponentModel.DataAnnotations;
using EMailCP.Core.Data;
using EMailCP.Core.Mail;
using EMailCP.Core.Security;
using EMailCP.Core.SignIn;
using Microsoft.EntityFrameworkCore;

namespace EMailCP.Core.Dav;

/// <summary>Manages calendar accounts. Every method takes the owner, so one user can never reach another user's data.</summary>
public sealed class DavAccountService(AppDbContext db, ISecretProtector protector, DavClient client)
{
    public const int MaxAccountsPerUser = 20;
    private const string Gone = "This account no longer exists.";

    public async Task<IReadOnlyList<DavAccount>> ListAsync(Guid userId, CancellationToken ct) =>
        await db.DavAccounts.AsNoTracking().Include(a => a.Collections).Include(a => a.Login).Where(a => a.UserId == userId)
            .OrderBy(a => a.DisplayName).ThenBy(a => a.Id).ToListAsync(ct);

    public Task<DavAccount?> FindAsync(Guid userId, Guid accountId, CancellationToken ct) =>
        Owned(userId, accountId).AsNoTracking().FirstOrDefaultAsync(ct);

    public async Task<bool> DeleteAsync(Guid userId, Guid accountId, CancellationToken ct)
    {
        var deleted = await db.DavAccounts.Where(a => a.Id == accountId && a.UserId == userId).ExecuteDeleteAsync(ct) > 0;
        await AccessTokens.RemoveUnusedAsync(db, ct);
        return deleted;
    }

    /// <summary>Adds the account that belongs to a sign-in. When it is there already, its list of calendars is updated.</summary>
    /// <exception cref="RuleException">There are too many accounts, or the calendars cannot be read.</exception>
    internal async Task<Guid> AddSignedInAsync(ExternalLogin login, ProviderOptions provider, CancellationToken ct)
    {
        var account = await db.DavAccounts.Include(a => a.Collections).FirstOrDefaultAsync(a => a.LoginId == login.Id, ct);
        var isFirst = account is null;
        if (account is null)
        {
            if (await db.DavAccounts.CountAsync(a => a.UserId == login.UserId, ct) >= MaxAccountsPerUser)
            {
                throw new RuleException($"You can add at most {MaxAccountsPerUser} calendar accounts.");
            }

            account = new DavAccount
            {
                Id = Guid.NewGuid(),
                UserId = login.UserId,
                LoginId = login.Id,
                DisplayName = provider.Name,
                ServerUrl = provider.CalendarUrl.Replace("{email}", Uri.EscapeDataString(login.EmailAddress), StringComparison.Ordinal),
                ContactsUrl = provider.ContactsUrl.Length > 0 ? provider.ContactsUrl : null,
                Username = login.EmailAddress,
                EmailAddress = login.EmailAddress,
            };
            db.DavAccounts.Add(account);
        }

        return await ConnectAndSaveAsync(account, reconnect: true, isFirst, ct) is { } error ? throw new RuleException(error) : account.Id;
    }

    /// <summary>
    /// Adds an account, or updates it when <paramref name="accountId"/> is given. New connection settings are tried
    /// first, and nothing is saved when they do not work. No errors means it was saved.
    /// </summary>
    public async Task<(Guid? Id, IReadOnlyList<FieldError> Errors)> SaveAsync(
        Guid userId, Guid? accountId, DavAccountInput input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (accountId is { } known && await Owned(userId, known).AsNoTracking().FirstOrDefaultAsync(a => a.LoginId != null, ct) is { } signedIn)
        {
            // The tokens are only meant for the servers of the provider, so those cannot be changed.
            (input.ServerUrl, input.ContactsUrl, input.Username, input.Password) =
                (signedIn.ServerUrl, signedIn.ContactsUrl, signedIn.Username, null);
        }

        var results = new List<ValidationResult>();
        if (!Validator.TryValidateObject(input, new ValidationContext(input), results, validateAllProperties: true))
        {
            return (null, results.Select(r =>
                new FieldError(r.MemberNames.FirstOrDefault() ?? "", r.ErrorMessage ?? "Invalid value.")).ToList());
        }

        DavAccount account;
        if (accountId is { } id)
        {
            var existing = await Owned(userId, id).FirstOrDefaultAsync(ct);
            if (existing is null)
            {
                return Fail("", Gone);
            }

            account = existing;
        }
        else
        {
            if (await db.DavAccounts.CountAsync(a => a.UserId == userId, ct) >= MaxAccountsPerUser)
            {
                return Fail("", $"You can add at most {MaxAccountsPerUser} calendar accounts.");
            }

            account = new DavAccount { Id = Guid.NewGuid(), UserId = userId };
        }

        // Like for mail: a stored password never follows to another server.
        _ = DavAccountInput.TryParseServer(input.ServerUrl, out var server);
        var contacts = DavAccountInput.TryParseServer(input.ContactsUrl, out var other) ? other.AbsoluteUri : null;
        var moved = server.AbsoluteUri != account.ServerUrl || (contacts is not null && contacts != account.ContactsUrl);
        var username = input.Username.Trim();
        var hasPassword = !string.IsNullOrEmpty(input.Password);
        if (!hasPassword && moved)
        {
            return Fail(nameof(input.Password), accountId is null
                ? "Enter the password."
                : "Enter the password again, because the server address changed.");
        }

        var reconnect = moved || contacts != account.ContactsUrl || hasPassword || username != account.Username;
        account.DisplayName = input.DisplayName.Trim();
        account.ServerUrl = server.AbsoluteUri;
        account.ContactsUrl = contacts;
        account.Username = username;
        account.TimeZone = input.TimeZone;
        account.InvitationsEnabled = input.InvitationsEnabled;
        account.EmailAddress = (input.EmailAddress ?? "").Trim();
        account.IsEnabled = input.IsEnabled;
        if (hasPassword)
        {
            account.PasswordProtected = protector.Protect(input.Password!);
        }

        // Unknown ids are ignored: the calendar was removed meanwhile, or belongs to another account.
        foreach (var collection in account.Collections)
        {
            if (input.Collections.FirstOrDefault(c => c.Id == collection.Id) is { } wanted)
            {
                collection.WriteEnabled = wanted.WriteEnabled && !collection.HasContacts;
                collection.ReadEnabled = wanted.ReadEnabled || collection.WriteEnabled;
            }
        }

        if (accountId is null)
        {
            db.DavAccounts.Add(account);
        }

        var error = await ConnectAndSaveAsync(account, reconnect, isFirst: accountId is null, ct);
        return error is null ? (account.Id, []) : Fail("", error);
    }

    /// <summary>Looks for new, renamed and removed calendars. Returns a message when that fails.</summary>
    public async Task<string?> RefreshAsync(Guid userId, Guid accountId, CancellationToken ct)
    {
        var account = await Owned(userId, accountId).FirstOrDefaultAsync(ct);
        return account is null ? Gone : await ConnectAndSaveAsync(account, reconnect: true, isFirst: false, ct);
    }

    private IQueryable<DavAccount> Owned(Guid userId, Guid accountId) =>
        db.DavAccounts.Include(a => a.Collections).Include(a => a.Login).Where(a => a.Id == accountId && a.UserId == userId);

    private async Task<string?> ConnectAndSaveAsync(DavAccount account, bool reconnect, bool isFirst, CancellationToken ct)
    {
        try
        {
            if (reconnect)
            {
                var calendars = await client.FindCalendarsAsync(account, ct);
                Merge(account, calendars, await client.FindAddressBooksAsync(account, ct), isFirst);
            }

            await db.SaveChangesAsync(ct);
            return null;
        }
        catch (RuleException ex)
        {
            return ex.Message;
        }
        finally
        {
            // After a failure, a later save in the same request must not store half of the changes.
            db.ChangeTracker.Clear();
        }
    }

    /// <param name="books">Null when it is unknown which there are; then nothing changes.</param>
    private void Merge(DavAccount account, IReadOnlyList<FoundCollection> calendars, IReadOnlyList<FoundCollection>? books, bool isFirst)
    {
        var known = account.Collections.ToDictionary(c => c.Url);
        var found = calendars.Concat(books ?? []).DistinctBy(c => c.Url).ToList();
        db.DavCollections.RemoveRange(known.Values.ExceptBy(found.Select(f => f.Url), c => c.Url)
            .Where(c => books is not null || !c.HasContacts));
        foreach (var item in found)
        {
            if (known.TryGetValue(item.Url, out var collection))
            {
                collection.Name = item.Name;
                (collection.HasEvents, collection.HasTasks, collection.HasContacts) = (item.HasEvents, item.HasTasks, item.HasContacts);
                continue;
            }

            // Reading calendars is why somebody adds an account. Contacts, and calendars that appear later, must be
            // turned on by the user.
            db.DavCollections.Add(new DavCollection
            {
                Id = Guid.NewGuid(),
                DavAccountId = account.Id,
                Url = item.Url,
                Name = item.Name,
                HasEvents = item.HasEvents,
                HasTasks = item.HasTasks,
                HasContacts = item.HasContacts,
                ReadEnabled = isFirst && !item.HasContacts,
            });
        }
    }

    private static (Guid?, IReadOnlyList<FieldError>) Fail(string field, string message) =>
        (null, [new FieldError(field, message)]);
}
