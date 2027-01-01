using System.ComponentModel;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Famick.HomeManagement.Core.DTOs.Mcp;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Core.Validators.Calendar;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.FeatureFlags;
using Famick.HomeManagement.Infrastructure.Configuration;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.Services;
using Famick.HomeManagement.Mcp;
using Famick.HomeManagement.Mcp.Authentication;
using Famick.HomeManagement.Core.Interfaces.Plugins;
using Famick.HomeManagement.Core.DTOs.Authentication;
using Famick.HomeManagement.TestSupport.Containers;
using Famick.HomeManagement.Web.Shared;
using Famick.HomeManagement.Web.Shared.Authentication;
using Famick.HomeManagement.Web.Shared.Middleware;
using FluentValidation;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.Server;
using Moq;

namespace Famick.HomeManagement.Tests.Integration.Mcp;

[CollectionDefinition(Name)]
public class McpCollection : ICollectionFixture<PostgresContainerFixture>
{
    public const string Name = "MCP";
}

/// <summary>
/// The MCP endpoint wired as the web app wires it, with the real services and database behind it.
/// </summary>
internal sealed class McpTestHost : IAsyncDisposable
{
    private static readonly SymmetricSecurityKey SigningKey = new(RandomNumberGenerator.GetBytes(32));

    private readonly IHost _host;

    private McpTestHost(
        IHost host, LogSink logs, Mock<IAccountDeletionService> deletions, Mock<IReminderSyncPushService> reminders)
    {
        Reminders = reminders;
        _host = host;
        Logs = logs;
        Deletions = deletions;
    }

    public LogSink Logs { get; }

    public Mock<IAccountDeletionService> Deletions { get; }

    /// <summary>What tells the household's devices to refresh their reminders.</summary>
    public Mock<IReminderSyncPushService> Reminders { get; }

    /// <param name="fixture">The database behind the host.</param>
    /// <param name="cloud">Many households, each with a plan. Otherwise self-hosted.</param>
    /// <param name="enabled">Whether the feature flag is on.</param>
    /// <param name="requestsPerMinute">The rate limit.</param>
    /// <param name="tenant">The household requests are scoped to, instead of the credential's own.</param>
    /// <param name="gate">Where the host puts the gate, to try getting it wrong.</param>
    /// <param name="selectScheme">Whether the host picks the MCP scheme by path.</param>
    public static async Task<McpTestHost> StartAsync(
        PostgresContainerFixture fixture, bool cloud = true, bool enabled = true, int requestsPerMinute = 1000, Guid? tenant = null,
        GatePlacement gate = GatePlacement.AfterAuthentication, bool selectScheme = true)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["FeatureManagement:mcp_server_enabled"] = enabled.ToString(),
            ["Mcp:RequestsPerMinute"] = requestsPerMinute.ToString(),
            ["LegalTerms:CurrentVersion"] = "2026-01-01",
            ["HaIngress:Enabled"] = "true",
            ["HaIngress:TrustedProxies:0"] = "127.0.0.0/8",
        }).Build();
        var logs = new LogSink();
        var deletions = new Mock<IAccountDeletionService>();
        var reminders = new Mock<IReminderSyncPushService>();
        Func<HttpContext, string?> selectMcp = selectScheme ? McpEndpointAuthenticationExtensions.SelectScheme : _ => null;

        var host = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureLogging(logging => logging.AddProvider(logs).AddFilter("ModelContextProtocol", LogLevel.None))
                .ConfigureServices(services =>
                {
                    services.AddSingleton<IConfiguration>(configuration);
                    services.AddHttpContextAccessor();
                    services.AddScoped<ITenantProvider>(sp =>
                        new ClaimsTenantProvider(sp.GetRequiredService<IHttpContextAccessor>(), tenant));
                    services.AddDbContext<HomeManagementDbContext>(o => o.UseNpgsql(fixture.ConnectionString));
                    services.AddSingleton<IMultiTenancyOptions>(new MultiTenancyOptions { IsMultiTenantEnabled = cloud });
                    services.AddScoped<IMcpAccessPolicy, McpAccessPolicy>();
                    services.AddScoped<IMcpAccessTokenService, McpAccessTokenService>();
                    services.AddScoped<IShoppingListService>(sp => new ShoppingListService(
                        sp.GetRequiredService<HomeManagementDbContext>(), NullLogger<ShoppingListService>.Instance,
                        Mock.Of<IStoreIntegrationService>(), Mock.Of<IPluginLoader>(), Mock.Of<IStockService>(),
                        Mock.Of<ITodoItemService>(), sp.GetRequiredService<IProductsService>(), Mock.Of<IFileUrlService>(),
                        Mock.Of<ICatalogChildProductService>()));
                    AddToolServices(services);
                    services.AddSingleton(reminders.Object);
                    services.AddSingleton(Mock.Of<IHouseholdDeviceService>());
                    services.AddSingleton(Mock.Of<IJwtMinIatService>());
                    services.AddSingleton(deletions.Object);
                    services.AddFeatureFlags(configuration);
                    services.AddMcp(configuration);
                    services.AddMcpServer().WithTools<ProbeTools>();
                    services.AddRouting();

                    services.AddHaIngressUserResolution(configuration);
                    var haUsers = new Mock<IHaIngressUserResolver>();
                    haUsers.Setup(r => r.ResolveAsync(It.IsAny<HaIngressIdentity>(), It.IsAny<CancellationToken>()))
                        .ReturnsAsync(new User { Id = Guid.NewGuid() });
                    services.AddSingleton(haUsers.Object);

                    services.AddAuthentication(options =>
                        {
                            options.DefaultAuthenticateScheme = HaIngressAuthenticationDefaults.MultiplexPolicyScheme;
                            options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
                        })
                        .AddJwtBearer(options =>
                        {
                            options.MapInboundClaims = false;
                            options.TokenValidationParameters = new TokenValidationParameters
                            {
                                ValidateIssuer = false,
                                ValidateAudience = false,
                                IssuerSigningKey = SigningKey,
                                NameClaimType = "sub",
                                RoleClaimType = "role"
                            };
                            options.ForwardDefaultSelector = context =>
                                selectMcp(context)
                                ?? HouseholdDeviceAuthenticationExtensions.SelectScheme(context);
                        })
                        .AddHouseholdDevice()
                        .AddMcpAuthentication()
                        .AddHaIngress()
                        .AddHaIngressOrFallbackPolicyScheme(
                            JwtBearerDefaults.AuthenticationScheme,
                            selectFirst: selectMcp);
                    services.AddAuthorization(AuthorizationPolicies.Configure);
                })
                .Configure(app =>
                {
                    app.Use((context, next) =>
                    {
                        context.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
                        return next(context);
                    });
                    app.UseRouting();
                    if (gate == GatePlacement.BeforeAuthentication) app.UseMcpGate();
                    app.UseAuthentication();
                    app.UseHouseholdDeviceGate();
                    if (gate == GatePlacement.AfterAuthentication) app.UseMcpGate();
                    app.UseMiddleware<JwtMinIatMiddleware>();
                    app.UseMiddleware<AccountDeletionMiddleware>();
                    app.UseMiddleware<MustChangePasswordMiddleware>();
                    app.UseMiddleware<MustAcceptTermsMiddleware>();
                    app.UseAuthorization();
                    app.UseEndpoints(endpoints =>
                    {
                        endpoints.MapGet("/api/v1/members", () => "ok").RequireAuthorization();
                        endpoints.MapMcpEndpoint();
                        // GET and HEAD only, as the web app's page fallback is
                        endpoints.MapMethods("{*path:nonfile}", ["GET", "HEAD"], () => Results.Text("<html></html>", "text/html"))
                            .WithOrder(int.MaxValue);
                    });
                }))
            .StartAsync();
        return new McpTestHost(host, logs, deletions, reminders);
    }

    /// <summary>What the tools use, with everything beyond the database left out.</summary>
    private static void AddToolServices(IServiceCollection services)
    {
        services.AddSingleton(Mock.Of<IFileStorageService>());
        services.AddSingleton(Mock.Of<IFileUrlService>());
        services.AddSingleton(Mock.Of<IOutboundHttpFetcher>());
        services.AddSingleton(Mock.Of<IMasterProductImageResolver>());
        services.AddSingleton(Mock.Of<ICatalogChildProductService>());
        services.AddSingleton(Mock.Of<IAllergenWarningService>());
        services.AddSingleton(Mock.Of<IDbContextFactory<HomeManagementDbContext>>());
        services.AddDistributedMemoryCache();
        services.AddScoped<IProductSearchService, ProductSearchService>();
        services.AddScoped<IProductsService, ProductsService>();
        services.AddScoped<IStockService, StockService>();
        services.AddScoped<IChoreService, ChoreService>();
        services.AddScoped<ITodoItemService, TodoItemService>();
        services.AddScoped<ICalendarEventService, CalendarEventService>();
        services.AddScoped<IMealTypeService, MealTypeService>();
        services.AddScoped<IMealService, MealService>();
        services.AddScoped<IMealPlanService, MealPlanService>();
        services.AddScoped<IRecipeService, RecipeService>();
        services.AddValidatorsFromAssemblyContaining<CreateCalendarEventRequestValidator>();
    }

    public HttpClient Client(string? bearer = null)
    {
        var client = _host.GetTestClient();
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        client.DefaultRequestHeaders.Accept.ParseAdd("text/event-stream");
        if (bearer is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }
        return client;
    }

    public static async Task<HttpResponseMessage> SendAsync(HttpClient client, string method, object? parameters = null)
    {
        var body = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params = parameters ?? new { } });
        return await client.PostAsync("/mcp", new StringContent(body, Encoding.UTF8, "application/json"));
    }

    public Task<HttpResponseMessage> CallAsync(string? bearer, string tool = "get_shopping_lists", object? arguments = null) =>
        SendAsync(Client(bearer), "tools/call", new { name = tool, arguments = arguments ?? new { } });

    /// <summary>What a tool answered with, which it's expected to have done without an error.</summary>
    public async Task<JsonElement> ReadAsync(string bearer, string tool, object? arguments = null)
    {
        var result = (await MessageAsync(await CallAsync(bearer, tool, arguments))).GetProperty("result");
        return result.TryGetProperty("structuredContent", out var content) && !IsError(result)
            ? content
            : throw new InvalidOperationException(result.ToString());
    }

    /// <summary>What a tool said when it refused, which it's expected to.</summary>
    public async Task<string> RefusalAsync(string bearer, string tool, object? arguments = null)
    {
        var result = (await MessageAsync(await CallAsync(bearer, tool, arguments))).GetProperty("result");
        return IsError(result)
            ? result.GetProperty("content")[0].GetProperty("text").GetString()!
            : throw new InvalidOperationException("It wasn't refused: " + result);
    }

    public static bool IsError(JsonElement result) => result.TryGetProperty("isError", out var error) && error.GetBoolean();

    public async Task<JsonElement> ToolsAsync(string bearer) =>
        (await MessageAsync(await SendAsync(Client(bearer), "tools/list"))).GetProperty("result").GetProperty("tools");

    public async Task<List<string>> ToolNamesAsync(string bearer)
    {
        return (await ToolsAsync(bearer)).EnumerateArray()
            .Select(t => t.GetProperty("name").GetString()!).ToList();
    }

    /// <summary>The JSON-RPC message in a response, which may come as an event stream.</summary>
    public static async Task<JsonElement> MessageAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        var json = body.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith("data:", StringComparison.Ordinal))?[5..] ?? body;
        return JsonDocument.Parse(json).RootElement.Clone();
    }

    /// <summary>An app sign-in, as the app's own API accepts it.</summary>
    public static string AppSignIn(Member member) => new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
        claims:
        [
            new Claim("sub", member.UserId.ToString()), new Claim("tenant_id", member.TenantId.ToString()), new Claim("role", "Admin")
        ],
        expires: DateTime.UtcNow.AddHours(1),
        signingCredentials: new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256)));

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    /// <summary>The household and member a request's claims name, as the cloud host reads them.</summary>
    private sealed class ClaimsTenantProvider(IHttpContextAccessor accessor, Guid? fixedTenant) : ITenantProvider
    {
        public Guid? TenantId => fixedTenant ?? Claim("tenant_id");
        public Guid? UserId => Claim("sub");
        private Guid? Claim(string type) =>
            Guid.TryParse(accessor.HttpContext?.User.FindFirst(type)?.Value, out var id) ? id : null;
        public void SetTenantId(Guid tenantId) { }
        public void SetUserId(Guid userId) { }
        public void ClearTenantId() { }
        public void ClearUserId() { }
    }
}

internal enum GatePlacement { AfterAuthentication, BeforeAuthentication, Missing }

/// <summary>A tool that needs to write, and changes nothing.</summary>
[McpServerToolType]
public class ProbeTools
{
    [McpServerTool(Name = "probe_write")]
    [Description("Makes a change.")]
    [Authorize(Policy = McpPolicies.Write)]
    public static string Write(string text) => "wrote " + text.Length;
}

internal sealed class LogSink : ILoggerProvider, ILogger
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _lines = new();

    public IReadOnlyList<string> Lines => _lines.ToList();
    public ILogger CreateLogger(string categoryName) => this;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        _lines.Enqueue(formatter(state, exception) + exception);
    public void Dispose() { }
}

internal sealed record Member(Guid TenantId, Guid UserId);

/// <summary>Households, members and tokens in the test database.</summary>
internal sealed class McpSeed(PostgresContainerFixture fixture)
{
    public HomeManagementDbContext Context(Member? member = null) => new(
        new DbContextOptionsBuilder<HomeManagementDbContext>().UseNpgsql(fixture.ConnectionString).Options,
        Mock.Of<ITenantProvider>(t => t.TenantId == (member == null ? null : member.TenantId)));

    /// <summary>A household on the Home plan with one member and one shopping list.</summary>
    public async Task<Member> HouseholdAsync(string listName = "Groceries", Role role = Role.Editor, Action<Tenant>? tenant = null)
    {
        var tenantId = Guid.NewGuid();
        var storeId = Guid.NewGuid();
        await using var db = Context();
        var household = new Tenant { Id = tenantId, Name = "Household", SubscriptionTier = SubscriptionTier.Home };
        tenant?.Invoke(household);
        db.Tenants.Add(household);
        db.ShoppingLocations.Add(new ShoppingLocation { Id = storeId, TenantId = tenantId, Name = "Corner Store" });
        db.ShoppingLists.Add(new ShoppingList { Id = Guid.NewGuid(), TenantId = tenantId, Name = listName, ShoppingLocationId = storeId });
        await db.SaveChangesAsync();
        return await MemberAsync(tenantId, role);
    }

    public async Task<Member> MemberAsync(Guid tenantId, Role role = Role.Editor, string firstName = "Pat")
    {
        var userId = Guid.NewGuid();
        await using var db = Context();
        db.Users.Add(new User
        {
            Id = userId,
            TenantId = tenantId,
            Username = $"member-{userId:N}",
            Email = $"member-{userId:N}@example.com",
            FirstName = firstName,
            LastName = "Member",
            PasswordHash = "unused",
            IsActive = true,
            TermsAcceptedAt = DateTime.UtcNow,
            TermsVersion = "2026-01-01"
        });
        db.UserRoles.Add(new UserRole { Id = Guid.NewGuid(), TenantId = tenantId, UserId = userId, Role = role });
        await db.SaveChangesAsync();
        return new Member(tenantId, userId);
    }

    public McpAccessTokenService Tokens(Member member, HomeManagementDbContext? db = null, TimeProvider? clock = null, bool cloud = true)
    {
        db ??= Context(member);
        var configuration = new ConfigurationBuilder().Build();
        return new McpAccessTokenService(
            db,
            Mock.Of<ITenantProvider>(t => t.TenantId == member.TenantId && t.UserId == member.UserId),
            new McpAccessPolicy(db, new MultiTenancyOptions { IsMultiTenantEnabled = cloud }, configuration, clock),
            NullLogger<McpAccessTokenService>.Instance,
            clock);
    }

    public async Task<CreatedMcpAccessTokenDto> TokenAsync(Member member, bool allowWrite = false)
    {
        var creation = await Tokens(member).CreateAsync(
            new CreateMcpAccessTokenRequest { Name = "Assistant", AllowWrite = allowWrite }, sessionIssuedAt: null);
        return creation.Created ?? throw new InvalidOperationException(creation.Result.ToString());
    }

    public async Task ChangeAsync(Func<HomeManagementDbContext, Task> change)
    {
        await using var db = Context();
        await change(db);
        await db.SaveChangesAsync();
    }
}

/// <summary>A pantry to put products in.</summary>
internal sealed class Shelf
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
