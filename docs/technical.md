# Technical documentation

This document is for developers and administrators. Using the portal is described in the [user guide](user-guide.pdf), setting up a server in the [installation guide](installation.md).

## Overview

E-MailCP is one ASP.NET Core process that contains four parts:

```mermaid
flowchart LR
    AI[AI client] -- "OAuth 2.1 + MCP over HTTPS" --> MCP[MCP endpoint /mcp]
    User[Browser] --> Portal[Portal, Razor Pages]
    MCP --> Core[Core services]
    Portal --> Core
    Worker[Sync worker] --> Core
    Core --> DB[(SQLite, EF Core)]
    Worker -- "IMAP / POP3, read only" --> Mail[Mail servers]
    Core -- "Attachments on request, read only" --> Mail
    Core -- "SMTP, only when allowed" --> Mail
```

AI clients read the local cache that the worker fills. Only downloading an attachment makes a connection to the mail server, read-only.

| Project | Content |
| --- | --- |
| `src/EMailCP.Core` | Data model, migrations, password hashing, TOTP, encryption, receiving, caching, searching, sending. No HTTP. |
| `src/EMailCP.Web` | Portal, OAuth server, MCP tools, background workers, command line. Builds the `emailcp` executable. |
| `tests/EMailCP.Tests` | Unit and integration tests, with small IMAP, POP3 and SMTP servers of their own. |

Main libraries: .NET 10 (LTS), EF Core with SQLite, ASP.NET Core Identity, OpenIddict, the official MCP C# SDK, MailKit, Konscious Argon2, Otp.NET.

## Data model

All times are UTC. Migrations are in `src/EMailCP.Core/Data/Migrations` and run when the server or a command starts.

| Table | Purpose | Notes |
| --- | --- | --- |
| `AspNetUsers` | Portal users | Argon2id hash, disabled switch, last used TOTP step |
| `AspNetUserTokens` | TOTP keys | Encrypted |
| `MailAccounts` | Server settings, interval, retention, send switch, status | Passwords encrypted |
| `Messages` | Mail cache | Can always be rebuilt from the mail server |
| `SentMail` | Audit of every attempt to send by an AI client | With the names of attachments, without their content or the text of the message |
| `OpenIddict*` | AI clients, permissions, tokens | Only token metadata that is needed to withdraw access |

The mail server is the source of truth, `Messages` is a cache. Deleting a user removes everything that belongs to that user.

## Receiving mail

`MailSyncWorker` looks every 15 seconds for accounts whose interval has passed and checks at most four at a time. `MailSyncService.SyncAsync` handles one account:

1. Delete messages older than the retention period. This happens before connecting, so mail expires even when the server is down.
2. Fetch what is new. `MailReceiver` opens IMAP folders with `EXAMINE` and only uses `BODY.PEEK`, so nothing changes in the mailbox, not even the unread flag. It never sends the POP3 `DELE` command.
3. Check that the account was not changed or removed meanwhile. If so, the result is dropped.
4. Store the result in one transaction. For IMAP, deletions and read flags are followed as well.
5. Store the status. After repeated failures the wait doubles, up to an hour, because providers block accounts after many failed sign-ins.

Details that matter:

- **Retention** uses the IMAP internal date. POP3 has no such date, so the topmost `Received` header is used, then `Date`.
- **POP3** mail stays in the cache until it expires, also when another mail program removes it from the server.
- **Attachments** are listed by name, type and size. Their content is never stored, see below.
- **Large messages** (over 25 MB) are cached without text, long texts are cut at 200,000 characters, and at most 200 new messages per folder are fetched per check. The rest follows at the next check.
- **Damaged messages** are cached with a note, so they cannot block the rest of the account.

## MCP server

The endpoint is `/mcp`, with the streamable HTTP transport in stateless mode.

| Tool | Access | Purpose |
| --- | --- | --- |
| `list_accounts` | read | Accounts, ids, number of days available, whether sending is allowed |
| `search_messages` | read | List or search, with filters and paging |
| `get_message` | read | One message, in parts of 20,000 characters |
| `get_attachment` | read | One attachment, downloaded from the mail server at that moment |
| `send_message` | send | Plain text mail with attachments, also as a reply |

The server is read-only unless **both** of these are true:

1. the user ticked "also allow sending" for this client on the consent page (scope `mail.send`), and
2. the user turned on sending for the mail account.

`send_message` is hidden from the tool list as long as it cannot be used. That is presentation only: `MailSender` checks the rules again at every call. It also limits the number of recipients (25) and messages (30 per hour per account), and writes an audit record before it sends. When the mail server refuses one recipient, nobody receives the message, so a retry does not cause duplicates. Sent mail is not copied to the Sent folder, because the mailbox is never written to.

### Attachments

`AttachmentService` downloads one attachment at a time. The message must be in the cache of the user, so the same ownership rules apply as for reading. The message is found again by its `UIDVALIDITY` and UID (IMAP) or its UIDL (POP3). When that fails, the tool says that the message is gone; it never returns a part of another message. IMAP transfers only the requested part, POP3 the whole message.

The result depends on the type: text files are returned as text in parts of 20,000 characters, PNG, JPEG, GIF and WebP as images, and everything else as an embedded binary resource. What a client can do with binary files differs per client.

`send_message` accepts three kinds of attachments: `text`, `contentBase64`, and `fromMessageId` with `attachmentNumber`. The last one passes on a received file without sending its content through the model. File names lose folders and invisible characters, and the limit of 10 MB counts for all files together. Received files are not scanned for viruses.

## Signing in with OAuth

| Address | Purpose |
| --- | --- |
| `/.well-known/oauth-protected-resource/mcp` | Tells the client which authorization server to use |
| `/.well-known/oauth-authorization-server` | Authorization server metadata |
| `/connect/register` | Dynamic client registration (RFC 7591) |
| `/connect/authorize` | Sign-in and consent page |
| `/connect/token`, `/connect/revoke` | Tokens |

- Only the authorization code flow with PKCE (S256) and refresh tokens are available. Access tokens last one hour, refresh tokens 30 days. A refresh token is replaced at each use.
- Tokens are only valid for this MCP address (audience, RFC 8707).
- Every MCP call looks up the token, the permission and the user in the database. Withdrawing access or disabling a user therefore works immediately.
- Registration is open, because AI clients require that. A registration gives no access, is limited per address, and disappears after a day when nobody approves it. Redirects must go to `https`, to `localhost`, or to a scheme in `App__AllowedRedirectSchemes`.
- Client ID metadata documents are not supported. Clients fall back to dynamic registration.

## Security decisions

| Subject | Decision |
| --- | --- |
| Portal passwords | Argon2id, 64 MiB, 3 passes, 4 lanes, in PHC format. Hashes with lower cost are renewed at the next sign-in. At most four at once, so a flood of sign-ins cannot exhaust the memory. |
| TOTP | RFC 6238, one step of clock difference allowed. A code works once; using it is an atomic database update. |
| Guessing | Per address 10 sign-in attempts per minute, and per user name and address 10 per 15 minutes. An IPv6 /64 counts as one address. As a second line the whole account locks for 15 minutes after 100 wrong passwords or 20 wrong codes, so a stranger cannot easily keep the real user out. |
| User names | Unknown, blocked and existing users cost the same time and give the same message. |
| Password change | Ends other sessions and, unless the user unticks the box, the access of all AI clients. |
| Mailbox passwords and TOTP keys | Encrypted with ASP.NET Core data protection. The keys are in `/data/keys`, next to the database. This protects a copy of the database alone, not a copy of the whole folder. |
| Changing a server | The password must be entered again when host, port or encryption changes. A hijacked session can therefore not send a stored password to another server. |
| Permission page | Shows where the answer goes, with international domain names in their `xn--` form, because letters of different alphabets can look the same. |
| Encryption of connections | TLS or STARTTLS are strict and never fall back to plain text. "None" must be chosen explicitly. |
| Ownership | Every query filters on the user. The user id comes from the session or token, never from input. |
| Public address | Comes from the configuration, never from the `Host` header. The server refuses to start on `http://` for other hosts than localhost, unless that is explicitly allowed. |
| Web | Strict content security policy without inline code, anti-forgery tokens on every form, only local redirects after signing in. |
| Prompt injection | Mail is written by strangers. The tools mark it as untrusted data and tell the model to ask before sending. A model can still be misled, so sending is off by default and needs two permissions. |
| Logs | Contain account ids and errors, no mail content or passwords. |

**Accepted risks.** The mail cache is not encrypted, so protect the data folder and its backups. Users may enter any mail server address, including addresses on the internal network: only give accounts to people you trust.

## Configuration

Set these as environment variables. A double underscore separates the section and the name.

| Variable | Default | Meaning |
| --- | --- | --- |
| `App__PublicUrl` | `http://localhost:8080` | Address for browsers and AI clients, without a path |
| `App__DataPath` | `/data` in Docker | Database and keys |
| `App__TrustedProxies` | empty | Addresses or ranges of reverse proxies, separated by commas |
| `App__AllowInsecureHttp` | `false` | Accept `http://` for other hosts than localhost |
| `App__AllowedRedirectSchemes` | `cursor,vscode,vscode-insiders` | Application schemes of desktop AI clients |
| `App__LoginAttemptsPerMinute` | `10` | Per address |
| `App__ClientRegistrationsPerHour` | `30` | Per address |
| `Mail__PollSeconds` | `15` | How often the worker looks for accounts that are due |
| `Mail__ParallelChecks` | `4` | Accounts checked at the same time |
| `Mail__CheckTimeoutSeconds` | `120` | Maximum duration of one check |
| `Mail__MaxNewMessagesPerCheck` | `200` | Per folder |
| `Mail__MaxMessageBytes` | `26214400` | Larger messages are cached without text |
| `Mail__MaxBodyChars` | `200000` | Longer texts are cut |
| `Mail__MaxAttachmentBytes` | `10485760` | Per download, and for all attachments of a sent message together. At most 20 MB. |
| `Mail__MaxAttachments` | `10` | Per sent message |
| `Mail__MaxSendsPerHour` | `30` | Per mail account |
| `Mail__MaxRecipients` | `25` | Per message |

The check interval (1 to 1440 minutes) and the retention period (1 to 90 days) are set by the user, per mail account.

## Development

You need the .NET 10 SDK or newer, including the ASP.NET Core 10 runtime.

```sh
dotnet run --project src/EMailCP.Web -- user add yourname
dotnet run --project src/EMailCP.Web
dotnet test tests/EMailCP.Tests -p:CollectCoverage=true
```

The last command fails when line or branch coverage drops below 90%. Generated migrations do not count.

Change the data model:

```sh
dotnet tool restore
dotnet ef migrations add NameOfChange -p src/EMailCP.Core -s src/EMailCP.Web -o Data/Migrations
```

Create the PDF files again after changing `docs/user-guide.md` or `docs/installation.md`:

```sh
pip install markdown playwright && playwright install chromium
python scripts/build-pdf.py
```

## Build and release

`.github/workflows/build.yml` runs for every push and pull request to `development` and `main`:

1. Run all tests and check the coverage.
2. Build the image, start it with the hardening from `docker-compose.yml` and use it (`scripts/smoke-test.sh`).
3. Publish for `amd64` and `arm64`, not for pull requests and only when the steps above succeeded.

Every Monday the workflow also rebuilds `latest`, so the image gets the security updates of .NET and Ubuntu. GitHub pauses this schedule after 60 days without commits.

| Branch | Image |
| --- | --- |
| `development` | `ghcr.io/dib0/e-mailcp:test` |
| `main` | `ghcr.io/dib0/e-mailcp:latest` |

Work on `development`, try the `test` image, then merge into `main`.
