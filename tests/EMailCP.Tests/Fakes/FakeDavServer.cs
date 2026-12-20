using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace EMailCP.Tests.Fakes;

/// <summary>A small calendar server on localhost, so the tests use real HTTP. It behaves like common servers do.</summary>
public sealed class FakeDavServer : IAsyncDisposable
{
    private static readonly XNamespace D = "DAV:";
    private static readonly XNamespace C = "urn:ietf:params:xml:ns:caldav";
    private static readonly XNamespace V = "urn:ietf:params:xml:ns:carddav";
    private readonly WebApplication _app;
    private int _version;

    public sealed record Item(string Content, string ETag);

    public sealed class Folder(string name, string type)
    {
        public string Name { get; set; } = name;
        public string Type { get; } = type;
        public string[] Components { get; set; } = ["VEVENT"];
        public ConcurrentDictionary<string, Item> Items { get; } = new();
    }

    private FakeDavServer(WebApplication app) => _app = app;

    public static async Task<FakeDavServer> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var server = new FakeDavServer(builder.Build());
        server._app.Run(server.HandleAsync);
        await server._app.StartAsync();
        return server;
    }

    public string Url => _app.Urls.Single();

    /// <summary>Path of the collection, without slashes, to its content.</summary>
    public ConcurrentDictionary<string, Folder> Folders { get; } = new()
    {
        ["work"] = new Folder("Work", "calendar"),
        ["home"] = new Folder("Home", "calendar"),
    };

    /// <summary>Address books. A server without them does not mention them.</summary>
    public ConcurrentDictionary<string, Folder> Books { get; } = new();

    public ConcurrentQueue<(string Method, string Path, string Body)> Requests { get; } = new();

    /// <summary>Takes over a request when it returns true.</summary>
    public Func<HttpContext, Task<bool>>? Intercept { get; set; }

    public bool HideETags { get; set; }

    public Item Put(string folder, string name, string content)
    {
        var item = new Item(content.ReplaceLineEndings("\r\n"), $"\"v{Interlocked.Increment(ref _version)}\"");
        Folders[folder].Items[name] = item;
        return item;
    }

    private async Task HandleAsync(HttpContext context)
    {
        var request = context.Request;
        using var reader = new StreamReader(request.Body);
        var body = await reader.ReadToEndAsync();
        Requests.Enqueue((request.Method, request.Path, body));
        var expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{FakeServer.User}:{FakeServer.Password}"));
        if (Intercept is not null && await Intercept(context))
        {
            return;
        }

        if (request.Headers.Authorization != expected
            && !request.Headers.Authorization.ToString().StartsWith("Bearer " + FakeServer.Token, StringComparison.Ordinal))
        {
            context.Response.StatusCode = 401;
            return;
        }

        var path = request.Path.Value!;
        var parts = path.Trim('/').Split('/');
        if (path is "/.well-known/caldav" or "/.well-known/carddav")
        {
            context.Response.Redirect("/dav/", permanent: true);
        }
        else if (request.Method == "PROPFIND")
        {
            await PropFindAsync(context, path);
        }
        else if (parts is ["dav", "card", var book] && request.Method == "REPORT" && Books.TryGetValue(book, out var cards))
        {
            await AnswerAsync(context, XDocument.Parse(body).Descendants(D + "href").Select(h => h.Value)
                .Where(h => cards.Items.ContainsKey(h.Split('/')[^1]))
                .Select(h => Response(h, new XElement(V + "address-data", cards.Items[h.Split('/')[^1]].Content))).ToArray());
        }
        else if (parts is ["dav", "cal", var folder, ..] && Folders.TryGetValue(folder, out var found))
        {
            await (request.Method switch
            {
                "REPORT" => QueryAsync(context, path, found, body),
                _ => ItemAsync(context, found, parts[^1], body),
            });
        }
        else
        {
            context.Response.StatusCode = 404;
        }
    }

    private async Task PropFindAsync(HttpContext context, string path)
    {
        switch (path)
        {
            case "/dav/":
                await AnswerAsync(context, Response(path, new XElement(D + "current-user-principal", new XElement(D + "href", "/dav/me/"))));
                break;
            case "/dav/me/":
                await AnswerAsync(context, Response(path, new XElement(C + "calendar-home-set", new XElement(D + "href", "/dav/cal/")),
                    Books.IsEmpty ? new XElement(D + "x") : new XElement(V + "addressbook-home-set", new XElement(D + "href", "/dav/card/"))));
                break;
            case "/dav/card/":
                await AnswerAsync(context, Books.Select(b => Response($"/dav/card/{b.Key}/", new XElement(D + "displayname", b.Value.Name),
                    new XElement(D + "resourcetype", new XElement(D + "collection"), new XElement(V + "addressbook")))).ToArray());
                break;
            case "/dav/cal/":
                await AnswerAsync(context, Folders.Select(f => Describe(f.Key, f.Value))
                    .Prepend(Response(path, new XElement(D + "resourcetype", new XElement(D + "collection")))).ToArray());
                break;
            default:
                var key = path.Trim('/').Split('/')[^1];
                if (path.StartsWith("/dav/card/", StringComparison.Ordinal) && Books.TryGetValue(key, out var cards))
                {
                    await AnswerAsync(context, cards.Items.Keys.Select(k => path + k).Prepend(path)
                        .Select(h => Response(h, new XElement(D + "getetag", "\"1\""))).ToArray());
                    break;
                }

                if (path.StartsWith("/dav/cal/", StringComparison.Ordinal) && Folders.TryGetValue(key, out var folder))
                {
                    await AnswerAsync(context, Describe(key, folder));
                }
                else
                {
                    context.Response.StatusCode = 404;
                }

                break;
        }
    }

    private static XElement Describe(string key, Folder folder) => Response($"/dav/cal/{key}/",
        new XElement(D + "resourcetype", new XElement(D + "collection"), new XElement(C + folder.Type)),
        new XElement(D + "displayname", folder.Name),
        new XElement(C + "supported-calendar-component-set",
            folder.Components.Select(c => new XElement(C + "comp", new XAttribute("name", c)))));

    /// <summary>Like many servers it only filters on the kind of component, and leaves the rest to the client.</summary>
    private async Task QueryAsync(HttpContext context, string path, Folder folder, string body)
    {
        var kind = XDocument.Parse(body).Descendants(C + "comp-filter").Last().Attribute("name")!.Value;
        await AnswerAsync(context, folder.Items.Where(i => i.Value.Content.Contains("BEGIN:" + kind, StringComparison.Ordinal))
            .Select(i => Response(path + i.Key,
                new XElement(D + "getetag", i.Value.ETag), new XElement(C + "calendar-data", i.Value.Content))).ToArray());
    }

    private async Task ItemAsync(HttpContext context, Folder folder, string name, string body)
    {
        var (request, response) = (context.Request, context.Response);
        var exists = folder.Items.TryGetValue(name, out var item);
        if (request.Method is "PUT" or "DELETE"
            && ((request.Headers.IfNoneMatch == "*" && exists)
                || (request.Headers.IfMatch.Count > 0 && request.Headers.IfMatch != item?.ETag)))
        {
            response.StatusCode = (int)HttpStatusCode.PreconditionFailed;
            return;
        }

        switch (request.Method)
        {
            case "GET" when exists:
                if (!HideETags)
                {
                    response.Headers.ETag = item!.ETag;
                }

                await response.WriteAsync(item!.Content);
                break;
            case "PUT":
                var key = Folders.Single(f => f.Value == folder).Key;
                response.Headers.ETag = Put(key, name, body).ETag;
                response.StatusCode = exists ? 204 : 201;
                break;
            case "DELETE" when exists:
                folder.Items.TryRemove(name, out _);
                response.StatusCode = 204;
                break;
            default:
                response.StatusCode = 404;
                break;
        }
    }

    private static XElement Response(string href, params XElement[] properties) => new(D + "response",
        new XElement(D + "href", href),
        new XElement(D + "propstat", new XElement(D + "prop", properties), new XElement(D + "status", "HTTP/1.1 200 OK")),
        new XElement(D + "propstat", new XElement(D + "prop", new XElement(D + "owner")), new XElement(D + "status", "HTTP/1.1 404 Not Found")));

    private static async Task AnswerAsync(HttpContext context, params XElement[] responses)
    {
        context.Response.StatusCode = 207;
        context.Response.ContentType = "application/xml; charset=utf-8";
        await context.Response.WriteAsync(new XDocument(new XElement(D + "multistatus", responses)).ToString());
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();
}
