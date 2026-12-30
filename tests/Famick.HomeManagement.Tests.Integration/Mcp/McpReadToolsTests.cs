using System.Text.Json;
using Famick.HomeManagement.Core.Scheduling;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.TestSupport.Containers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace Famick.HomeManagement.Tests.Integration.Mcp;

/// <summary>
/// What each read tool answers, over the real endpoint, services and database.
/// </summary>
[Collection(McpCollection.Name)]
public class McpReadToolsTests
{
    /// <summary>The time zone a household has unless it sets another.</summary>
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    private readonly PostgresContainerFixture _fixture;
    private readonly McpSeed _seed;

    public McpReadToolsTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
        _seed = new McpSeed(fixture);
    }

    private static DateOnly Today => HouseholdTimeZone.LocalDate(DateTime.UtcNow, Zone);

    [Fact]
    public async Task Every_token_gets_the_read_tools_and_nothing_else()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var token = await _seed.TokenAsync(await _seed.HouseholdAsync(role: Role.Viewer));

        var tools = (await host.ToolsAsync(token.Token)).EnumerateArray().ToList();

        tools.Select(t => t.GetProperty("name").GetString()).Should().BeEquivalentTo(
            "get_shopping_lists", "get_shopping_list", "search_products", "get_stock_overview", "expiring_soon",
            "upcoming_chores", "get_todos", "calendar_upcoming", "get_meal_plan", "find_recipes");
        tools.Should().AllSatisfy(t =>
        {
            t.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean().Should().BeTrue();
            t.GetProperty("annotations").GetProperty("openWorldHint").GetBoolean().Should().BeFalse();
            t.GetProperty("title").GetString().Should().NotBeNullOrEmpty();
            t.GetProperty("description").GetString().Should().NotBeNullOrEmpty();
        });
        // Only what an assistant has to fill in: nothing the server supplies shows as an argument
        Arguments("calendar_upcoming").Should().BeEquivalentTo("days", "includeSubscribedCalendars");
        Arguments("upcoming_chores").Should().BeEquivalentTo("days", "onlyMine");
        Arguments("find_recipes").Should().BeEquivalentTo("query", "minimumRating");

        IEnumerable<string> Arguments(string tool) => tools.Single(t => t.GetProperty("name").GetString() == tool)
            .GetProperty("inputSchema").GetProperty("properties").EnumerateObject().Select(p => p.Name);
    }

    [Theory]
    [InlineData("search_products", "products")]
    [InlineData("get_stock_overview", "products")]
    [InlineData("expiring_soon", "items")]
    [InlineData("upcoming_chores", "chores")]
    [InlineData("get_todos", "todos")]
    [InlineData("calendar_upcoming", "events")]
    [InlineData("get_meal_plan", "meals")]
    [InlineData("find_recipes", "recipes")]
    public async Task A_household_sees_its_own_and_not_anothers(string tool, string property)
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var ours = await _seed.HouseholdAsync();
        var theirs = await _seed.HouseholdAsync();
        await FillAsync(theirs);
        object arguments = tool == "search_products" ? new { query = "a" } : new { };

        (await host.ReadAsync((await _seed.TokenAsync(ours)).Token, tool, arguments))
            .GetProperty(property).GetArrayLength().Should().Be(0);
        (await host.ReadAsync((await _seed.TokenAsync(theirs)).Token, tool, arguments))
            .GetProperty(property).GetArrayLength().Should().BePositive();
    }

    [Fact]
    public async Task A_shopping_list_shows_what_is_left_to_buy_first()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var member = await _seed.HouseholdAsync();
        var token = await _seed.TokenAsync(member);
        var listId = Guid.Empty;
        await _seed.ChangeAsync(async db =>
        {
            listId = (await db.ShoppingLists.SingleAsync(l => l.TenantId == member.TenantId)).Id;
            db.ShoppingListItems.AddRange(
                new ShoppingListItem { Id = Guid.NewGuid(), TenantId = member.TenantId, ShoppingListId = listId, ProductName = "Apples", Amount = 2, IsPurchased = true },
                new ShoppingListItem { Id = Guid.NewGuid(), TenantId = member.TenantId, ShoppingListId = listId, ProductName = "Milk", Amount = 3, PurchasedQuantity = 2, Aisle = "4" });
        });

        var list = await host.ReadAsync(token.Token, "get_shopping_list", new { shoppingListId = listId });

        Strings(list.GetProperty("items"), "name").Should().Equal("Milk", "Apples");
        list.GetProperty("items")[0].GetProperty("aisle").GetString().Should().Be("4");
        list.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("leftToBuy").GetDecimal()).Should().Equal(1, 0);
        list.GetProperty("items")[1].GetProperty("checkedOff").GetBoolean().Should().BeTrue();
        list.GetProperty("items")[1].GetProperty("amount").GetRawText().Should().Be("2");
    }

    [Fact]
    public async Task What_is_left_to_buy_counts_the_product_and_its_variants()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var member = await _seed.HouseholdAsync();
        var listId = Guid.Empty;
        await _seed.ChangeAsync(async db =>
        {
            listId = (await db.ShoppingLists.SingleAsync(l => l.TenantId == member.TenantId)).Id;
            var shelf = new Shelf(db, member.TenantId);
            var milk = shelf.Product("Milk");
            var acme = shelf.Product("Acme 2%", parent: milk);
            db.ShoppingListItems.Add(new ShoppingListItem
            {
                Id = Guid.NewGuid(), TenantId = member.TenantId, ShoppingListId = listId, ProductId = milk.Id, Amount = 4, PurchasedQuantity = 1,
                ChildPurchasesJson = JsonSerializer.Serialize(new[] { new { ChildProductId = acme.Id, ChildProductName = acme.Name, Quantity = 2 } })
            });
        });

        var list = await host.ReadAsync((await _seed.TokenAsync(member)).Token, "get_shopping_list", new { shoppingListId = listId });

        list.GetProperty("items")[0].GetProperty("leftToBuy").GetDecimal().Should().Be(1);
    }

    [Fact]
    public async Task Another_households_shopping_list_is_not_found()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var token = await _seed.TokenAsync(await _seed.HouseholdAsync());
        var other = await _seed.HouseholdAsync("Private list");
        await using var db = _seed.Context(other);
        var theirs = (await db.ShoppingLists.SingleAsync()).Id;

        var result = (await McpTestHost.MessageAsync(
            await host.CallAsync(token.Token, "get_shopping_list", new { shoppingListId = theirs }))).GetProperty("result");

        McpTestHost.IsError(result).Should().BeTrue();
        result.ToString().Should().Contain("no shopping list with that id").And.NotContain("Private list");
    }

    [Fact]
    public async Task Products_say_how_much_is_at_home_variants_included()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var member = await _seed.HouseholdAsync();
        await _seed.ChangeAsync(db =>
        {
            var shelf = new Shelf(db, member.TenantId);
            var milk = shelf.Product("Milk");
            shelf.Stock(shelf.Product("Acme 2%", parent: milk), 2);
            shelf.Stock(shelf.Product("Milk Other", parent: milk), 1);
            shelf.Product("Bread");
            return Task.CompletedTask;
        });

        var found = await host.ReadAsync((await _seed.TokenAsync(member)).Token, "search_products", new { query = "milk" });

        found.GetProperty("total").GetInt32().Should().Be(2);
        var general = found.GetProperty("products")[0];
        general.GetProperty("name").GetString().Should().Be("Milk");
        general.GetProperty("inStock").GetDecimal().Should().Be(3);
        Strings(general.GetProperty("variants"), "name").Should().BeEquivalentTo("Acme 2%", "Milk Other");
        general.GetProperty("variants").EnumerateArray().Sum(v => v.GetProperty("inStock").GetDecimal()).Should().Be(3);
        general.GetProperty("variants")[0].GetProperty("locations")[0].GetProperty("location").GetString().Should().Be("Pantry");
        found.GetProperty("products")[1].GetProperty("variantOf").GetString().Should().Be("Milk");
        found.GetProperty("products")[1].GetProperty("locations")[0].GetProperty("location").GetString().Should().Be("Pantry");
    }

    [Fact]
    public async Task What_ran_out_counts_as_running_low()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var member = await _seed.HouseholdAsync();
        var token = await _seed.TokenAsync(member);
        await _seed.ChangeAsync(db =>
        {
            var shelf = new Shelf(db, member.TenantId);
            shelf.Stock(shelf.Product("Beans", minimum: 1), 5);
            shelf.Stock(shelf.Product("Rice", minimum: 3), 1);
            shelf.Product("Coffee", minimum: 1);
            shelf.Product("Discontinued", minimum: 1).IsActive = false;
            var milk = shelf.Product("Milk");
            shelf.Stock(shelf.Product("Oat milk", minimum: 4, parent: milk), 2);
            return Task.CompletedTask;
        });

        var all = await host.ReadAsync(token.Token, "get_stock_overview");
        var low = await host.ReadAsync(token.Token, "get_stock_overview", new { onlyRunningLow = true });

        Strings(all.GetProperty("products"), "name").Should().Equal("Coffee", "Oat milk", "Rice", "Beans", "Milk");
        Strings(low.GetProperty("products"), "name").Should().Equal("Coffee", "Oat milk", "Rice");
        low.GetProperty("products")[0].GetProperty("inStock").GetDecimal().Should().Be(0);
        low.GetProperty("products")[1].GetProperty("inStock").GetDecimal().Should().Be(2);
        low.GetProperty("products")[1].GetProperty("variantOf").GetString().Should().Be("Milk");
    }

    [Fact]
    public async Task A_variant_counted_in_another_unit_is_listed_too()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var member = await _seed.HouseholdAsync();
        await _seed.ChangeAsync(db =>
        {
            var shelf = new Shelf(db, member.TenantId);
            shelf.Stock(shelf.Product("Acme 2%", parent: shelf.Product("Milk"), unit: "Bottle"), 4);
            return Task.CompletedTask;
        });

        var token = await _seed.TokenAsync(member);
        var products = (await host.ReadAsync(token.Token, "get_stock_overview")).GetProperty("products");
        var found = (await host.ReadAsync(token.Token, "search_products", new { query = "milk" })).GetProperty("products");

        found[0].GetProperty("variants")[0].GetProperty("unit").GetString().Should().Be("Bottle");
        Strings(products, "name").Should().Equal("Acme 2%", "Milk");
        products[0].GetProperty("inStock").GetDecimal().Should().Be(4);
        products[0].GetProperty("unit").GetString().Should().Be("Bottle");
        products[0].GetProperty("variantOf").GetString().Should().Be("Milk");
    }

    [Theory]
    [InlineData("Pacific/Kiritimati")]
    [InlineData("Pacific/Pago_Pago")]
    public async Task What_expires_is_counted_in_the_households_days(string timeZone)
    {
        // At any hour, it's another date than UTC's in one of these two
        var today = HouseholdTimeZone.LocalDate(DateTime.UtcNow, TimeZoneInfo.FindSystemTimeZoneById(timeZone));
        await using var host = await McpTestHost.StartAsync(_fixture);
        var member = await _seed.HouseholdAsync(tenant: t => t.TimeZoneId = timeZone);
        await _seed.ChangeAsync(db =>
        {
            var shelf = new Shelf(db, member.TenantId);
            shelf.Stock(shelf.Product("Yesterday"), 1, today.AddDays(-1));
            shelf.Stock(shelf.Product("Last day"), 1, today.AddDays(3));
            shelf.Stock(shelf.Product("Day after"), 1, today.AddDays(4));
            shelf.Stock(shelf.Product("No date"), 1);
            return Task.CompletedTask;
        });

        var expiring = await host.ReadAsync((await _seed.TokenAsync(member)).Token, "expiring_soon", new { days = 3 });

        Strings(expiring.GetProperty("items"), "name").Should().Equal("Yesterday", "Last day");
        expiring.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("daysLeft").GetInt32()).Should().Equal(-1, 3);
        expiring.GetProperty("items")[1].GetProperty("bestBefore").GetString().Should().Be(today.AddDays(3).ToString("yyyy-MM-dd"));
    }

    [Fact]
    public async Task Chores_are_the_ones_overdue_or_due_and_can_be_only_the_members()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var member = await _seed.HouseholdAsync();
        var other = await _seed.MemberAsync(member.TenantId);
        var token = await _seed.TokenAsync(member);
        await _seed.ChangeAsync(db =>
        {
            db.Chores.AddRange(
                Chore("Overdue", -2, other), Chore("Mine", 2, member), Chore("Later", 20, member),
                Chore("Every so often", 3, member, everyDays: 10));
            return Task.CompletedTask;
        });

        var chores = await host.ReadAsync(token.Token, "upcoming_chores");
        var mine = await host.ReadAsync(token.Token, "upcoming_chores", new { onlyMine = true });

        Strings(chores.GetProperty("chores"), "name").Should().Equal("Overdue", "Mine", "Every so often");
        Strings(chores.GetProperty("chores"), "repeats").Should().Equal("doesn't repeat", "doesn't repeat", "every 10 days");
        chores.GetProperty("chores")[0].GetProperty("overdue").GetBoolean().Should().BeTrue();
        chores.GetProperty("chores")[1].GetProperty("dueDate").GetString().Should().Be(Today.AddDays(2).ToString("yyyy-MM-dd"));
        chores.GetProperty("chores")[1].GetProperty("dueTime").GetString().Should().Be("18:30");
        chores.GetProperty("chores")[1].GetProperty("assignedTo").GetString().Should().Be("Pat Member");
        Strings(mine.GetProperty("chores"), "name").Should().Equal("Mine", "Every so often");
    }

    [Fact]
    public async Task To_dos_leave_out_what_is_done_unless_asked()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var member = await _seed.HouseholdAsync();
        var token = await _seed.TokenAsync(member);
        await _seed.ChangeAsync(db =>
        {
            db.TodoItems.AddRange(
                Todo(member, "Fix the gate"), Todo(member, "Already done", completed: true), Todo(member, null));
            return Task.CompletedTask;
        });

        var open = await host.ReadAsync(token.Token, "get_todos");
        var all = await host.ReadAsync(token.Token, "get_todos", new { includeCompleted = true });

        Strings(open.GetProperty("todos"), "title").Should().BeEquivalentTo("Fix the gate", "Added by hand");
        open.ToString().Should().NotContain("internal data");
        all.GetProperty("todos").EnumerateArray().Select(t => t.GetProperty("completed").GetBoolean()).Should().Equal(false, false, true);
        all.GetProperty("total").GetInt32().Should().Be(3);
    }

    [Fact]
    public async Task Another_members_subscribed_calendar_never_appears()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var member = await _seed.HouseholdAsync();
        var other = await _seed.MemberAsync(member.TenantId);
        var token = await _seed.TokenAsync(member);
        await _seed.ChangeAsync(db =>
        {
            db.CalendarEvents.Add(Event(other, "Family dinner", At(1, 18)));
            db.ExternalCalendarSubscriptions.AddRange(
                Subscription(member, "My meeting", At(1, 9)), Subscription(other, "Their meeting", At(1, 10)));
            return Task.CompletedTask;
        });

        var events = (await host.ReadAsync(token.Token, "calendar_upcoming")).GetProperty("events");
        var household = (await host.ReadAsync(token.Token, "calendar_upcoming", new { includeSubscribedCalendars = false })).GetProperty("events");

        Strings(events, "title").Should().Equal("My meeting", "Family dinner");
        events[0].GetProperty("fromSubscribedCalendar").GetBoolean().Should().BeTrue();
        Strings(household, "title").Should().Equal("Family dinner");
    }

    [Fact]
    public async Task Events_are_given_in_the_households_time()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var member = await _seed.HouseholdAsync();
        var parent = await _seed.MemberAsync(member.TenantId, firstName: "Sam");
        await _seed.ChangeAsync(db =>
        {
            var evening = Event(member, "Evening", At(1, 22));
            evening.Members.Add(new CalendarEventMember
            {
                Id = Guid.NewGuid(), CalendarEventId = evening.Id, UserId = parent.UserId, ParticipationType = ParticipationType.Aware
            });
            var allDay = Event(member, "Day off", At(2, 0));
            allDay.IsAllDay = true;
            allDay.EndTimeUtc = At(3, 0);
            db.CalendarEvents.AddRange(
                evening, allDay, Event(member, "Last evening", At(7, 23)), Event(member, "Too late", At(8, 1)));
            return Task.CompletedTask;
        });

        var events = (await host.ReadAsync((await _seed.TokenAsync(member)).Token, "calendar_upcoming")).GetProperty("events");

        Strings(events, "title").Should().Equal("Evening", "Day off", "Last evening");
        var evening = events[0].GetProperty("start").GetDateTimeOffset();
        evening.DateTime.Should().Be(Today.AddDays(1).ToDateTime(new TimeOnly(22, 0)));
        evening.Offset.Should().Be(Zone.GetUtcOffset(evening));
        Strings(events[0].GetProperty("members")).Should().Equal("Pat Member");
        Strings(events[0].GetProperty("alsoAware")).Should().Equal("Sam Member");
        events[1].GetProperty("firstDay").GetString().Should().Be(Today.AddDays(2).ToString("yyyy-MM-dd"));
        events[1].GetProperty("lastDay").GetString().Should().Be(Today.AddDays(2).ToString("yyyy-MM-dd"));
        events[1].TryGetProperty("start", out var start).Should().Be(start.ValueKind == JsonValueKind.Null);
    }

    [Fact]
    public async Task Reading_a_week_without_a_meal_plan_creates_nothing()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var member = await _seed.HouseholdAsync();

        var plan = await host.ReadAsync((await _seed.TokenAsync(member)).Token, "get_meal_plan", new { date = "2026-12-30" });

        plan.GetProperty("weekStart").GetString().Should().Be("2026-12-28");
        plan.GetProperty("meals").GetArrayLength().Should().Be(0);
        await using var db = _seed.Context(member);
        (await db.MealPlans.CountAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData("0001-01-01")]
    [InlineData("9999-12-31")]
    public async Task A_week_at_the_end_of_time_is_only_empty(string date)
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var token = await _seed.TokenAsync(await _seed.HouseholdAsync());

        (await host.ReadAsync(token.Token, "get_meal_plan", new { date })).GetProperty("meals").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task A_week_lists_its_meals_in_the_order_they_are_eaten()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var member = await _seed.HouseholdAsync();
        await _seed.ChangeAsync(db =>
        {
            var dinner = new MealType { Id = Guid.NewGuid(), TenantId = member.TenantId, Name = "Dinner", SortOrder = 3 };
            var breakfast = new MealType { Id = Guid.NewGuid(), TenantId = member.TenantId, Name = "Breakfast", SortOrder = 1 };
            var tacos = new Meal { Id = Guid.NewGuid(), TenantId = member.TenantId, Name = "Tacos" };
            db.AddRange(dinner, breakfast, tacos);
            var plan = new MealPlan { Id = Guid.NewGuid(), TenantId = member.TenantId, WeekStartDate = new DateOnly(2026, 12, 28) };
            plan.Entries.Add(new MealPlanEntry { Id = Guid.NewGuid(), MealTypeId = dinner.Id, MealId = tacos.Id, DayOfWeek = 6 });
            plan.Entries.Add(new MealPlanEntry { Id = Guid.NewGuid(), MealTypeId = dinner.Id, InlineNote = "Leftovers", DayOfWeek = 0 });
            plan.Entries.Add(new MealPlanEntry { Id = Guid.NewGuid(), MealTypeId = breakfast.Id, InlineNote = "Oats", DayOfWeek = 0, SortOrder = 5 });
            db.MealPlans.Add(plan);
            return Task.CompletedTask;
        });

        var meals = (await host.ReadAsync((await _seed.TokenAsync(member)).Token, "get_meal_plan", new { date = "2027-01-03" })).GetProperty("meals");

        Strings(meals, "mealType").Should().Equal("Breakfast", "Dinner", "Dinner");
        Strings(meals, "date").Should().Equal("2026-12-28", "2026-12-28", "2027-01-03");
        meals[1].GetProperty("note").GetString().Should().Be("Leftovers");
        meals[2].GetProperty("meal").GetString().Should().Be("Tacos");
    }

    [Fact]
    public async Task Recipes_are_found_by_name_and_say_how_many_were_left_out()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var member = await _seed.HouseholdAsync();
        var token = await _seed.TokenAsync(member);
        await _seed.ChangeAsync(db =>
        {
            db.Recipes.AddRange(Enumerable.Range(1, 101)
                .Select(i => new Recipe { Id = Guid.NewGuid(), TenantId = member.TenantId, Name = $"Soup {i}" })
                .Append(new Recipe { Id = Guid.NewGuid(), TenantId = member.TenantId, Name = "Apple Pie", Servings = 8 }));
            return Task.CompletedTask;
        });

        var pies = await host.ReadAsync(token.Token, "find_recipes", new { query = " pie " });
        var all = await host.ReadAsync(token.Token, "find_recipes");

        Strings(pies.GetProperty("recipes"), "name").Should().Equal("Apple Pie");
        pies.GetProperty("recipes")[0].GetProperty("servings").GetInt32().Should().Be(8);
        all.GetProperty("recipes").GetArrayLength().Should().Be(100);
        all.GetProperty("total").GetInt32().Should().Be(102);
    }

    [Fact]
    public async Task Recipes_carry_the_household_average_and_the_members_own_rating()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var member = await _seed.HouseholdAsync();
        var token = await _seed.TokenAsync(member);
        var other = await _seed.HouseholdAsync();
        await _seed.ChangeAsync(db =>
        {
            Recipe Rated(string name, params (Guid User, short HalfStars)[] ratings) => new()
            {
                Id = Guid.NewGuid(),
                TenantId = member.TenantId,
                Name = name,
                Ratings = ratings
                    .Select(r => new RecipeRating { Id = Guid.NewGuid(), TenantId = member.TenantId, UserId = r.User, HalfStars = r.HalfStars })
                    .ToList()
            };
            db.Recipes.AddRange(
                Rated("Waffles", (member.UserId, 10), (other.UserId, 7)),
                Rated("Bread", (other.UserId, 8)),
                Rated("Porridge", (member.UserId, 4)),
                Rated("Salad"));
            return Task.CompletedTask;
        });

        var all = (await host.ReadAsync(token.Token, "find_recipes")).GetProperty("recipes");
        var good = await host.ReadAsync(token.Token, "find_recipes", new { minimumRating = 4 });

        Strings(all, "name").Should().Equal("Bread", "Porridge", "Salad", "Waffles");
        all[3].GetProperty("averageRating").GetDecimal().Should().Be(4.3m);
        all[3].GetProperty("myRating").GetDecimal().Should().Be(5m);
        all[0].GetProperty("averageRating").GetDecimal().Should().Be(4m);
        (all[0].TryGetProperty("myRating", out var mine) && mine.ValueKind != JsonValueKind.Null).Should().BeFalse();
        Strings(good.GetProperty("recipes"), "name").Should().Equal("Bread", "Waffles");
        good.GetProperty("total").GetInt32().Should().Be(2);
    }

    [Fact]
    public async Task Looking_ahead_stops_at_ninety_days_and_says_so()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var token = await _seed.TokenAsync(await _seed.HouseholdAsync());

        foreach (var tool in new[] { "upcoming_chores", "calendar_upcoming", "expiring_soon" })
        {
            (await host.ReadAsync(token.Token, tool, new { days = int.MaxValue })).GetProperty("until").GetString()
                .Should().Be(Today.AddDays(90).ToString("yyyy-MM-dd"), tool);
            (await host.ReadAsync(token.Token, tool, new { days = -5 })).GetProperty("until").GetString()
                .Should().Be(Today.ToString("yyyy-MM-dd"), tool);
        }
    }

    [Theory]
    [InlineData("find_recipes", "{\"minimumRating\":4.4}", "half stars")]
    [InlineData("find_recipes", "{\"minimumRating\":99999}", "half stars")]
    [InlineData("search_products", "{\"query\":\" \"}", "part of a product")]
    [InlineData("search_products", "long", "at most 200")]
    [InlineData("find_recipes", "long", "at most 200")]
    public async Task An_argument_that_makes_no_sense_is_explained(string tool, string arguments, string explanation)
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var token = await _seed.TokenAsync(await _seed.HouseholdAsync());
        object sent = arguments == "long" ? new { query = new string('%', 201) } : JsonSerializer.Deserialize<JsonElement>(arguments);

        var result = (await McpTestHost.MessageAsync(await host.CallAsync(token.Token, tool, sent))).GetProperty("result");

        McpTestHost.IsError(result).Should().BeTrue();
        result.ToString().Should().Contain(explanation);
    }

    private Task FillAsync(Member member) => _seed.ChangeAsync(db =>
    {
        var shelf = new Shelf(db, member.TenantId);
        shelf.Stock(shelf.Product("Pasta"), 1, Today);
        db.Chores.Add(Chore("Vacuum", 1, member));
        db.TodoItems.Add(Todo(member, "Fix the gate"));
        db.CalendarEvents.Add(Event(member, "Dentist", At(1, 9)));
        db.Recipes.Add(new Recipe { Id = Guid.NewGuid(), TenantId = member.TenantId, Name = "Apple Pie" });
        var dinner = new MealType { Id = Guid.NewGuid(), TenantId = member.TenantId, Name = "Dinner" };
        db.MealTypes.Add(dinner);
        var plan = new MealPlan
        {
            Id = Guid.NewGuid(), TenantId = member.TenantId, WeekStartDate = Today.AddDays(-(((int)Today.DayOfWeek + 6) % 7))
        };
        plan.Entries.Add(new MealPlanEntry { Id = Guid.NewGuid(), MealTypeId = dinner.Id, InlineNote = "Pizza" });
        db.MealPlans.Add(plan);
        return Task.CompletedTask;
    });

    private static IEnumerable<string?> Strings(JsonElement items, string property) =>
        items.EnumerateArray().Select(i => i.GetProperty(property).GetString()).ToList();

    private static IEnumerable<string?> Strings(JsonElement items) => items.EnumerateArray().Select(i => i.GetString()).ToList();

    private static DateTime At(int daysFromToday, int hour) =>
        HouseholdTimeZone.ToUtc(Today.AddDays(daysFromToday), new TimeOnly(hour, 0), Zone);

    private static Chore Chore(string name, int dueInDays, Member assignedTo, int? everyDays = null) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = assignedTo.TenantId,
        Name = name,
        StartDate = HouseholdTimeZone.ToUtc(Today.AddDays(dueInDays), new TimeOnly(18, 30), Zone),
        PeriodType = everyDays is null ? "manually" : "dynamic-regular",
        PeriodDays = everyDays,
        DueTime = new TimeOnly(18, 30),
        NextExecutionAssignedToUserId = assignedTo.UserId
    };

    private static TodoItem Todo(Member member, string? description, bool completed = false) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = member.TenantId,
        TaskType = TaskType.Other,
        DateEntered = DateTime.UtcNow,
        Reason = "Added by hand",
        Description = description,
        AdditionalData = "{\"note\":\"internal data\"}",
        IsCompleted = completed
    };

    private static CalendarEvent Event(Member member, string title, DateTime start)
    {
        var id = Guid.NewGuid();
        return new CalendarEvent
        {
            Id = id,
            TenantId = member.TenantId,
            Title = title,
            StartTimeUtc = start,
            EndTimeUtc = start.AddHours(1),
            CreatedByUserId = member.UserId,
            Members = { new CalendarEventMember { Id = Guid.NewGuid(), CalendarEventId = id, UserId = member.UserId } }
        };
    }

    private static ExternalCalendarSubscription Subscription(Member member, string eventTitle, DateTime start) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = member.TenantId,
        UserId = member.UserId,
        Name = "Work",
        IcsUrl = "https://calendar.example.com/feed.ics",
        Events =
        {
            new ExternalCalendarEvent
            {
                Id = Guid.NewGuid(), ExternalUid = Guid.NewGuid().ToString(), Title = eventTitle, StartTimeUtc = start, EndTimeUtc = start.AddHours(1)
            }
        }
    };

    /// <summary>A pantry to put products in.</summary>
    private sealed class Shelf
    {
        private readonly HomeManagementDbContext _db;
        private readonly Guid _tenantId;
        private readonly Location _location;
        private readonly QuantityUnit _unit;

        public Shelf(HomeManagementDbContext db, Guid tenantId)
        {
            _db = db;
            _tenantId = tenantId;
            _location = new Location { Id = Guid.NewGuid(), TenantId = tenantId, Name = "Pantry" };
            _unit = new QuantityUnit { Id = Guid.NewGuid(), TenantId = tenantId, Name = "Piece", NamePlural = "Pieces" };
            db.AddRange(_location, _unit);
        }

        public Product Product(string name, decimal minimum = 0, Product? parent = null, string? unit = null)
        {
            var countedIn = _unit;
            if (unit is not null)
            {
                countedIn = new QuantityUnit { Id = Guid.NewGuid(), TenantId = _tenantId, Name = unit, NamePlural = unit + "s" };
                _db.Add(countedIn);
            }
            var product = new Product
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                Name = name,
                LocationId = _location.Id,
                QuantityUnitIdPurchase = countedIn.Id,
                QuantityUnitIdStock = countedIn.Id,
                MinStockAmount = minimum,
                ParentProductId = parent?.Id
            };
            _db.Products.Add(product);
            return product;
        }

        public void Stock(Product product, decimal amount, DateOnly? bestBefore = null) => _db.Stock.Add(new StockEntry
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            ProductId = product.Id,
            Amount = amount,
            LocationId = _location.Id,
            StockId = Guid.NewGuid().ToString(),
            PurchasedDate = DateTime.UtcNow,
            BestBeforeDate = bestBefore?.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)
        });
    }
}
