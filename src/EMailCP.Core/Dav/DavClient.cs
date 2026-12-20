using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using EMailCP.Core.Data;
using EMailCP.Core.Mail;
using EMailCP.Core.Security;
using EMailCP.Core.SignIn;
using Microsoft.Extensions.Options;

namespace EMailCP.Core.Dav;

/// <summary>A collection as the server describes it.</summary>
public sealed record FoundCollection(string Url, string Name, bool HasEvents, bool HasTasks, bool HasContacts = false);

/// <param name="Name">Last part of the address within the collection, exactly as the server writes it.</param>
/// <param name="ETag">Version of the resource, including quotes. Null when the server does not give one.</param>
public sealed record DavResource(string Name, string? ETag, string Content);

/// <summary>
/// The part of WebDAV, CalDAV and CardDAV (RFC 4918, 4791 and 6352) that is needed here. The only place where calendar passwords
/// are decrypted, and they only go to the server the user entered.
/// </summary>
public sealed class DavClient(
    IHttpClientFactory clients, ISecretProtector protector, AccessTokens tokens, IOptions<DavOptions> options)
{
    public const string HttpClientName = "dav";
    private const int MaxRedirects = 5;
    private const int MaxCollections = 200;

    private static readonly XNamespace Dav = "DAV:";
    private static readonly XNamespace Cal = "urn:ietf:params:xml:ns:caldav";
    private static readonly XNamespace Card = "urn:ietf:params:xml:ns:carddav";
    private static readonly HttpMethod PropFind = new("PROPFIND");
    private static readonly HttpMethod Report = new("REPORT");

    private readonly DavOptions _options = options.Value;

    private sealed record Answer(HttpStatusCode Status, Uri Address, string? ETag, string Body);

    private sealed record Entry(Uri Address, IReadOnlyDictionary<XName, XElement> Properties)
    {
        public XElement? this[XName name] => Properties.GetValueOrDefault(name);

        public Uri? Link(XName name) =>
            this[name]?.Element(Dav + "href")?.Value.Trim() is { Length: > 0 } href
            && Uri.TryCreate(Address, href, out var uri) ? uri : null;

        public bool IsA(XName type) => this[Dav + "resourcetype"]?.Element(type) is not null;
    }

    /// <summary>Finds the calendars of an account. The address may be that of the server, the user or one calendar.</summary>
    /// <exception cref="RuleException">The server cannot be used; the message says why.</exception>
    public async Task<IReadOnlyList<FoundCollection>> FindCalendarsAsync(DavAccount account, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(account);
        return await DiscoverAsync(account, new Uri(account.ServerUrl), "/.well-known/caldav", Cal + "calendar-home-set", Cal + "calendar", ct)
            is { } found
            ? found.Where(e => Accepts(e, "VEVENT") || Accepts(e, "VTODO")).Select(Describe).DistinctBy(c => c.Url).Take(MaxCollections).ToList()
            : throw new RuleException("No calendars were found at this address. Check the address with your provider.");
    }

    /// <summary>Finds the address books. Null when that failed and the user did not ask for them explicitly.</summary>
    /// <exception cref="RuleException">There is nothing at the separate address that the user entered for contacts.</exception>
    public async Task<IReadOnlyList<FoundCollection>?> FindAddressBooksAsync(DavAccount account, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(account);

        // After signing in at a provider the address is ours, and the user may have refused access to contacts.
        var isRequested = account.ContactsUrl is not null && account.LoginId is null;
        try
        {
            var found = await DiscoverAsync(account, new Uri(account.ContactsUrl ?? account.ServerUrl), "/.well-known/carddav",
                Card + "addressbook-home-set", Card + "addressbook", ct);
            return found is null && isRequested
                ? throw new RuleException("No address books were found at the contacts address. Check it with your provider.")
                : (found ?? []).Select(Describe).DistinctBy(c => c.Url).Take(MaxCollections).ToList();
        }
        catch (RuleException) when (!isRequested)
        {
            // Many calendar servers have no contacts, and answer in all kinds of ways.
            return null;
        }
    }

    /// <summary>Collections of one type. Null when the server has no place for them.</summary>
    private async Task<List<Entry>?> DiscoverAsync(
        DavAccount account, Uri start, string wellKnown, XName homeSet, XName type, CancellationToken ct)
    {
        XName[] wanted =
        [
            Dav + "resourcetype", Dav + "displayname", Dav + "current-user-principal", homeSet, Cal + "supported-calendar-component-set",
        ];

        foreach (var address in new[] { start, new Uri(start, wellKnown), new Uri(start, "/") }.Distinct())
        {
            var entry = (await PropFindAsync(account, address, 0, wanted, ct)).FirstOrDefault();
            if (entry is null)
            {
                continue;
            }

            if (entry.IsA(type))
            {
                return [entry];
            }

            var home = entry.Link(homeSet);
            if (home is null && entry.Link(Dav + "current-user-principal") is { } principal)
            {
                home = (await PropFindAsync(account, principal, 0, [homeSet], ct)).FirstOrDefault()?.Link(homeSet);
            }

            if (home is not null)
            {
                return (await PropFindAsync(account, home, 1, wanted, ct))
                    .Where(e => e.IsA(type) && IsTrusted(start, e.Address)).ToList();
            }
        }

        return null;
    }

    /// <summary>The names of all resources in a collection.</summary>
    public async Task<IReadOnlyList<string>> ListNamesAsync(DavCollection collection, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(collection);
        var root = new Uri(collection.Url);
        var answer = await SendAsync(collection.Account!, PropFind, root, 1,
            new XElement(Dav + "propfind", new XElement(Dav + "prop", new XElement(Dav + "getetag"))), ct);
        EnsureSuccess(answer);
        return Parse(answer).Select(e => NameIn(root, e.Address)).OfType<string>().Distinct().ToList();
    }

    /// <summary>The contacts with these names. Contacts that are gone are left out.</summary>
    public Task<IReadOnlyList<DavResource>> GetContactsAsync(DavCollection book, IEnumerable<string> names, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(book);
        return ReportAsync(book, new XElement(Card + "addressbook-multiget",
            new XElement(Dav + "prop", new XElement(Dav + "getetag"), new XElement(Card + "address-data")),
            names.Select(n => new XElement(Dav + "href", Address(book, n).AbsolutePath))), Card + "address-data", ct);
    }

    /// <summary>All resources with a component of this kind (VEVENT or VTODO).</summary>
    /// <param name="period">Only what touches this period, or null for everything.</param>
    public Task<IReadOnlyList<DavResource>> QueryAsync(
        DavCollection calendar, string component, (DateTime FromUtc, DateTime ToUtc)? period, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(calendar);
        var body = new XElement(Cal + "calendar-query",
            new XElement(Dav + "prop", new XElement(Dav + "getetag"), new XElement(Cal + "calendar-data")),
            new XElement(Cal + "filter", new XElement(Cal + "comp-filter", new XAttribute("name", "VCALENDAR"),
                new XElement(Cal + "comp-filter", new XAttribute("name", component), period is not { } p ? null
                    : new XElement(Cal + "time-range", new XAttribute("start", Stamp(p.FromUtc)), new XAttribute("end", Stamp(p.ToUtc)))))));
        return ReportAsync(calendar, body, Cal + "calendar-data", ct);
    }

    /// <summary>One resource, or null when it does not exist (any more).</summary>
    public async Task<DavResource?> GetAsync(DavCollection collection, string name, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(collection);
        var answer = await SendAsync(collection.Account!, HttpMethod.Get, Address(collection, name), null, null, ct);
        if (answer.Status is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            return null;
        }

        EnsureSuccess(answer);
        return new DavResource(name, answer.ETag, answer.Body);
    }

    /// <summary>Stores a resource, but never over a version the caller has not seen.</summary>
    /// <param name="known">The version that is replaced, or null when the resource must be new.</param>
    public async Task PutAsync(DavCollection collection, string name, string content, DavResource? known, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(collection);
        EnsureSuccess(await SendAsync(
            collection.Account!, HttpMethod.Put, Address(collection, name), null, null, ct, content, known is null ? "" : Version(known)));
    }

    /// <summary>Deletes a resource, unless it changed since it was read.</summary>
    public async Task DeleteAsync(DavCollection collection, DavResource known, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(collection);
        ArgumentNullException.ThrowIfNull(known);
        EnsureSuccess(await SendAsync(
            collection.Account!, HttpMethod.Delete, Address(collection, known.Name), null, null, ct, null, Version(known)));
    }

    private static string Version(DavResource known) => known.ETag is { Length: > 0 } etag ? etag
        : throw new RuleException("The calendar server gives no version numbers, so changes are not safe.");

    /// <summary>True for a name that stays inside its collection. Names also come back from AI clients.</summary>
    internal static bool IsSafeName(string? name) =>
        name is { Length: > 0 and <= 500 }
        && name.All(c => c is > ' ' and <= '~' and not ('/' or '\\' or '?' or '#'))
        && Uri.UnescapeDataString(name) is var plain && plain is not ("." or "..") && plain.IndexOfAny(['/', '\\']) < 0;

    /// <summary>
    /// A password only goes to the server it was entered for. The exception is iCloud, which keeps the data of each
    /// user on a numbered server within the same domain.
    /// </summary>
    internal static bool IsTrusted(Uri entered, Uri target) =>
        target.Scheme == entered.Scheme && target.Port == entered.Port && target.UserInfo.Length == 0
        && (target.IdnHost.Equals(entered.IdnHost, StringComparison.OrdinalIgnoreCase)
            || (target.Scheme == Uri.UriSchemeHttps && IsICloud(entered) && IsICloud(target)));

    private static bool IsICloud(Uri uri) => uri.IdnHost.EndsWith(".icloud.com", StringComparison.OrdinalIgnoreCase);

    private static Uri Address(DavCollection collection, string name) =>
        IsSafeName(name) ? new Uri(collection.Url + name) : throw new RuleException("This is not a valid id.");

    private async Task<IReadOnlyList<DavResource>> ReportAsync(
        DavCollection collection, XElement body, XName data, CancellationToken ct)
    {
        var root = new Uri(collection.Url);
        var answer = await SendAsync(collection.Account!, Report, root, 1, body, ct);
        EnsureSuccess(answer);
        var found = new List<DavResource>();
        foreach (var entry in Parse(answer))
        {
            if (entry[data]?.Value is { Length: > 0 } content && NameIn(root, entry.Address) is { } name)
            {
                found.Add(new DavResource(name, entry[Dav + "getetag"]?.Value.Trim(), content));
            }
        }

        return found;
    }

    private static string? NameIn(Uri collection, Uri resource)
    {
        // Compared without escaping, because servers differ in how they write characters such as @.
        var path = resource.AbsolutePath;
        var slash = path.LastIndexOf('/') + 1;
        return Uri.UnescapeDataString(path[..slash]) == Uri.UnescapeDataString(collection.AbsolutePath)
            && IsSafeName(path[slash..]) ? path[slash..] : null;
    }

    /// <summary>Returns nothing when there is no WebDAV at this address.</summary>
    private async Task<IReadOnlyList<Entry>> PropFindAsync(
        DavAccount account, Uri address, int depth, IEnumerable<XName> properties, CancellationToken ct)
    {
        var body = new XElement(Dav + "propfind", new XElement(Dav + "prop", properties.Select(p => new XElement(p))));
        var answer = await SendAsync(account, PropFind, address, depth, body, ct);
        if (answer.Status is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.Gone
            or HttpStatusCode.NotImplemented or HttpStatusCode.BadRequest or HttpStatusCode.OK)
        {
            return [];
        }

        EnsureSuccess(answer);
        return Parse(answer);
    }

    /// <param name="calendar">iCalendar text to store.</param>
    /// <param name="version">The version that must still be there, or an empty text when nothing may be there.</param>
    private async Task<Answer> SendAsync(DavAccount account, HttpMethod method, Uri address, int? depth, XElement? body,
        CancellationToken ct, string? calendar = null, string? version = null)
    {
        var entered = new[] { account.ServerUrl, account.ContactsUrl }.OfType<string>().Select(u => new Uri(u)).ToList();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));
        try
        {
            for (var i = 0; i <= MaxRedirects; i++)
            {
                if (!entered.Exists(e => IsTrusted(e, address)))
                {
                    throw new RuleException($"The server refers to another address: {address.GetLeftPart(UriPartial.Authority)}. "
                        + "If you trust it, enter that address for this account.");
                }

                using var request = new HttpRequestMessage(method, address);
                request.Headers.Authorization = await AuthorizationAsync(account, timeout.Token);
                if (depth is { } d)
                {
                    request.Headers.Add("Depth", d.ToString(CultureInfo.InvariantCulture));
                }

                if (body is not null)
                {
                    request.Content = new StringContent(
                        "<?xml version=\"1.0\" encoding=\"utf-8\"?>" + body.ToString(SaveOptions.DisableFormatting),
                        Encoding.UTF8, "application/xml");
                }

                if (calendar is not null)
                {
                    request.Content = new StringContent(calendar, Encoding.UTF8, "text/calendar");
                }

                if (version is not null)
                {
                    _ = version.Length == 0
                        ? request.Headers.TryAddWithoutValidation("If-None-Match", "*")
                        : request.Headers.TryAddWithoutValidation("If-Match", version);
                }

                if (method == HttpMethod.Get)
                {
                    // Web servers change the version of a compressed answer, and then refuse it when storing.
                    request.Headers.AcceptEncoding.ParseAdd("identity");
                }

                using var client = clients.CreateClient(HttpClientName);
                client.Timeout = Timeout.InfiniteTimeSpan;
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
                {
                    address = new Uri(address, location);
                    continue;
                }

                if (response.StatusCode == HttpStatusCode.Unauthorized && account.LoginId is not null)
                {
                    throw new RuleException("The calendar server refused the sign-in. Sign in again at this account in the portal.");
                }

                // Not through the typed property, which refuses the unquoted versions some servers give.
                var etag = response.Headers.TryGetValues("ETag", out var values) ? values.FirstOrDefault() : null;
                return new Answer(response.StatusCode, address, etag, await ReadAsync(response, timeout.Token));
            }
        }
        catch (Exception ex) when (ex is not RuleException && !ct.IsCancellationRequested)
        {
            throw new RuleException(Describe(ex));
        }

        throw new RuleException("The calendar server keeps referring to other addresses.");
    }

    private async Task<AuthenticationHeaderValue> AuthorizationAsync(DavAccount account, CancellationToken ct) =>
        account.LoginId is { } login
            ? new("Bearer", await tokens.GetAsync(login, ct))
            : new("Basic", Convert.ToBase64String(
                Encoding.UTF8.GetBytes($"{account.Username}:{protector.Unprotect(account.PasswordProtected)}")));

    private async Task<string> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int count;
        while ((count = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + count > _options.MaxResponseBytes)
            {
                throw new RuleException("The answer of the calendar server is too large.");
            }

            buffer.Write(chunk, 0, count);
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static List<Entry> Parse(Answer answer)
    {
        XDocument document;
        try
        {
            // No DTD: that prevents entity attacks and loading of other files.
            using var text = new StringReader(answer.Body.TrimStart('\uFEFF'));
            using var reader = XmlReader.Create(text, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            document = XDocument.Load(reader);
        }
        catch (XmlException)
        {
            throw new RuleException("The calendar server gave an answer that cannot be read.");
        }

        var entries = new List<Entry>();
        foreach (var response in document.Root!.Elements(Dav + "response"))
        {
            if (!Uri.TryCreate(answer.Address, response.Element(Dav + "href")?.Value.Trim(), out var address))
            {
                continue;
            }

            var properties = new Dictionary<XName, XElement>();
            foreach (var property in response.Elements(Dav + "propstat")
                .Where(p => p.Element(Dav + "status")?.Value.Contains(" 200", StringComparison.Ordinal) == true)
                .SelectMany(p => p.Elements(Dav + "prop").Elements()))
            {
                properties[property.Name] = property;
            }

            entries.Add(new Entry(address, properties));
        }

        return entries;
    }

    private static FoundCollection Describe(Entry entry)
    {
        var isContacts = entry.IsA(Card + "addressbook");
        var url = entry.Address.GetLeftPart(UriPartial.Path);
        var name = entry[Dav + "displayname"]?.Value.Replace('/', '-').Replace('\\', '-');
        return new FoundCollection(url.EndsWith('/') ? url : url + "/", AttachmentService.CleanName(
            string.IsNullOrWhiteSpace(name) ? Uri.UnescapeDataString(entry.Address.AbsolutePath.TrimEnd('/')) : name),
            !isContacts && Accepts(entry, "VEVENT"), !isContacts && Accepts(entry, "VTODO"), isContacts);
    }

    /// <summary>A server that does not say what a calendar is for, accepts everything.</summary>
    private static bool Accepts(Entry entry, string component) =>
        entry[Cal + "supported-calendar-component-set"] is not { HasElements: true } set
        || set.Elements(Cal + "comp").Any(c => c.Attribute("name")?.Value == component);

    private static void EnsureSuccess(Answer answer)
    {
        var message = answer.Status switch
        {
            < HttpStatusCode.BadRequest => null,
            HttpStatusCode.Unauthorized => "The calendar server refused the user name or password.",
            HttpStatusCode.Forbidden => "The calendar server does not allow this.",
            HttpStatusCode.NotFound or HttpStatusCode.Gone => "This calendar no longer exists on the server.",
            HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict =>
                "The item was changed by someone else in the meantime. Read it again first.",
            HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => "The calendar server is too busy. Try again later.",
            _ => $"The calendar server rejected the request (status {(int)answer.Status}).",
        };
        if (message is not null)
        {
            throw new RuleException(message);
        }
    }

    internal static string Stamp(DateTime utc) => utc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

    internal static string Describe(Exception exception) => exception switch
    {
        SecretUnreadableException => exception.Message,
        OperationCanceledException => "The calendar server did not answer in time.",
        HttpRequestException { InnerException: AuthenticationException } =>
            "No secure connection: the certificate of the calendar server is not trusted.",
        HttpRequestException or IOException => "The calendar server could not be reached. Check the address.",
        _ => "Unexpected error while talking to the calendar server.",
    };
}
