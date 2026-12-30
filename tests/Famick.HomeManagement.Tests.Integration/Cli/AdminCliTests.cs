using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Infrastructure.OAuth;
using Famick.HomeManagement.TestSupport.Containers;
using Famick.HomeManagement.Web.Cli;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace Famick.HomeManagement.Tests.Integration.Cli;

public class AdminCliTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private const string ConnectionVariable = "ConnectionStrings__DefaultConnection";

    [Fact]
    public async Task Resetting_a_password_ends_everything_signed_in_as_the_member()
    {
        var (tenantId, userId) = (Guid.NewGuid(), Guid.NewGuid());
        await using (var db = postgres.CreateDbContext())
        {
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "Household" });
            db.Users.Add(new User
            {
                Id = userId, TenantId = tenantId, Username = "ann", Email = "ann@example.com",
                FirstName = "Ann", LastName = "Example", PasswordHash = "old", IsActive = true
            });
            db.OAuthConnections.Add(new OAuthConnection { TenantId = tenantId, UserId = userId, Status = "valid" });
            db.McpAccessTokens.Add(new McpAccessToken
            {
                TenantId = tenantId, UserId = userId, Name = "Assistant", TokenHash = "hash", DisplayPrefix = "fmcp_abcd"
            });
            await db.SaveChangesAsync();
        }
        var before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var previous = Environment.GetEnvironmentVariable(ConnectionVariable);

        try
        {
            Environment.SetEnvironmentVariable(ConnectionVariable, postgres.ConnectionString);
            (await AdminCli.RunAsync(["reset-password", "ann@example.com", "N3w-Passw0rd!"])).Should().Be(0);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ConnectionVariable, previous);
        }

        await using var after = postgres.CreateDbContext();
        (await after.Users.SingleAsync(u => u.Id == userId)).PasswordHash.Should().NotBe("old");
        (await after.OAuthConnections.SingleAsync(c => c.UserId == userId)).Status.Should().Be("revoked");
        (await after.McpAccessTokens.IgnoreQueryFilters().SingleAsync(t => t.UserId == userId)).RevokedAt.Should().NotBeNull();
        (await after.UserJwtMinIats.SingleAsync(m => m.UserId == userId)).MinIat.Should().BeGreaterThan(before);
    }
}
