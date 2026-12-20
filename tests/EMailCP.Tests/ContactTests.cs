using EMailCP.Core.Data;
using EMailCP.Core.Dav;
using EMailCP.Core.Mail;
using EMailCP.Tests.Fakes;
using Microsoft.EntityFrameworkCore;
using static EMailCP.Tests.CalendarReadTests;

namespace EMailCP.Tests;

public sealed class ContactTests
{
    private const string Ann =
        "BEGIN:VCARD\r\nVERSION:3.0\r\nFN:Ann de Vries\r\nN:Vries;Ann;;Dr.;\r\nORG:Example\\, Inc.;Sales\r\nTITLE:Manager\r\n"
        + "item1.EMAIL;TYPE=\"INTERNET,work\":ann@example.org\r\nEMAIL:ann@home.example\r\nTEL;TYPE=CELL;X=\"a:b\":+31 6 1234\r\n"
        + "ADR;TYPE=home:;;Street 1;Utrecht;;3500 AA;Netherlands\r\nBDAY:1980-02-03\r\nNOTE:Likes\\ncoffee and a long\r\n  walk\r\n"
        + "PHOTO;ENCODING=b:AAAA\r\nEND:VCARD\r\n";

    private static async Task<FakeDavServer> ServerAsync()
    {
        var server = await FakeDavServer.StartAsync();
        server.Books["people"] = new("People", "addressbook");
        Add(server, "ann.vcf", Ann);
        return server;
    }

    private static void Add(FakeDavServer server, string name, string card) => server.Books["people"].Items[name] = new(card, "\"1\"");

    private static async Task<Guid> SaveAsync(CoreFixture fixture, DavAccountInput input, Guid? id = null)
    {
        var (saved, errors) = await fixture.Get<DavAccountService>().SaveAsync(fixture.UserId, id, input, fixture.Ct);
        Assert.Empty(errors);
        return saved!.Value;
    }

    private static Task ShareAsync(CoreFixture fixture) =>
        fixture.Db.DavCollections.Where(c => c.HasContacts).ExecuteUpdateAsync(s => s.SetProperty(c => c.ReadEnabled, true));

    [Fact]
    public void Card_is_read()
    {
        var contact = VCard.TryParse(Ann)!;
        Assert.Equal(("Ann de Vries", "Example, Inc., Sales", "Manager", "1980-02-03", "Likes\ncoffee and a long walk"),
            (contact.Name, contact.Organization, contact.JobTitle, contact.Birthday, contact.Note));
        Assert.Equal([new("work", "ann@example.org"), new("", "ann@home.example")], contact.Emails);
        Assert.Equal(new("cell", "+31 6 1234"), Assert.Single(contact.Phones));
        Assert.Equal(new("home", "Street 1, Utrecht, 3500 AA, Netherlands"), Assert.Single(contact.Addresses));
    }

    [Theory]
    [InlineData("BEGIN:VCARD\nN:Vries;Ann;;Dr.;\nTEL;VALUE=uri:tel:+31-6\nEND:VCARD", "Dr. Ann Vries")]
    [InlineData("BEGIN:VCARD\nORG:Shop\nEMAIL:\nno colon\n:x\nEND:VCARD", "Shop")]
    [InlineData("BEGIN:VCARD\nFN:Ends with \\", "Ends with \\")]
    [InlineData(" nonsense", null)]
    [InlineData("", null)]
    public void Unusual_cards_are_read_as_far_as_possible(string card, string? name) => Assert.Equal(name, VCard.TryParse(card)?.Name);

    [Fact]
    public async Task Address_books_start_hidden_and_stay_read_only()
    {
        await using var server = await ServerAsync();
        await using var fixture = await CoreFixture.CreateAsync();
        var id = await SaveAsync(fixture, DavAccountTests.Input(server.Url));
        var reader = fixture.Get<ContactReader>();
        Assert.False(await reader.AnyAsync(fixture.UserId, fixture.Ct));
        Assert.Equal(0, (await reader.SearchAsync(fixture.UserId, null, 25, fixture.Ct)).Total);

        // Address books are not calendars, and a forged form does not make them writable.
        var input = DavAccountInput.From((await fixture.Get<DavAccountService>().FindAsync(fixture.UserId, id, fixture.Ct))!);
        var book = input.Collections.Single(c => c.IsContacts);
        (book.ReadEnabled, book.WriteEnabled) = (true, true);
        await SaveAsync(fixture, input, id);
        var stored = await fixture.Db.DavCollections.AsNoTracking().SingleAsync(c => c.HasContacts);
        Assert.True(stored is { ReadEnabled: true, WriteEnabled: false, HasEvents: false, HasTasks: false });
        Assert.DoesNotContain(await fixture.Get<CalendarReader>().CalendarsAsync(fixture.UserId, fixture.Ct), c => c.HasContacts);
        Assert.True(await reader.AnyAsync(fixture.UserId, fixture.Ct));
        Assert.False(await reader.AnyAsync(await fixture.AddUserAsync("eve"), fixture.Ct));

        // A server that fails on contacts must not make the user choose everything again.
        server.Intercept = c =>
        {
            c.Response.StatusCode = 500;
            return Task.FromResult(c.Request.Path.StartsWithSegments("/dav/card", StringComparison.Ordinal));
        };
        Assert.Null(await fixture.Get<DavAccountService>().RefreshAsync(fixture.UserId, id, fixture.Ct));
        Assert.True((await fixture.Db.DavCollections.AsNoTracking().SingleAsync(c => c.HasContacts)).ReadEnabled);
        Assert.Contains("500", Assert.Single((await reader.SearchAsync(fixture.UserId, null, 25, fixture.Ct)).Problems), StringComparison.Ordinal);
        server.Intercept = null;
        server.Books.Clear();
        Assert.Null(await fixture.Get<DavAccountService>().RefreshAsync(fixture.UserId, id, fixture.Ct));
        Assert.False(await fixture.Db.DavCollections.AnyAsync(c => c.HasContacts));
    }

    [Fact]
    public async Task Search_looks_at_all_details()
    {
        await using var server = await ServerAsync();
        for (var i = 0; i < 150; i++)
        {
            Add(server, $"p{i}.vcf", $"BEGIN:VCARD\nFN:Person {i:000}\nEND:VCARD");
        }

        Add(server, "bad.vcf", "nonsense");
        await using var fixture = await CoreFixture.CreateAsync(new() { ["Calendar:MaxContacts"] = "152" });
        await SaveAsync(fixture, DavAccountTests.Input(server.Url));
        await ShareAsync(fixture);
        Task<ContactResult> Search(string? text, int limit = 25) =>
            fixture.Get<ContactReader>().SearchAsync(fixture.UserId, text, limit, fixture.Ct);

        foreach (var text in new[] { "ANN vries", "ann@home", "utrecht", "1234", "coffee", "sales manager" })
        {
            var found = Assert.Single((await Search(text)).Contacts);
            Assert.Equal(("Ann de Vries", "People"), (found.Name, found.AddressBook));
        }

        var all = await Search(null, 0);
        Assert.Equal((151, "Ann de Vries"), (all.Total, Assert.Single(all.Contacts).Name));
        Assert.Empty(all.Problems);
        Add(server, "one-more.vcf", "BEGIN:VCARD\nFN:Zoe\nEND:VCARD");
        Assert.Contains("only 152 of the 153", Assert.Single((await Search(null)).Problems), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Contacts_may_be_on_another_server()
    {
        await using var calendars = await FakeDavServer.StartAsync();
        await using var people = await ServerAsync();
        await using var fixture = await CoreFixture.CreateAsync();
        var service = fixture.Get<DavAccountService>();
        var input = DavAccountTests.Input(calendars.Url);
        var id = await SaveAsync(fixture, input);

        // The password goes to that server too, so it must be entered again.
        (input.ContactsUrl, input.Password) = (people.Url + "/dav/", null);
        Assert.Equal("Password", Assert.Single((await service.SaveAsync(fixture.UserId, id, input, fixture.Ct)).Errors).Field);
        input.Password = FakeServer.Password;
        await SaveAsync(fixture, input, id);
        await ShareAsync(fixture);
        Assert.Equal(1, (await fixture.Get<ContactReader>().SearchAsync(fixture.UserId, "ann", 25, fixture.Ct)).Total);

        people.Books.Clear();
        Assert.Contains("No address books", await service.RefreshAsync(fixture.UserId, id, fixture.Ct), StringComparison.Ordinal);
        input.ContactsUrl = "http://example.com";
        Assert.Equal("ContactsUrl", Assert.Single((await service.SaveAsync(fixture.UserId, id, input, fixture.Ct)).Errors).Field);
        (input.ContactsUrl, input.Password) = ("", null);
        await SaveAsync(fixture, input, id);
        Assert.False(await fixture.Db.DavCollections.AnyAsync(c => c.HasContacts));
    }

    [Fact]
    public async Task Client_reads_contacts_only_with_permission()
    {
        await using var server = await ServerAsync();
        Add(server, "note.vcf", "BEGIN:VCARD\nFN:Noted\nNOTE:" + new string('n', 2000) + "\nEND:VCARD");
        using var portal = new PortalFixture();
        var browser = await portal.SignedInAsync();
        var userId = await portal.UserIdAsync("bas");
        var (id, _) = await portal.InScopeAsync<DavAccountService, (Guid?, IReadOnlyList<FieldError>)>(s =>
            s.SaveAsync(userId, null, DavAccountTests.Input(server.Url), default));
        Assert.Contains("People (contacts)", await browser.TextAsync("/Calendars"), StringComparison.Ordinal);
        Assert.Contains("People (contacts)", await browser.TextAsync($"/Calendars/Edit/{id}"), StringComparison.Ordinal);
        await portal.InScopeAsync<AppDbContext, int>(db => db.DavCollections.ExecuteUpdateAsync(s => s.SetProperty(c => c.ReadEnabled, true)));

        await using var reader = await portal.ConnectAsync(browser, name: "Reader", allow: "allow_calendar");
        Assert.DoesNotContain(await reader.ListToolsAsync(), t => t.Name == "search_contacts");
        Assert.Contains("permission", await ErrorAsync(reader, "search_contacts", []), StringComparison.Ordinal);
        await using var client = await portal.ConnectAsync(browser, name: "People", allow: "allow_contacts");
        Assert.Contains(await client.ListToolsAsync(), t => t.Name == "search_contacts");
        var found = (await CallAsync(client, "search_contacts", new() { ["text"] = "ann" })).GetProperty("contacts")[0];
        Assert.Equal("ann@example.org", found.GetProperty("emails")[0].GetProperty("value").GetString());
        var note = (await CallAsync(client, "search_contacts", new() { ["text"] = "noted" })).GetProperty("contacts")[0].GetProperty("note").GetString()!;
        Assert.Equal(1003, note.Length);
    }
}
