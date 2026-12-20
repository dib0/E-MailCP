using System.ComponentModel.DataAnnotations;
using EMailCP.Core.Data;
using EMailCP.Core.Security;
using EMailCP.Core.SignIn;
using Microsoft.EntityFrameworkCore;

namespace EMailCP.Core.Mail;

/// <summary>Validation error for one field of <see cref="MailAccountInput"/>.</summary>
public sealed record FieldError(string Field, string Message);

/// <summary>Manages mail accounts. Every method takes the owner, so one user can never reach another user's data.</summary>
public sealed class MailAccountService(AppDbContext db, ISecretProtector protector, MailConnector connector, TimeProvider time)
{
    public const int MaxAccountsPerUser = 50;

    public async Task<IReadOnlyList<MailAccount>> ListAsync(Guid userId, CancellationToken ct) =>
        await db.MailAccounts.AsNoTracking().Include(a => a.Login).Where(a => a.UserId == userId)
            .OrderBy(a => a.DisplayName).ThenBy(a => a.Id).ToListAsync(ct);

    public async Task<IReadOnlyDictionary<Guid, int>> MessageCountsAsync(Guid userId, CancellationToken ct) =>
        await db.Messages.Where(m => m.MailAccount!.UserId == userId)
            .GroupBy(m => m.MailAccountId)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Key, g => g.Count, ct);

    public Task<MailAccount?> FindAsync(Guid userId, Guid accountId, CancellationToken ct) =>
        db.MailAccounts.AsNoTracking().Include(a => a.Login).FirstOrDefaultAsync(a => a.Id == accountId && a.UserId == userId, ct);

    /// <summary>Adds an account, or updates it when <paramref name="accountId"/> is given. No errors means it was saved.</summary>
    public async Task<IReadOnlyList<FieldError>> SaveAsync(
        Guid userId, Guid? accountId, MailAccountInput input, CancellationToken ct)
    {
        var (account, errors) = await PrepareAsync(userId, accountId, input, ct);
        if (account is null)
        {
            return errors;
        }

        if (accountId is null)
        {
            db.MailAccounts.Add(account);
            await db.SaveChangesAsync(ct);
            return [];
        }

        var entry = db.Entry(account);
        var otherMailbox = entry.Property(a => a.Protocol).IsModified
            || entry.Property(a => a.IncomingHost).IsModified
            || entry.Property(a => a.IncomingUsername).IsModified;

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.SaveChangesAsync(ct);
        if (otherMailbox)
        {
            await db.Messages.Where(m => m.MailAccountId == account.Id).ExecuteDeleteAsync(ct);
        }

        await transaction.CommitAsync(ct);
        return [];
    }

    /// <summary>Tries to sign in with the given settings, without saving them.</summary>
    public async Task<IReadOnlyList<FieldError>> TestAsync(
        Guid userId, Guid? accountId, MailAccountInput input, CancellationToken ct)
    {
        var (account, errors) = await PrepareAsync(userId, accountId, input, ct);
        if (account is null)
        {
            return errors;
        }

        // Forget the changes, so a later save in the same request cannot store them by accident.
        db.ChangeTracker.Clear();
        try
        {
            await connector.TestAsync(account, ct);
            return [];
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return [new FieldError("", MailErrors.Describe(ex))];
        }
    }

    public async Task<bool> DeleteAsync(Guid userId, Guid accountId, CancellationToken ct)
    {
        var deleted = await db.MailAccounts.Where(a => a.Id == accountId && a.UserId == userId).ExecuteDeleteAsync(ct) > 0;
        await AccessTokens.RemoveUnusedAsync(db, ct);
        return deleted;
    }

    /// <summary>Adds the account that belongs to a sign-in, with the servers of the provider. Does nothing when it is there.</summary>
    /// <exception cref="RuleException">There are too many accounts.</exception>
    internal async Task<Guid> AddSignedInAsync(ExternalLogin login, ProviderOptions provider, bool isPersonal, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        if (await db.MailAccounts.FirstOrDefaultAsync(a => a.LoginId == login.Id, ct) is { } existing)
        {
            (existing.NextCheckUtc, existing.ConsecutiveFailures, existing.LastError) = (now, 0, null);
            await db.SaveChangesAsync(ct);
            return existing.Id;
        }

        if (await db.MailAccounts.CountAsync(a => a.UserId == login.UserId, ct) >= MaxAccountsPerUser)
        {
            throw new MailRuleException($"You can add at most {MaxAccountsPerUser} accounts.");
        }

        var account = new MailAccount
        {
            Id = Guid.NewGuid(),
            UserId = login.UserId,
            LoginId = login.Id,
            DisplayName = provider.Name,
            EmailAddress = login.EmailAddress,
            IncomingHost = provider.ImapHost,
            IncomingPort = provider.ImapPort,
            IncomingSecurity = provider.ImapSecurity,
            IncomingUsername = login.EmailAddress,
            SmtpHost = isPersonal && provider.PersonalSmtpHost.Length > 0 ? provider.PersonalSmtpHost : provider.SmtpHost,
            SmtpPort = provider.SmtpPort,
            SmtpSecurity = provider.SmtpSecurity,
            NextCheckUtc = now,
        };
        db.MailAccounts.Add(account);
        await db.SaveChangesAsync(ct);
        return account.Id;
    }

    private async Task<(MailAccount? Account, IReadOnlyList<FieldError> Errors)> PrepareAsync(
        Guid userId, Guid? accountId, MailAccountInput input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        var signedIn = await db.MailAccounts.FirstOrDefaultAsync(
            a => a.Id == accountId && a.UserId == userId && a.LoginId != null, ct);
        if (signedIn is not null)
        {
            KeepServers(signedIn, input);
        }

        var errors = new List<FieldError>();
        var results = new List<ValidationResult>();
        if (!Validator.TryValidateObject(input, new ValidationContext(input), results, validateAllProperties: true))
        {
            errors.AddRange(results.Select(r => new FieldError(r.MemberNames.FirstOrDefault() ?? "", r.ErrorMessage ?? "Invalid value.")));
            return (null, errors);
        }

        MailAccount account;
        if (accountId is null)
        {
            if (await db.MailAccounts.CountAsync(a => a.UserId == userId, ct) >= MaxAccountsPerUser)
            {
                return (null, [new FieldError("", $"You can add at most {MaxAccountsPerUser} accounts.")]);
            }

            account = new MailAccount { Id = Guid.NewGuid(), UserId = userId };
        }
        else
        {
            var existing = await db.MailAccounts.FirstOrDefaultAsync(a => a.Id == accountId && a.UserId == userId, ct);
            if (existing is null)
            {
                return (null, [new FieldError("", "This account no longer exists.")]);
            }

            account = existing;
        }

        var host = input.IncomingHost.Trim();
        var smtpHost = Clean(input.SmtpHost);
        var smtpUser = Clean(input.SmtpUsername);
        if (signedIn is null)
        {
            CheckPasswords(account, accountId is null, input, host, smtpHost, smtpUser, errors);
        }

        if (errors.Count > 0)
        {
            return (null, errors);
        }

        account.DisplayName = input.DisplayName.Trim();
        account.EmailAddress = input.EmailAddress.Trim();
        account.Protocol = input.Protocol;
        account.IncomingHost = host;
        account.IncomingPort = input.IncomingPort;
        account.IncomingSecurity = input.IncomingSecurity;
        account.IncomingUsername = input.IncomingUsername.Trim();
        account.Folders = Clean(input.Folders) ?? "INBOX";
        account.SmtpHost = smtpHost;
        account.SmtpPort = input.SmtpPort;
        account.SmtpSecurity = input.SmtpSecurity;
        account.SmtpUsername = smtpUser;
        account.SendEnabled = input.SendEnabled;
        account.AllowedRecipients = string.Join(", ",
            new MailAccount { AllowedRecipients = input.AllowedRecipients ?? "" }.RecipientList());
        account.SaveSentCopy = input.SaveSentCopy;
        account.DraftsEnabled = input.DraftsEnabled;
        account.DraftsFolder = Clean(input.DraftsFolder);
        account.SentFolder = Clean(input.SentFolder);
        account.IsEnabled = input.IsEnabled;
        account.CheckIntervalMinutes = input.CheckIntervalMinutes;
        account.RetentionDays = input.RetentionDays;
        if (!string.IsNullOrEmpty(input.IncomingPassword))
        {
            account.IncomingPasswordProtected = protector.Protect(input.IncomingPassword);
        }

        if (smtpHost is null || smtpUser is null)
        {
            account.SmtpPasswordProtected = null;
        }
        else if (!string.IsNullOrEmpty(input.SmtpPassword))
        {
            account.SmtpPasswordProtected = protector.Protect(input.SmtpPassword);
        }

        // Check right away with the new settings and forget earlier failures.
        account.NextCheckUtc = time.GetUtcNow().UtcDateTime;
        account.ConsecutiveFailures = 0;
        account.LastError = null;
        return (account, []);
    }

    /// <summary>
    /// A stored password is only ever sent to the server it was entered for, over the kind of connection it was
    /// entered for. Otherwise a hijacked session could point the account at another server and collect the password.
    /// </summary>
    private static void CheckPasswords(MailAccount account, bool isNew, MailAccountInput input,
        string host, string? smtpHost, string? smtpUser, List<FieldError> errors)
    {
        var incomingMoved = !Same(host, account.IncomingHost)
            || input.IncomingPort != account.IncomingPort
            || input.IncomingSecurity != account.IncomingSecurity;
        var smtpMoved = !Same(smtpHost, account.SmtpHost)
            || input.SmtpPort != account.SmtpPort
            || input.SmtpSecurity != account.SmtpSecurity;
        var hasIncoming = !string.IsNullOrEmpty(input.IncomingPassword);

        if (!hasIncoming && (isNew || incomingMoved))
        {
            errors.Add(new FieldError(nameof(input.IncomingPassword), isNew
                ? "Enter the password."
                : "Enter the password again, because the server settings changed."));
        }

        if (smtpHost is null)
        {
            return;
        }

        if (smtpUser is null)
        {
            // Also when separate SMTP credentials were just removed: the incoming password then goes to a new server.
            if (!isNew && !hasIncoming && !incomingMoved && (smtpMoved || account.SmtpUsername is not null))
            {
                errors.Add(new FieldError(nameof(input.IncomingPassword),
                    "Enter the password again, because it will also be used for the outgoing server."));
            }
        }
        else if (string.IsNullOrEmpty(input.SmtpPassword)
            && (account.SmtpPasswordProtected is null || smtpMoved || smtpUser != account.SmtpUsername))
        {
            errors.Add(new FieldError(nameof(input.SmtpPassword), "Enter the password for the outgoing server."));
        }
    }

    /// <summary>The tokens are only meant for the servers of the provider, so those cannot be changed.</summary>
    private static void KeepServers(MailAccount account, MailAccountInput input)
    {
        input.Protocol = account.Protocol;
        input.IncomingHost = account.IncomingHost;
        input.IncomingPort = account.IncomingPort;
        input.IncomingSecurity = account.IncomingSecurity;
        input.IncomingUsername = account.IncomingUsername;
        input.SmtpHost = account.SmtpHost;
        input.SmtpPort = account.SmtpPort;
        input.SmtpSecurity = account.SmtpSecurity;
        (input.SmtpUsername, input.IncomingPassword, input.SmtpPassword) = (null, null, null);
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
