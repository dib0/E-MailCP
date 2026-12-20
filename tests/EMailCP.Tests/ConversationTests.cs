using EMailCP.Core.Mail;
using static EMailCP.Tests.CalendarReadTests;

namespace EMailCP.Tests;

public sealed class ConversationTests
{
    private static Task<Guid> AddAsync(CoreFixture fixture, Guid account, string id, string? references, int hour) =>
        fixture.AddMessageAsync(account, id, m =>
        {
            (m.InternetMessageId, m.References) = (id, references);
            m.ReceivedUtc = fixture.Clock.Now.UtcDateTime.Date.AddHours(hour);
        });

    private static async Task<(int Total, string Subjects)?> GetAsync(CoreFixture fixture, Guid user, Guid id) =>
        await fixture.Get<MailQueryService>().ConversationAsync(user, id, fixture.Ct) is { } found
            ? (found.Total, string.Join(' ', found.Items.Select(m => m.Subject))) : null;

    [Fact]
    public async Task Finds_everything_connected_by_replies()
    {
        await using var fixture = await CoreFixture.CreateAsync();
        var account = await fixture.AddAccountAsync(CoreFixture.Input());
        var privateInput = CoreFixture.Input();
        privateInput.DisplayName = "Private";
        var other = await fixture.AddAccountAsync(privateInput);

        // "gone" is no longer in the cache, but both replies to it belong together.
        var first = await AddAsync(fixture, account, "a", "gone", 1);
        var second = await AddAsync(fixture, account, "b", "gone a", 2);
        await AddAsync(fixture, account, "c", "gone", 3);
        await AddAsync(fixture, account, "d", "c b", 4);
        var loose = await AddAsync(fixture, account, "x", null, 5);
        await AddAsync(fixture, other, "e", "a", 6);

        Assert.Equal((4, "a b c d"), await GetAsync(fixture, fixture.UserId, first));
        Assert.Equal((4, "a b c d"), await GetAsync(fixture, fixture.UserId, second));
        Assert.Equal((1, "x"), await GetAsync(fixture, fixture.UserId, loose));
        Assert.Null(await GetAsync(fixture, fixture.UserId, Guid.NewGuid()));
        Assert.Null(await GetAsync(fixture, await fixture.AddUserAsync("eve"), first));
    }

    [Fact]
    public async Task Messages_without_an_id_are_not_connected()
    {
        await using var fixture = await CoreFixture.CreateAsync();
        var account = await fixture.AddAccountAsync(CoreFixture.Input());
        var one = await fixture.AddMessageAsync(account, "one", m => m.InternetMessageId = null);
        await fixture.AddMessageAsync(account, "two", m => m.InternetMessageId = null);
        Assert.Equal((1, "one"), await GetAsync(fixture, fixture.UserId, one));
    }

    [Fact]
    public async Task Long_conversation_shows_the_latest_messages()
    {
        await using var fixture = await CoreFixture.CreateAsync();
        var account = await fixture.AddAccountAsync(CoreFixture.Input());
        var first = await AddAsync(fixture, account, "m0", null, 0);
        for (var i = 1; i < 30; i++)
        {
            await AddAsync(fixture, account, $"m{i}", "m0", i);
        }

        var (total, subjects) = (await GetAsync(fixture, fixture.UserId, first))!.Value;
        Assert.Equal((30, "m5", "m29"), (total, subjects.Split(' ')[0], subjects.Split(' ')[^1]));
    }

    [Fact]
    public async Task Client_reads_a_conversation()
    {
        using var portal = new PortalFixture();
        var browser = await portal.SignedInAsync();
        var account = await portal.AddAccountAsync("bas", CoreFixture.Input());
        var id = await portal.InScopeAsync<Core.Data.AppDbContext, Guid>(async db =>
        {
            var message = new Core.Data.CachedMessage
            {
                Id = Guid.NewGuid(), MailAccountId = account, RemoteId = "1", Subject = "Long", ReceivedUtc = DateTime.UtcNow, Body = new string('a', 4001),
            };
            db.Messages.Add(message);
            await db.SaveChangesAsync();
            return message.Id;
        });
        await using var client = await portal.ConnectAsync(browser);

        var message = (await CallAsync(client, "get_conversation", new() { ["messageId"] = id.ToString() })).GetProperty("messages")[0];
        Assert.Equal(4000, message.GetProperty("body").GetString()!.Length);
        Assert.True(message.GetProperty("bodyCut").GetBoolean());
        Assert.Contains("does not exist", await ErrorAsync(client, "get_conversation",
            new() { ["messageId"] = Guid.NewGuid().ToString() }), StringComparison.Ordinal);
    }
}
