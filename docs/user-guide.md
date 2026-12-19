# User guide

E-MailCP gives your AI assistant access to your recent e-mail. You decide which mail accounts it can see and whether it may send mail. This guide assumes that E-MailCP is already running and that you have an address, a user name and a password. Your administrator can find the setup in the installation guide.

## How it works

E-MailCP regularly checks your mail accounts and keeps a copy of the mail of the last few days. Your assistant reads that copy. In your mailbox nothing changes: messages stay unread, nothing is moved and nothing is deleted.

Older mail disappears from the copy by itself. It does stay in your mailbox.

## Signing in

Open the address in your browser and sign in.

![Sign-in page](images/login.png)

There is no link for a forgotten password. Your administrator can set a new one.

### Turn on two-factor authentication

With two-factor authentication a stolen password is not enough to read your mail. You need an authenticator app on your phone, such as Aegis, 2FAS, Microsoft Authenticator or Google Authenticator.

1. Choose **Security** and then **Set up**.
2. Scan the QR code with the app.
3. Enter the 6-digit code from the app and choose **Turn on**.

![Setting up two-factor authentication](images/totp.png)

From now on you need a code each time you sign in. Every code works once. If you lose your phone, your administrator can turn two-factor authentication off.

## Adding a mail account

Choose **Add account** on the start page. You can add several accounts.

![Adding a mail account](images/account.png)

| Field | What to enter |
| --- | --- |
| Name | Any name, for example Work. It is also the sender name when the assistant sends mail. |
| E-mail address | The address of this account |
| Protocol | IMAP if your provider offers it, otherwise POP3 |
| Server, encryption, port | Your provider lists these, often under "set up a mail program" |
| User name | Usually your e-mail address |
| Password | Your mail password, or an app password (see below) |
| Folders | For IMAP. Separate folders with commas, for example `INBOX, Invoices` |
| Check every | Time between two checks, in minutes. Normally 5. |
| Keep mail for | Number of days your assistant can look back. Normally 2, at most 90. |

Choose **Test connection** to check the settings, and then **Save**. The first mail appears within a minute.

### Settings of well-known providers

| Provider | Incoming (IMAP, TLS, port 993) | Outgoing | Password |
| --- | --- | --- | --- |
| Gmail | `imap.gmail.com` | `smtp.gmail.com`, TLS, port 465 | App password. This requires 2-step verification on your Google account. |
| iCloud | `imap.mail.me.com` | `smtp.mail.me.com`, STARTTLS, port 587 | App-specific password from your Apple account |

Outlook.com and Microsoft 365 no longer accept passwords from other programs. These accounts do not work with E-MailCP.

## The start page

![Start page with accounts](images/accounts.png)

For each account you see how many messages are available, when it was last checked, and what went wrong if a check failed. After several failures E-MailCP waits longer before it tries again, at most an hour. Choose **Check now** to try immediately.

- **Edit** changes the settings. When you change the server, you have to enter the password again. That protects your password.
- **Remove** deletes the account and its copied mail from E-MailCP. Your mailbox stays as it is.
- To pause an account, choose **Edit** and turn off **Account is active**. Your assistant no longer sees it.

## Connecting your AI assistant

At the bottom of the start page is the address for AI assistants. It ends in `/mcp`. Add it to your assistant as a remote MCP server, often called a custom connector:

- **Claude on the web, desktop or phone:** open the settings, go to the connectors, choose to add a custom connector and paste the address.
- **Claude Code:** run `claude mcp add --transport http email https://YOUR-ADDRESS/mcp`, start Claude Code, type `/mcp` and choose to sign in.
- **Other assistants:** look for "MCP server" or "connector" in the settings. You only need the address. If the assistant asks how to sign in, choose OAuth.

Your browser then opens E-MailCP. Sign in, and the program asks for your permission:

![Permission page](images/consent.png)

Check that you started this yourself, and that the address on the page belongs to your assistant. Choose **Allow** to give access. Only tick the box for sending if you want to use that.

You can now ask things like:

- "Which unread mail do I have from today, and what needs an answer?"
- "Find the message with the invoice from this week and give me the amount."
- "Summarise the discussion about the meeting."
- "Open the attachment of the message from Ben and compare the prices."

Your assistant gets an attachment from your mail server only when it needs it. E-MailCP does not keep a copy.

## Letting your assistant send mail

An assistant can only read, until you allow sending in **two** places:

1. **For the mail account:** choose **Edit**, enter the outgoing server, and turn on **Allow AI clients to send mail from this account**.
2. **For the assistant:** tick **Also allow sending mail** on the permission page. If the assistant is already connected, disconnect it there and connect it again.

Think before you turn this on. A sent message cannot be taken back, and the text of a malicious e-mail can try to trick an assistant into sending something. Let your assistant always show you a message, with the names of the attachments, before it is sent.

The assistant sends plain text, at most 30 messages per hour. It can attach files it made itself, and pass on attachments from your recent mail, up to 10 MB per message. Sent messages do not appear in the Sent folder of your mailbox, but you can see them in E-MailCP under **Sent mail**:

![Overview of sent mail](images/activity.png)

## Withdrawing access

Under **AI clients** you see which assistants have access. **Withdraw access** works immediately.

![Connected AI clients](images/clients.png)

## Questions

**My assistant cannot find an older message.** It only sees mail of the last few days. Raise **Keep mail for** at the account. The extra mail arrives at the next checks, 200 messages at a time.

**My assistant does not see new mail.** Look at the start page. When was the last check, and is there an error?

**"The mail server refused the user name or password."** Check whether your provider needs an app password.

**Can my assistant open attachments?** It can download them, up to 10 MB. Text files and images work in most assistants. Whether it can read other files, such as PDF or Word, depends on the assistant. The message must still be in your mailbox. E-MailCP does not check attachments for viruses.

**Can the assistant delete or move mail?** No, E-MailCP has no function for that.

**Who can read my mail?** Your assistant, and with it the company that runs the assistant. The administrator of the E-MailCP server can technically also reach the copied mail. Other users of E-MailCP cannot.
