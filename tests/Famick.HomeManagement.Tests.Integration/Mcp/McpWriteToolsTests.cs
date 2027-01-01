using System.Text.Json;
using Famick.HomeManagement.Core.Configuration;
using Famick.HomeManagement.Core.DTOs.ShoppingLists;
using Famick.HomeManagement.Core.Exceptions;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Core.Scheduling;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.Services;
using Famick.HomeManagement.Mcp;
using Famick.HomeManagement.TestSupport.Containers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Moq;

namespace Famick.HomeManagement.Tests.Integration.Mcp;

/// <summary>
/// What each write tool changes and answers, over the real endpoint, services and database.
/// </summary>
[Collection(McpCollection.Name)]
public class McpWriteToolsTests
{
    private static readonly string[] WriteTools =
    [
        "add_to_shopping_list", "check_off_shopping_item", "add_stock", "consume_stock", "mark_opened", "complete_chore",
        "skip_chore", "add_todo", "complete_todo", "add_meal_to_plan", "create_calendar_event"
    ];

    /// <summary>The time zone a household has unless it sets another.</summary>
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    private readonly PostgresContainerFixture _fixture;
    private readonly McpSeed _seed;

    public McpWriteToolsTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
        _seed = new McpSeed(fixture);
    }

    private static DateOnly Today => HouseholdTimeZone.LocalDate(DateTime.UtcNow, Zone);

    [Fact]
    public async Task Only_a_token_that_may_write_gets_the_write_tools()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var member = await _seed.HouseholdAsync();
        var reads = await _seed.TokenAsync(member);
        var writes = await _seed.TokenAsync(member, allowWrite: true);

        (await host.ToolNamesAsync(reads.Token)).Should().NotIntersectWith(WriteTools);
        var tools = (await host.ToolsAsync(writes.Token)).EnumerateArray()
            .Where(t => !(t.TryGetProperty("annotations", out var hints) && hints.GetProperty("readOnlyHint").GetBoolean()))
            .ToDictionary(t => t.GetProperty("name").GetString()!);

        tools.Keys.Should().BeEquivalentTo(WriteTools.Append("probe_write"));
        tools.Remove("probe_write");
        tools.Values.Should().AllSatisfy(t =>
        {
            t.GetProperty("annotations").GetProperty("openWorldHint").GetBoolean().Should().BeFalse();
            t.GetProperty("title").GetString().Should().NotBeNullOrEmpty();
            t.GetProperty("description").GetString().Should().NotBeNullOrEmpty();
        });
        WithHint("destructiveHint").Should().Equal("consume_stock");
        WithHint("idempotentHint").Should().BeEquivalentTo("check_off_shopping_item", "complete_todo");

        // Only what an assistant has to fill in: nothing the server supplies shows as an argument
        Arguments("add_to_shopping_list").Should().BeEquivalentTo("shoppingListId", "name", "productId", "amount", "note");
        Arguments("check_off_shopping_item").Should().BeEquivalentTo("itemId", "checkedOff");
        Arguments("add_stock").Should().BeEquivalentTo("productId", "amount", "bestBefore");
        Arguments("consume_stock").Should().BeEquivalentTo("productId", "amount", "all", "spoiled");
        Arguments("mark_opened").Should().BeEquivalentTo("productId");
        Arguments("complete_chore").Should().BeEquivalentTo("choreId");
        Arguments("skip_chore").Should().BeEquivalentTo("choreId");
        Arguments("add_todo").Should().BeEquivalentTo("title", "reason");
        Arguments("complete_todo").Should().BeEquivalentTo("todoId");
        Arguments("add_meal_to_plan").Should().BeEquivalentTo("date", "mealType", "meal");
        Arguments("create_calendar_event").Should().BeEquivalentTo(
            "title", "start", "end", "location", "description", "reminderMinutesBefore");

        IEnumerable<string> WithHint(string hint) =>
            tools.Where(t => t.Value.GetProperty("annotations").GetProperty(hint).GetBoolean()).Select(t => t.Key);
        IEnumerable<string> Arguments(string tool) =>
            tools[tool].GetProperty("inputSchema").GetProperty("properties").EnumerateObject().Select(p => p.Name);
    }

    [Fact]
    public async Task Without_write_access_a_call_changes_nothing()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var member = await _seed.HouseholdAsync();
        var reads = await _seed.TokenAsync(member);
        var writes = await _seed.TokenAsync(member, allowWrite: true);

        await host.CallAsync(reads.Token, "add_todo", new { title = "From a token that only reads" });
        await host.ReadAsync(writes.Token, "add_todo", new { title = "As an Editor" });
        await _seed.ChangeAsync(async db =>
            (await db.UserRoles.SingleAsync(r => r.UserId == member.UserId)).Role = Role.Viewer);
        await host.CallAsync(writes.Token, "add_todo", new { title = "As a Viewer" });

        await using var db = _seed.Context(member);
        (await db.TodoItems.Select(t => t.Description).ToListAsync()).Should().Equal("As an Editor");
        (await db.McpChanges.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Another_households_records_are_not_found_or_changed()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var ours = await _seed.HouseholdAsync();
        var theirs = await _seed.HouseholdAsync();
        var token = await _seed.TokenAsync(ours, allowWrite: true);
        var item = Item(theirs);
        var chore = Chore(theirs);
        var todo = Todo(theirs);
        Guid product = default, theirList = default, ourList = default;
        await _seed.ChangeAsync(async db =>
        {
            theirList = item.ShoppingListId = await ListIdAsync(db, theirs);
            ourList = await ListIdAsync(db, ours);
            var shelf = new Shelf(db, theirs.TenantId);
            var milk = shelf.Product("Milk");
            shelf.Stock(milk, 3);
            product = milk.Id;
            db.AddRange(item, chore, todo);
        });

        (string Tool, object Arguments)[] calls =
        [
            ("add_to_shopping_list", new { shoppingListId = theirList, name = "Eggs" }),
            ("add_to_shopping_list", new { shoppingListId = ourList, productId = product }),
            ("check_off_shopping_item", new { itemId = item.Id }),
            ("add_stock", new { productId = product }),
            ("consume_stock", new { productId = product, all = true }),
            ("mark_opened", new { productId = product }),
            ("complete_chore", new { choreId = chore.Id }),
            ("skip_chore", new { choreId = chore.Id }),
            ("complete_todo", new { todoId = todo.Id })
        ];
        foreach (var (tool, arguments) in calls)
        {
            (await host.RefusalAsync(token.Token, tool, arguments)).Should().StartWith("There's no ", tool);
        }

        await using var db = _seed.Context(theirs);
        var shopping = await db.ShoppingListItems.SingleAsync();
        shopping.IsPurchased.Should().BeFalse();
        var stock = await db.Stock.SingleAsync();
        (stock.Amount, stock.Open).Should().Be((3, false));
        (await db.ChoresLog.AnyAsync()).Should().BeFalse();
        (await db.TodoItems.SingleAsync()).IsCompleted.Should().BeFalse();
        await using var our = _seed.Context(ours);
        (await our.ShoppingListItems.AnyAsync()).Should().BeFalse();
        (await our.McpChanges.AnyAsync()).Should().BeFalse("nothing was changed");
    }

    [Fact]
    public async Task Each_change_is_kept_with_the_credential_and_the_record()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var member = await _seed.HouseholdAsync();
        var token = await _seed.TokenAsync(member, allowWrite: true);
        var other = await _seed.HouseholdAsync();
        await SeedChangeAsync(member, McpChangeLog.Kept + TimeSpan.FromDays(1));
        await SeedChangeAsync(member, McpChangeLog.Kept - TimeSpan.FromDays(1));
        await SeedChangeAsync(other, McpChangeLog.Kept + TimeSpan.FromDays(1));

        var todo = await host.ReadAsync(token.Token, "add_todo", new { title = "Private words" });
        await host.RefusalAsync(token.Token, "complete_todo", new { todoId = Guid.NewGuid() });

        await using var db = _seed.Context(member);
        var changes = await db.McpChanges.OrderBy(c => c.CreatedAt).ToListAsync();
        changes.Should().HaveCount(2, "one is too old to keep, and a refused call changed nothing");
        changes[1].Should().BeEquivalentTo(new
        {
            member.TenantId, member.UserId, CredentialId = token.Details.Id, Tool = "add_todo", RecordType = "TodoItem",
            RecordId = todo.GetProperty("todoId").GetGuid()
        });
        await using var theirs = _seed.Context(other);
        (await theirs.McpChanges.CountAsync()).Should().Be(1, "clearing old changes stays in the household");
        host.Logs.Lines.Should().Contain(l => l.StartsWith($"MCP credential {token.Details.Id} changed TodoItem"));
        host.Logs.Lines.Should().NotContain(l => l.StartsWith("MCP") && l.Contains("Private words"));

        async Task SeedChangeAsync(Member by, TimeSpan ago)
        {
            var id = Guid.NewGuid();
            await _seed.ChangeAsync(db =>
            {
                db.McpChanges.Add(new McpChange
                {
                    Id = id, TenantId = by.TenantId, UserId = by.UserId, CredentialId = Guid.NewGuid(),
                    Tool = "add_todo", RecordType = "TodoItem", RecordId = Guid.NewGuid()
                });
                return Task.CompletedTask;
            });
            // Saving stamps it with the time now
            await _seed.ChangeAsync(db => db.McpChanges.Where(c => c.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.CreatedAt, DateTime.UtcNow - ago)));
        }
    }

    [Fact]
    public async Task Adding_to_a_shopping_list_uses_the_product_or_makes_one()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var member = await _seed.HouseholdAsync();
        var token = (await _seed.TokenAsync(member, allowWrite: true)).Token;
        Guid list = default, milk = default;
        await _seed.ChangeAsync(async db =>
        {
            list = await ListIdAsync(db, member);
            milk = new Shelf(db, member.TenantId).Product("Milk").Id;
        });

        var byName = await host.ReadAsync(token, "add_to_shopping_list", new { shoppingListId = list, name = " milk ", amount = 2, note = "Oat" });
        var byId = await host.ReadAsync(token, "add_to_shopping_list", new { shoppingListId = list, productId = milk });
        await host.ReadAsync(token, "add_to_shopping_list", new { shoppingListId = list, name = "Birthday candles" });

        byName.GetProperty("leftToBuy").GetDecimal().Should().Be(2);
        byName.GetProperty("note").GetString().Should().Be("Oat");
        byId.GetProperty("name").GetString().Should().Be("Milk");
        await using var db = _seed.Context(member);
        (await db.ShoppingListItems.Where(i => i.ProductId == milk).CountAsync()).Should().Be(2);
        (await db.Products.Select(p => p.Name).ToListAsync()).Should().BeEquivalentTo("Milk", "Birthday candles");
    }

    [Fact]
    public async Task Checking_off_twice_leaves_it_checked_off()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var member = await _seed.HouseholdAsync();
        var token = (await _seed.TokenAsync(member, allowWrite: true)).Token;
        var item = Item(member);
        await _seed.ChangeAsync(async db =>
        {
            item.ShoppingListId = await ListIdAsync(db, member);
            db.Add(item);
        });

        await host.ReadAsync(token, "check_off_shopping_item", new { itemId = item.Id });
        var again = await host.ReadAsync(token, "check_off_shopping_item", new { itemId = item.Id });
        again.GetProperty("checkedOff").GetBoolean().Should().BeTrue();
        again.GetProperty("leftToBuy").GetDecimal().Should().Be(0);

        var back = await host.ReadAsync(token, "check_off_shopping_item", new { itemId = item.Id, checkedOff = false });
        back.GetProperty("checkedOff").GetBoolean().Should().BeFalse();
        back.GetProperty("leftToBuy").GetDecimal().Should().Be(3);
        await using var changed = _seed.Context(member);
        (await changed.McpChanges.CountAsync()).Should().Be(2, "the second call changed nothing");
    }

    [Fact]
    public async Task Variants_already_picked_up_count_towards_what_is_left_to_buy()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var member = await _seed.HouseholdAsync();
        var token = (await _seed.TokenAsync(member, allowWrite: true)).Token;
        var item = Item(member);
        item.ChildPurchasesJson = JsonSerializer.Serialize(
            new[] { new ChildPurchaseEntry { ChildProductId = Guid.NewGuid(), ChildProductName = "Acme 2%", Quantity = 1 } });
        await _seed.ChangeAsync(async db =>
        {
            item.ShoppingListId = await ListIdAsync(db, member);
            db.Add(item);
        });

        (await LeftToBuyAsync(false)).Should().Be(2, "nothing changed");
        (await LeftToBuyAsync(true)).Should().Be(0);
        (await LeftToBuyAsync(false)).Should().Be(2);

        async Task<decimal> LeftToBuyAsync(bool checkedOff) =>
            (await host.ReadAsync(token, "check_off_shopping_item", new { itemId = item.Id, checkedOff }))
            .GetProperty("leftToBuy").GetDecimal();
    }

    [Fact]
    public async Task Opening_stock_keeps_what_was_used_at_the_same_moment()
    {
        var member = await _seed.HouseholdAsync();
        Guid milk = default;
        await _seed.ChangeAsync(db =>
        {
            var shelf = new Shelf(db, member.TenantId);
            var product = shelf.Product("Milk");
            shelf.Stock(product, 5);
            milk = product.Id;
            return Task.CompletedTask;
        });
        await using var opening = _seed.Context(member);
        var entry = await opening.Stock.SingleAsync(s => s.ProductId == milk);
        await _seed.ChangeAsync(db => db.Stock.IgnoreQueryFilters().Where(s => s.Id == entry.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.Amount, 3)));

        var opened = await StockServiceOn(opening, member).OpenUnusedAsync(entry.Id);

        opened.Amount.Should().Be(3);
        await using var saved = _seed.Context(member);
        var after = await saved.Stock.SingleAsync(s => s.Id == entry.Id);
        (after.Open, after.Amount, after.OriginalAmount).Should().Be((true, 3m, 3m));

        await using var late = _seed.Context(member);
        await late.Stock.SingleAsync(s => s.Id == entry.Id);
        await saved.Stock.Where(s => s.Id == entry.Id).ExecuteDeleteAsync();
        await FluentActions.Awaiting(() => StockServiceOn(late, member).OpenUnusedAsync(entry.Id)).Should().ThrowAsync<EntityNotFoundException>();
    }

    [Fact]
    public async Task Stock_goes_up_and_down_and_says_what_is_left()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var member = await _seed.HouseholdAsync();
        var token = (await _seed.TokenAsync(member, allowWrite: true)).Token;
        Guid milk = default, acme = default, rice = default;
        await _seed.ChangeAsync(db =>
        {
            var shelf = new Shelf(db, member.TenantId);
            var parent = shelf.Product("Milk");
            var variant = shelf.Product("Acme 2%", parent: parent);
            shelf.Stock(variant, 2);
            (milk, acme, rice) = (parent.Id, variant.Id, shelf.Product("Rice").Id);
            return Task.CompletedTask;
        });

        InStock(await host.ReadAsync(token, "add_stock", new { productId = rice, amount = 2.5, bestBefore = "2027-03-14" })).Should().Be(2.5m);
        InStock(await host.ReadAsync(token, "consume_stock", new { productId = rice })).Should().Be(1.5m);
        (await host.RefusalAsync(token, "consume_stock", new { productId = rice, amount = 2 })).Should().Contain("only 1.5 Piece of Rice");
        InStock(await host.ReadAsync(token, "consume_stock", new { productId = rice, all = true, spoiled = true })).Should().Be(0);
        (await host.RefusalAsync(token, "consume_stock", new { productId = rice })).Should().Be("There's no Rice at home.");

        // A variant's own stock, and its product's with it
        InStock(await host.ReadAsync(token, "add_stock", new { productId = milk })).Should().Be(3);
        InStock(await host.ReadAsync(token, "add_stock", new { productId = acme })).Should().Be(3);
        InStock(await host.ReadAsync(token, "consume_stock", new { productId = milk })).Should().Be(3);

        await using var db = _seed.Context(member);
        (await db.StockLog.Where(l => l.ProductId == rice).OrderBy(l => l.CreatedAt).Select(l => l.Amount).ToListAsync())
            .Should().Equal(2.5m, -1, -1.5m);
        (await db.StockLog.FirstAsync(l => l.ProductId == rice)).BestBeforeDate
            .Should().Be(new DateTime(2027, 3, 14, 0, 0, 0, DateTimeKind.Utc));

        static decimal InStock(JsonElement result) => result.GetProperty("inStock").GetDecimal();
    }

    [Fact]
    public async Task An_amount_is_not_taken_from_a_variant_counted_in_another_unit()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var member = await _seed.HouseholdAsync();
        var token = (await _seed.TokenAsync(member, allowWrite: true)).Token;
        Guid milk = default, acme = default;
        await _seed.ChangeAsync(db =>
        {
            var shelf = new Shelf(db, member.TenantId);
            var parent = shelf.Product("Milk", unit: "Litre");
            var variant = shelf.Product("Acme 2%", parent: parent, unit: "Millilitre");
            shelf.Stock(variant, 1000);
            (milk, acme) = (parent.Id, variant.Id);
            return Task.CompletedTask;
        });

        (await host.RefusalAsync(token, "consume_stock", new { productId = milk, amount = 1 })).Should().Contain("isn't counted in Litre");
        (await host.ReadAsync(token, "consume_stock", new { productId = acme, amount = 250 })).GetProperty("inStock").GetDecimal().Should().Be(750);
        (await host.ReadAsync(token, "consume_stock", new { productId = milk, all = true })).GetProperty("inStock").GetDecimal().Should().Be(0);
    }

    [Fact]
    public async Task A_completed_turn_goes_to_the_next_member()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var member = await _seed.HouseholdAsync();
        var sam = await _seed.MemberAsync(member.TenantId, firstName: "Sam");
        var chore = Chore(member);
        chore.AssignmentType = "round-robin";
        chore.AssignmentConfig = JsonSerializer.Serialize(new[] { member.UserId, sam.UserId });
        await _seed.ChangeAsync(db => { db.Add(chore); return Task.CompletedTask; });

        var result = await host.ReadAsync(
            (await _seed.TokenAsync(member, allowWrite: true)).Token, "complete_chore", new { choreId = chore.Id });

        result.GetProperty("assignedTo").GetString().Should().StartWith("Sam");
    }

    [Fact]
    public async Task What_expires_first_is_opened_first()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var member = await _seed.HouseholdAsync();
        var token = (await _seed.TokenAsync(member, allowWrite: true)).Token;
        Guid milk = default;
        await _seed.ChangeAsync(db =>
        {
            var shelf = new Shelf(db, member.TenantId);
            var parent = shelf.Product("Milk");
            shelf.Stock(parent, 1, Today.AddDays(9));
            shelf.Stock(shelf.Product("Acme 2%", parent: parent), 2, Today.AddDays(3));
            milk = parent.Id;
            return Task.CompletedTask;
        });

        var first = await host.ReadAsync(token, "mark_opened", new { productId = milk });
        first.GetProperty("name").GetString().Should().Be("Acme 2%");
        first.GetProperty("amount").GetDecimal().Should().Be(2);
        first.GetProperty("bestBefore").GetString().Should().Be(Today.AddDays(3).ToString("yyyy-MM-dd"));
        (await host.ReadAsync(token, "mark_opened", new { productId = milk })).GetProperty("amount").GetDecimal().Should().Be(1);
        (await host.RefusalAsync(token, "mark_opened", new { productId = milk })).Should().Be("All the Milk at home is already open.");
    }

    [Theory]
    [InlineData("complete_chore")]
    [InlineData("skip_chore")]
    public async Task A_chore_moves_on_and_devices_refresh_their_reminders(string tool)
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var member = await _seed.HouseholdAsync();
        var token = (await _seed.TokenAsync(member, allowWrite: true)).Token;
        var chore = Chore(member);
        await _seed.ChangeAsync(db => { db.Add(chore); return Task.CompletedTask; });

        var result = await host.ReadAsync(token, tool, new { choreId = chore.Id });

        result.GetProperty("name").GetString().Should().Be("Vacuum");
        result.GetProperty("overdue").GetBoolean().Should().BeFalse();
        DateOnly.Parse(result.GetProperty("dueDate").GetString()!).Should().BeAfter(Today);
        await using var db = _seed.Context(member);
        var log = await db.ChoresLog.SingleAsync();
        log.Skipped.Should().Be(tool == "skip_chore");
        log.DoneByUserId.Should().Be(tool == "skip_chore" ? null : member.UserId);
        host.Reminders.Verify(r => r.NotifyRemindersChangedAsync(member.TenantId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_finished_to_do_keeps_who_finished_it()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var member = await _seed.HouseholdAsync();
        var other = await _seed.MemberAsync(member.TenantId, firstName: "Sam");
        var todo = Todo(member);
        await _seed.ChangeAsync(db => { db.Add(todo); return Task.CompletedTask; });

        await host.ReadAsync((await _seed.TokenAsync(member, allowWrite: true)).Token, "complete_todo", new { todoId = todo.Id });
        var again = await host.ReadAsync((await _seed.TokenAsync(other, allowWrite: true)).Token, "complete_todo", new { todoId = todo.Id });

        again.GetProperty("completed").GetBoolean().Should().BeTrue();
        await using var db = _seed.Context(member);
        (await db.TodoItems.SingleAsync()).CompletedBy.Should().Be(member.UserId.ToString());
        (await db.McpChanges.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_planned_meal_is_the_saved_one_or_a_note()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var member = await _seed.HouseholdAsync();
        var token = (await _seed.TokenAsync(member, allowWrite: true)).Token;
        var tacos = new Meal { Id = Guid.NewGuid(), TenantId = member.TenantId, Name = "Tacos" };
        await _seed.ChangeAsync(db =>
        {
            db.MealTypes.Add(new MealType { Id = Guid.NewGuid(), TenantId = member.TenantId, Name = "Dinner" });
            db.AddRange(tacos, new Meal { Id = Guid.NewGuid(), TenantId = member.TenantId, Name = "Fish Tacos" });
            return Task.CompletedTask;
        });
        // A Sunday, which ends its week
        var sunday = Today.AddDays(7 - (int)Today.DayOfWeek);

        var saved = await host.ReadAsync(token, "add_meal_to_plan", new { date = sunday, mealType = "dinner", meal = "tacos" });
        var note = await host.ReadAsync(token, "add_meal_to_plan", new { date = sunday, mealType = "Dinner", meal = "Leftovers" });

        saved.GetProperty("mealId").GetGuid().Should().Be(tacos.Id);
        saved.GetProperty("date").GetString().Should().Be(sunday.ToString("yyyy-MM-dd"));
        note.GetProperty("note").GetString().Should().Be("Leftovers");
        (await host.ReadAsync(token, "get_meal_plan", new { date = sunday })).GetProperty("meals").GetArrayLength().Should().Be(2);
        (await host.RefusalAsync(token, "add_meal_to_plan", new { date = sunday, mealType = "Supper", meal = "Soup" }))
            .Should().Be("mealType has to be one of: Dinner.");
    }

    [Theory]
    // The household's own time, in winter and in summer
    [InlineData("2027-01-15T18:30", null, "2027-01-15T23:30:00Z", "2027-01-16T00:30:00Z", false)]
    [InlineData("2027-07-15T18:30", "2027-07-15T20:00:00", "2027-07-15T22:30:00Z", "2027-07-16T00:00:00Z", false)]
    [InlineData("2027-01-15T18:30:00.000", null, "2027-01-15T23:30:00Z", "2027-01-16T00:30:00Z", false)]
    // An offset says which instant is meant
    [InlineData("2027-01-15T18:30:00Z", "2027-01-15T14:30:00-05:00", "2027-01-15T18:30:00Z", "2027-01-15T19:30:00Z", false)]
    // All day, over the night the clocks go forward
    [InlineData("2027-03-14", null, "2027-03-14T05:00:00Z", "2027-03-15T04:00:00Z", true)]
    [InlineData("2027-03-13", "2027-03-15", "2027-03-13T05:00:00Z", "2027-03-16T04:00:00Z", true)]
    public async Task An_event_is_kept_in_the_households_time(string start, string? end, string startUtc, string endUtc, bool allDay)
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var member = await _seed.HouseholdAsync();
        var token = (await _seed.TokenAsync(member, allowWrite: true)).Token;

        var result = await host.ReadAsync(token, "create_calendar_event", new { title = "Trip", start, end, reminderMinutesBefore = 30 });

        result.GetProperty("firstDay").GetString().Should().Be(start[..10]);
        result.GetProperty("lastDay").GetString().Should().Be((end ?? start)[..10]);
        result.GetProperty("allDay").GetBoolean().Should().Be(allDay);
        await using var db = _seed.Context(member);
        var saved = await db.CalendarEvents.Include(e => e.Members).SingleAsync();
        saved.StartTimeUtc.Should().Be(DateTimeOffset.Parse(startUtc).UtcDateTime);
        saved.EndTimeUtc.Should().Be(DateTimeOffset.Parse(endUtc).UtcDateTime);
        saved.ReminderMinutesBefore.Should().Be(30);
        saved.Members.Should().ContainSingle(m => m.UserId == member.UserId && m.ParticipationType == ParticipationType.Involved);
        host.Reminders.Verify(r => r.NotifyRemindersChangedAsync(member.TenantId, It.IsAny<CancellationToken>()), Times.Once);
    }

    public static TheoryData<string, string, string> Refused => new()
    {
        { "add_to_shopping_list", """{"shoppingListId":"LIST"}""", "Give either a name or a productId." },
        { "add_to_shopping_list", """{"shoppingListId":"LIST","name":"Eggs","productId":"PRODUCT"}""", "Give either a name or a productId." },
        { "add_to_shopping_list", """{"shoppingListId":"LIST","name":"Eggs","amount":0}""", "must be greater than 0" },
        { "add_to_shopping_list", """{"shoppingListId":"LIST","name":"LONG"}""", "at most 200 characters" },
        { "add_stock", """{"productId":"PRODUCT","amount":-1}""", "must be greater than 0" },
        { "add_stock", """{"productId":"PRODUCT","amount":1e20}""", "at most 99,999,999,999,999" },
        { "consume_stock", """{"productId":"PRODUCT","amount":0}""", "must be greater than 0" },
        { "consume_stock", """{"productId":"PRODUCT","amount":1,"all":true}""", "not both" },
        { "add_todo", """{"title":"  "}""", "Give a title" },
        { "add_meal_to_plan", """{"date":"2050-01-01","mealType":"Dinner","meal":"Soup"}""", "within a year" },
        { "add_meal_to_plan", """{"date":"TODAY","mealType":"Dinner","meal":"Soup"}""", "no meal types yet" },
        { "create_calendar_event", """{"title":"","start":"2027-01-15"}""", "Event title is required." },
        { "create_calendar_event", """{"title":"Trip","start":"next Tuesday"}""", "start has to be written as" },
        { "create_calendar_event", """{"title":"Trip","start":"2027-01-15","end":"2027-01-16T10:00"}""", "end has to be one too" },
        { "create_calendar_event", """{"title":"Trip","start":"2027-01-15T10:00","end":"2027-01-15T09:00"}""", "End time must be after start time." },
        { "create_calendar_event", """{"title":"Trip","start":"2027-01-15","end":"2027-01-14"}""", "ends before it starts" },
        { "create_calendar_event", """{"title":"Trip","start":"0001-01-01"}""", "within ten years" },
        { "create_calendar_event", """{"title":"Trip","start":"9999-12-31T23:59:59-12:00"}""", "start has to be written as" },
        { "create_calendar_event", """{"title":"Trip","start":"2027-01-15","reminderMinutesBefore":20000}""", "Reminder cannot be more than 7 days" },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task What_the_api_would_refuse_is_refused_with_the_reason(string tool, string arguments, string reason)
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var member = await _seed.HouseholdAsync();
        var token = (await _seed.TokenAsync(member, allowWrite: true)).Token;
        await _seed.ChangeAsync(async db =>
        {
            var shelf = new Shelf(db, member.TenantId);
            var product = shelf.Product("Milk");
            shelf.Stock(product, 1);
            arguments = arguments
                .Replace("LIST", (await ListIdAsync(db, member)).ToString())
                .Replace("PRODUCT", product.Id.ToString())
                .Replace("LONG", new string('x', 201))
                .Replace("TODAY", Today.ToString("yyyy-MM-dd"));
        });

        (await host.RefusalAsync(token, tool, JsonDocument.Parse(arguments).RootElement)).Should().Contain(reason);

        await using var db = _seed.Context(member);
        (await db.McpChanges.AnyAsync()).Should().BeFalse();
        (await db.ShoppingListItems.AnyAsync() || await db.TodoItems.AnyAsync() || await db.CalendarEvents.AnyAsync()
            || await db.MealPlans.AnyAsync()).Should().BeFalse();
        (await db.Stock.SingleAsync()).Amount.Should().Be(1);
    }

    private static StockService StockServiceOn(HomeManagementDbContext db, Member member) => new(
        db, Mock.Of<ITenantProvider>(t => t.TenantId == member.TenantId && t.UserId == member.UserId), Mock.Of<IFileUrlService>(), Options.Create(new NotificationSettings()));

    private static async Task<Guid> ListIdAsync(HomeManagementDbContext db, Member member) =>
        (await db.ShoppingLists.SingleAsync(l => l.TenantId == member.TenantId)).Id;

    private static ShoppingListItem Item(Member member) =>
        new() { Id = Guid.NewGuid(), TenantId = member.TenantId, ProductName = "Apples", Amount = 3 };

    private static Chore Chore(Member member) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = member.TenantId,
        Name = "Vacuum",
        StartDate = HouseholdTimeZone.ToUtc(Today.AddDays(-2), new TimeOnly(18, 30), Zone),
        DueTime = new TimeOnly(18, 30),
        PeriodType = "dynamic-regular",
        PeriodDays = 7,
        NextExecutionAssignedToUserId = member.UserId
    };

    private static TodoItem Todo(Member member) => new()
    {
        Id = Guid.NewGuid(), TenantId = member.TenantId, TaskType = TaskType.Other, DateEntered = DateTime.UtcNow, Reason = "", Description = "Fix the gate"
    };
}
