# E-MailCP

[![Build](https://github.com/dib0/E-MailCP/actions/workflows/build.yml/badge.svg)](https://github.com/dib0/E-MailCP/actions/workflows/build.yml)

E-MailCP is an open source, self-hosted MCP server that gives AI assistants safe access to your e-mail. Add your IMAP or POP3 accounts in a web portal, connect an assistant such as Claude, and ask questions about your recent mail and its attachments.

- **Read-only by default.** Nothing in your mailbox changes, not even the unread flag. Sending has to be allowed per mail account and per assistant.
- **Only recent mail.** A local cache holds the last 2 days. You set the period and the check interval per account.
- **Standard sign-in.** AI clients connect with OAuth 2.1, and you can withdraw access at any moment.
- **Protected accounts.** Argon2id password hashing, optional two-factor authentication (TOTP), encrypted mail passwords.
- **One container.** .NET 10 and SQLite, for `amd64` and `arm64`, without root rights.

## Quick start

```sh
curl -O https://raw.githubusercontent.com/dib0/E-MailCP/main/docker-compose.yml
docker compose up -d
docker exec -it emailcp emailcp user add yourname
```

Open <http://localhost:8080> and sign in. To use it from other machines or with AI services on the internet you need HTTPS, see the installation guide.

## Documentation

- Installation guide: [web](docs/installation.md), [PDF](docs/installation.pdf)
- User guide: [PDF](docs/user-guide.pdf), [web](docs/user-guide.md)
- [Technical documentation](docs/technical.md): design, security decisions, configuration, development

## Images

| Tag | Branch |
| --- | --- |
| `ghcr.io/dib0/e-mailcp:latest` | `main` |
| `ghcr.io/dib0/e-mailcp:test` | `development` |

## Limitations

- Outlook.com and Microsoft 365 are not supported, because they no longer accept passwords for IMAP, POP3 and SMTP.
- Attachments up to 10 MB can be downloaded and sent. Whether an assistant can read binary files such as PDF depends on the assistant.
- Mail is sent as plain text and is not copied to the Sent folder.

## License

[MIT](LICENSE)
