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
    Core -- "SMTP, drafts and sent copies, only when allowed" --> Mail
    Core -- "CalDAV / CardDAV on request" --> Dav[Calendar servers]
    Core -- "Tokens" --> Provider[Google, Microsoft]
```

AI clients read mail from the local cache that the worker fills. Downloading an attachment makes a read-only connection to the mail server. Calendars, tasks and contacts are always read from their server and never stored.

| Project | Content |
| --- | --- |
| `src/EMailCP.Core` | Data model, migrations, password hashing, TOTP, encryption, receiving, caching, searching, sending, calendars, sign-in at providers. No web pages. |
| `src/EMailCP.Web` | Portal, OAuth server, MCP tools, background workers, command line. Builds the `emailcp` executable. |
| `tests/EMailCP.Tests` | Unit and integration tests, with small IMAP, POP3, SMTP and CalDAV servers of their own. |

Main libraries: .NET 10 (LTS), EF Core with SQLite, ASP.NET Core Identity, OpenIddict, the official MCP C# SDK, MailKit, Ical.Net, NodaTime, Konscious Argon2, Otp.NET.

## Data model

All times are UTC. Migrations are in `src/EMailCP.Core/Data/Migrations` and run when the server or a command starts.

| Table | Purpose | Notes |
| --- | --- | --- |
| `AspNetUsers` | Portal users | Argon2id hash, disabled switch, last used TOTP step |
| `AspNetUserTokens` | TOTP keys | Encrypted |
| `MailAccounts` | Server settings, interval, retention, send switch, status | Passwords encrypted |
| `Messages` | Mail cache | Can always be rebuilt from the mail server |
| `SentMail` | Audit of every attempt to send by an AI client | With the names of attachments, without their content or the text of the message |
| `ChangeLog` (`Changes`) | Audit of every attempt to save a draft or to change a calendar | Action, calendar and title, not the content |
| `DavAccounts` | Calendar servers, time zone, invitation switch | Passwords encrypted |
| `DavCollections` | Calendars, task lists and address books, with the read and change switch | No content |
| `ExternalLogins` | Sign-ins at Google and Microsoft | Tokens encrypted; removed with the account that uses them |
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
| `get_conversation` | read | The messages before and after a message, at most 25, texts cut at 4,000 characters |
| `get_attachment` | read | One attachment, downloaded from the mail server at that moment |
| `save_draft` | draft | Plain text mail in the Drafts folder |
| `send_message` | send | Plain text mail with attachments, also as a reply |
| `list_calendars` | calendar | Calendars and task lists, and the current time of the user |
| `search_events`, `get_event` | calendar | Events, with repeating events written out |
| `find_free_time` | calendar | Gaps between the events of all visible calendars |
| `search_tasks` | calendar | Open tasks, or all |
| `create_event`, `update_event`, `delete_event` | change calendar | One event, a series, or one time of a series |
| `create_task`, `update_task`, `delete_task` | change calendar | Tasks |
| `respond_to_invitation` | change calendar and send | Accept, decline or tentative |
| `search_contacts` | contacts | People in visible address books |

Each kind of access is a scope that the user ticks on the consent page:

| Access | Scope | Switch of the user |
| --- | --- | --- |
| read | `mail.read` | Account is active. This scope is always needed. |
| draft | `mail.draft` | Drafts, per mail account |
| send | `mail.send` | Sending, per mail account |
| calendar | `calendar.read` | Read, per calendar |
| change calendar | `calendar.write`, includes `calendar.read` | Change, per calendar |
| contacts | `contacts.read` | Read, per address book |

Nothing is changed or sent unless **both** are true: the client has the scope, and the user turned on the switch. Clients that were connected before a scope existed do not get it by themselves; they have to connect again.

A tool is hidden from the tool list as long as it cannot be used. That is presentation only: the scope and the switch are checked again at every call.

`MailSender` also limits the number of recipients (25) and messages (30 per hour per account), and writes an audit record before it sends. When the mail server refuses one recipient, nobody receives the message, so a retry does not cause duplicates. A mail account can have a list of allowed recipients; one address outside the list stops the whole message.

`MailboxWriter` is the only code that writes to a mailbox, and it only uses `APPEND`: for drafts, and for copies of sent mail. It finds the folder with SPECIAL-USE (RFC 6154), then by usual names, unless the user entered a name. A failure to save the copy is reported as a warning, because an error would make a client send the message again.

### Calendars and tasks

`DavClient` speaks the needed part of WebDAV, CalDAV and CardDAV. It starts at the address of the user, then tries `/.well-known/caldav` (or `carddav`) and the root. It follows redirects itself and only within the same server, so a password never goes elsewhere. The exception is iCloud, which spreads users over servers in its own domain.

- **Time zones.** Times without an offset are in the zone of the calendar account. Events are stored with their zone and its rules, so a series keeps its clock time.
- **Repeating events** are written out with a limit on the number of times. Rules that repeat more often than 96 times per day are refused, because one hostile event could otherwise keep the server busy.
- **Incomplete answers** are reported in `problems`. `find_free_time` refuses to answer when a calendar cannot be read completely.
- **Changes** edit the stored event, so properties that E-MailCP does not know are kept. They use `If-Match` with the version that was read, and `If-None-Match` for new items. When someone else changed the item meanwhile, nothing is stored. Servers without versions (ETags) are read-only.
- **Series with exceptions** cannot be moved as a whole: the exceptions belong to the old times, and deleted times would come back.
- **Participants.** Servers with scheduling (RFC 6638) send mail when an event with participants changes. Such changes also need `mail.send`, the invitation switch of the account, and they respect the list of allowed recipients of the mail account with the same address. Events of another organizer can only be answered.
- **Audit and limit.** `ChangeRecorder` writes a record before each attempt and limits the number per hour.

### Contacts

Address books are read in batches with `addressbook-multiget`, and searched here, because not every server can search. They cannot be changed.

## Signing in at Google and Microsoft

`SignInService` uses the authorization code flow with PKCE. The attempt is kept in an encrypted cookie of 15 minutes, bound to the user and to the `state` value. One sign-in creates one account, and the servers of that account are fixed, so a token only goes to the provider that issued it. Mail and calendars are separate sign-ins, each with only the scopes it needs.

`AccessTokens` renews tokens two minutes before they expire, one renewal at a time per sign-in, because Microsoft replaces the refresh token. Mail servers get the token with SASL XOAUTH2, calendar servers as a bearer token.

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
| Mailbox and calendar passwords, provider tokens and TOTP keys | Encrypted with ASP.NET Core data protection. The keys are in `/data/keys`, next to the database. This protects a copy of the database alone, not a copy of the whole folder. |
| Changing a server | The password must be entered again when host, port or encryption changes. A hijacked session can therefore not send a stored password to another server. |
| Permission page | Shows where the answer goes, with international domain names in their `xn--` form, because letters of different alphabets can look the same. |
| Encryption of connections | TLS or STARTTLS are strict and never fall back to plain text. "None" must be chosen explicitly. |
| Ownership | Every query filters on the user. The user id comes from the session or token, never from input. |
| Public address | Comes from the configuration, never from the `Host` header. The server refuses to start on `http://` for other hosts than localhost, unless that is explicitly allowed. |
| Web | Strict content security policy without inline code, anti-forgery tokens on every form, only local redirects after signing in. |
| Prompt injection | Mail is written by strangers, and anyone can put text in a calendar with an invitation. The tools mark it as untrusted data and tell the model to ask before sending or deleting. A model can still be misled, so sending and changing are off by default and need two permissions. |
| Logs | Contain account ids and errors, no mail content or passwords. |

**Accepted risks.** The mail cache is not encrypted, so protect the data folder and its backups. Users may enter any mail or calendar server address, including addresses on the internal network: only give accounts to people you trust.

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
| `Calendar__TimeoutSeconds` | `30` | Per request to a calendar server |
| `Calendar__MaxResponseBytes` | `20971520` | Larger answers are refused |
| `Calendar__MaxRangeDays` | `366` | Longest period for one question |
| `Calendar__MaxEvents` | `500` | Events or tasks per answer |
| `Calendar__MaxContacts` | `5000` | Contacts searched per address book |
| `Calendar__MaxChangesPerHour` | `60` | Per calendar account |
| `Calendar__MaxInvitationsPerHour` | `20` | A change that can send mail is refused after this many changes in an hour |
| `Calendar__MaxParticipants` | `20` | Per event that is added or changed |
| `SignIn__Google__ClientId`, `SignIn__Google__ClientSecret` | empty | Turns on signing in with Google |
| `SignIn__Microsoft__ClientId`, `SignIn__Microsoft__ClientSecret` | empty | Turns on signing in with Microsoft |
| `SignIn__Microsoft__Tenant` | `common` | Or `consumers`, `organizations`, or the id of one organization |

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
