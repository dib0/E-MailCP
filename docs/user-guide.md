# User guide

E-MailCP gives your AI assistant access to your recent e-mail, and if you want to your calendars, tasks and contacts. You decide what it can see, and whether it may send mail or change something. This guide assumes that E-MailCP is already running and that you have an address, a user name and a password. Your administrator can find the setup in the installation guide.

## How it works

E-MailCP regularly checks your mail accounts and keeps a copy of the mail of the last few days. Your assistant reads that copy. In your mailbox nothing changes: messages stay unread, nothing is moved and nothing is deleted.

Older mail disappears from the copy by itself. It does stay in your mailbox.

Of calendars, tasks and contacts there is no copy. E-MailCP asks your calendar server when your assistant needs something.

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

Outlook.com and Microsoft 365 no longer accept passwords from other programs. Use **Sign in with Microsoft** for these accounts.

### Signing in with Google or Microsoft

If your administrator has set this up, the start page has the buttons **Sign in with Google** and **Sign in with Microsoft**. You sign in at the provider, and E-MailCP never sees your password. The server settings are filled in for you.

- Tick all boxes when the provider asks what E-MailCP may do. What your assistant may do is something you still decide in E-MailCP.
- For Outlook.com, first turn on IMAP in the settings of your mailbox on the web.
- If an error says that the permission has expired, choose **Sign in again** at the account.

## Adding calendars, tasks and contacts

Choose **Calendars** and then **Add account**. You need the CalDAV address of your provider, your user name and a password. Use an app password if your provider has them.

| Provider | Server address | Remarks |
| --- | --- | --- |
| iCloud | `https://caldav.icloud.com` | App-specific password. For contacts, enter `https://contacts.icloud.com` as contacts address. |
| Fastmail | `https://caldav.fastmail.com` | App password. For contacts, enter `https://carddav.fastmail.com` as contacts address. |
| Nextcloud | The address of your Nextcloud | App password, from the security settings |
| Google | Use **Sign in with Google** | Needs a setup by your administrator. Google does not share its tasks this way. |

Calendars of Outlook.com and Microsoft 365 do not work, because Microsoft does not support CalDAV.

![Calendar account](images/calendars.png)

After saving you see a list of everything on the server. For each line you choose what AI clients may do:

- **Read** is on for the calendars and task lists that were found when you added the account. Turn it off for calendars that are nobody's business. Address books start off.
- **Change** is off. With it, an assistant can also delete.

Later you can use **Look for new calendars** to update the list. New calendars start off.

Choose the right **time zone**. Your assistant uses it when you say "tomorrow at nine".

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

Check that you started this yourself, and that the address on the page belongs to your assistant. Choose **Allow** to give access to your mail. The boxes are for everything else: saving drafts, sending mail, reading and changing calendars, and reading contacts. Only tick what you want to use.

Is your assistant already connected, and do you want to allow more? Disconnect it in the assistant and connect it again. Then this page comes back.

You can now ask things like:

- "Which unread mail do I have from today, and what needs an answer?"
- "Find the message with the invoice from this week and give me the amount."
- "Summarise the discussion about the meeting."
- "Open the attachment of the message from Ben and compare the prices."
- "When do I have an hour free next week?"
- "Put the dentist in my calendar, Thursday at ten."
- "Which tasks are due this week?"
- "What is the phone number of Ann?"

Your assistant gets an attachment from your mail server only when it needs it. E-MailCP does not keep a copy.

## Letting your assistant send mail

An assistant can only read, until you allow sending in **two** places:

1. **For the mail account:** choose **Edit**, enter the outgoing server, and turn on **Allow AI clients to send mail from this account**.
2. **For the assistant:** tick **Also allow sending mail** on the permission page.

Think before you turn this on. A sent message cannot be taken back, and the text of a malicious e-mail can try to trick an assistant into sending something. Let your assistant always show you a message, with the names of the attachments, before it is sent.

### Safer: drafts

Turn on **Allow AI clients to save drafts in this account** (IMAP only), and tick the box for drafts on the permission page. Your assistant then puts its message in your Drafts folder. You read it and send it yourself.

### Only to certain people

At the mail account you can fill in **Only to these recipients**, for example `ann@example.com, example.org`. Mail to anyone else is refused. A domain does not include its subdomains.

### What is sent

The assistant sends plain text, at most 30 messages per hour. It can attach files it made itself, and pass on attachments from your recent mail, up to 10 MB per message. Turn on **Put a copy of sent mail in the Sent folder** to find the messages in your mailbox. Leave it off for Gmail and Outlook.com, which already do this. In E-MailCP you see everything under **Activity**:

![Overview of the activity of AI clients](images/activity.png)

## Letting your assistant change your calendar

This also needs two permissions: **Change** for the calendar or task list, and the box **Also allow changing calendars** on the permission page. Your assistant can then add, change and delete events and tasks, at most 60 times per hour. Every change is listed under **Activity**.

A deleted event cannot be brought back by E-MailCP. Let your assistant tell you first what it is going to change, and for a repeating event whether it means one time or the whole series.

### Invitations

Most calendar servers send mail when you invite someone, change an event with participants or answer an invitation. Therefore your assistant can only do that when:

1. changing is on for the calendar,
2. you entered your address and turned on **Allow AI clients to invite people and to answer invitations** at the calendar account, and
3. the assistant has permission to change calendars and to send mail.

There are at most 20 participants per event. If you filled in **Only to these recipients** at the mail account with the same address, that list also counts for invitations.

Your assistant cannot change an event of someone else. It can only answer the invitation.

## Withdrawing access

Under **AI clients** you see which assistants have access. **Withdraw access** works immediately.

![Connected AI clients](images/clients.png)

## Questions

**My assistant cannot find an older message.** It only sees mail of the last few days. Raise **Keep mail for** at the account. The extra mail arrives at the next checks, 200 messages at a time.

**My assistant does not see new mail.** Look at the start page. When was the last check, and is there an error?

**"The mail server refused the user name or password."** Check whether your provider needs an app password.

**Can my assistant open attachments?** It can download them, up to 10 MB. Text files and images work in most assistants. Whether it can read other files, such as PDF or Word, depends on the assistant. The message must still be in your mailbox. E-MailCP does not check attachments for viruses.

**Can the assistant delete or move mail?** No, E-MailCP has no function for that. It can only add drafts and copies of sent mail, when you allow that.

**My assistant does not see my calendar.** Check that **Read** is on for that calendar, and that the assistant got the permission: under **AI clients** it must say "Read calendars".

**Why can my assistant not move a whole series?** When single times of a series were changed or deleted before, moving the series could bring them back. Do this in your own calendar program.

**Can my assistant complete a repeating task, or change a contact?** No. It can only read those.

**Who can read my data?** Your assistant, and with it the company that runs the assistant. The administrator of the E-MailCP server can technically also reach the copied mail. Other users of E-MailCP cannot.
