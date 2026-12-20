# Installation guide

E-MailCP runs as one Docker container. You need a machine with Docker, and for use outside that machine a domain name and a reverse proxy that provides HTTPS.

## 1. Create the compose file

Make a folder, for example `emailcp`, with this `docker-compose.yml`:

```yaml
services:
  emailcp:
    image: ghcr.io/dib0/e-mailcp:latest
    container_name: emailcp
    restart: unless-stopped
    environment:
      App__PublicUrl: "https://mail-ai.example.com"
      App__TrustedProxies: "172.16.0.0/12"
    ports:
      - "127.0.0.1:8080:8080"
    volumes:
      - emailcp-data:/data
    read_only: true
    tmpfs:
      - /tmp
    cap_drop:
      - ALL
    security_opt:
      - no-new-privileges:true

volumes:
  emailcp-data:
```

Change two settings:

- `App__PublicUrl` is the exact address you type in the browser, without a path. To try it on your own machine first, use `http://localhost:8080`.
- `App__TrustedProxies` is the address or range from which your reverse proxy reaches the container. The example covers the default Docker networks. Without this setting all visitors count as one for the sign-in limit, so one visitor can block the others. Leave the line out if you do not use a proxy.

Use the tag `test` instead of `latest` to try the newest development version.

## 2. Start

```sh
docker compose up -d
docker compose ps
```

After about half a minute the status shows `healthy`. If it does not, look at `docker compose logs`.

## 3. Create your user

Users are created on the command line only.

```sh
docker exec -it emailcp emailcp user add yourname
```

Type a password of at least 12 characters twice. Or let the program choose one:

```sh
docker exec emailcp emailcp user add yourname --generate
```

Does your host only offer a web console, such as Bunny.net? Open it and type `emailcp user add yourname`, without the `docker exec` part.

## 4. Set up HTTPS

AI services on the internet, such as Claude on the web, must be able to reach the server over HTTPS. Point your reverse proxy to `http://127.0.0.1:8080`.

Caddy, which arranges the certificate by itself:

```
mail-ai.example.com {
    reverse_proxy 127.0.0.1:8080
}
```

nginx:

```nginx
server {
    listen 443 ssl;
    server_name mail-ai.example.com;
    ssl_certificate     /etc/ssl/mail-ai.crt;
    ssl_certificate_key /etc/ssl/mail-ai.key;

    location / {
        proxy_pass http://127.0.0.1:8080;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_buffering off;
        client_max_body_size 30m;
        proxy_read_timeout 300s;
    }
}
```

If the proxy runs in a container itself, put both containers in the same Docker network, use `http://emailcp:8080`, and remove the `ports` section.

The server does not start with an `http://` address other than localhost, because passwords and mail would then travel unprotected. On a closed network you can accept that risk with `App__AllowInsecureHttp: "true"`.

## 5. Sign in

Open the address in your browser, sign in, and turn on two-factor authentication under **Security**. The user guide explains how to add mail accounts and connect an AI assistant.

## Sign-in with Google or Microsoft

This is optional. Users can then add an account by signing in at the provider, without a password in E-MailCP. Outlook.com and Microsoft 365 only work this way. For Gmail an app password also works, which is less work for one or two users.

You register your server once with the provider. Both ask for a redirect address: use `https://YOUR-ADDRESS/SignIn/Callback`.

**Google** (<https://console.cloud.google.com>)

1. Create a project, and fill in the consent screen.
2. For calendars and contacts: enable the **CalDAV API** and the **CardDAV API** in the API library.
3. Create an OAuth client ID of the type **Web application**, with the redirect address.

As long as the project has the status "Testing", only the test users you add can sign in, and Google withdraws their access after 7 days. They then have to sign in again. Publish the project to prevent that. Google shows a warning for projects it did not review.

**Microsoft** (<https://entra.microsoft.com>)

1. Under **App registrations**, register an application for the kinds of accounts you need, with the redirect address for the platform **Web**.
2. Create a client secret, and write down when it expires.

Outlook.com users have to turn on IMAP in the settings of their mailbox. In an organization an administrator may have to approve the application, and to allow IMAP and SMTP for the mailbox.

Put the id and the secret in the compose file, and start the container again:

```yaml
      SignIn__Google__ClientId: "..."
      SignIn__Google__ClientSecret: "..."
      SignIn__Microsoft__ClientId: "..."
      SignIn__Microsoft__ClientSecret: "..."
```

For an application for one organization, also set `SignIn__Microsoft__Tenant` to the id of that organization. The secrets are sensitive, so do not share the file.

## Managing users

Put `docker exec -it emailcp` in front of these commands:

| Command | Effect |
| --- | --- |
| `emailcp user list` | Show all users |
| `emailcp user add NAME` | Create a user |
| `emailcp user reset-password NAME` | Set a new password, and sign out all browsers and AI clients |
| `emailcp user disable-2fa NAME` | Turn off two-factor authentication, for a lost phone |
| `emailcp user disable NAME` | Block the user and all connected AI clients |
| `emailcp user enable NAME` | Undo this |
| `emailcp user delete NAME` | Delete the user with all accounts, tokens and cached mail, without asking again |

Only give accounts to people you trust: a user can let the server connect to any mail or calendar server address, also inside your network.

## Updating

```sh
docker compose pull
docker compose up -d
```

The database is updated when the container starts. Make a backup first: you cannot go back to an older version with a newer database.

## Backup and restore

Everything is in the volume `emailcp-data`: the database and the encryption keys. You need both, because without the keys the stored passwords and tokens cannot be read.

```sh
docker compose stop
docker run --rm --volumes-from emailcp -v "$PWD":/backup alpine tar czf /backup/emailcp-backup.tar.gz -C /data .
docker compose start
```

Treat this file like a password: it holds your recent mail and everything needed to sign in to your mailboxes and calendars.

To restore on a new machine, do steps 1 and 2, and then:

```sh
docker compose stop
docker run --rm --volumes-from emailcp -v "$PWD":/backup alpine sh -c "rm -rf /data/* && tar xzf /backup/emailcp-backup.tar.gz -C /data"
docker compose start
```

## Problems

| What you see | What to do |
| --- | --- |
| `Configuration error` in the log | The message tells which setting is wrong |
| The browser is sent to `localhost`, or a page says that E-MailCP is still configured for `http://localhost:8080` | Set `App__PublicUrl` to the public address and run `docker compose up -d` again. The log shows the address in use. |
| Permission errors for `/data` in the log | You mounted a folder instead of a volume. Give it to the user of the container: `sudo chown -R 1654:1654 FOLDER` |
| The AI client cannot connect | Check that `App__PublicUrl` is exactly the public address, and that `https://YOUR-ADDRESS/.well-known/oauth-protected-resource/mcp` opens in a browser |
| "Too many attempts" for everybody | Set `App__TrustedProxies` |
| Google or Microsoft shows an error about the redirect address | Register exactly `App__PublicUrl` followed by `/SignIn/Callback` |
| "Google refused the sign-in" or "Microsoft refused the sign-in" | The log shows the code the provider gave, for example `invalid_client` for a wrong or expired secret |
| "The calendar server does not allow this" after signing in with Google | Enable the CalDAV API and the CardDAV API in your Google project |

All settings are listed in the [technical documentation](technical.md#configuration).
