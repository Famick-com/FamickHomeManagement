using System.Text.RegularExpressions;
using Famick.HomeManagement.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using OpenIddict.EntityFrameworkCore;

namespace Famick.HomeManagement.Infrastructure.OAuth;

/// <summary>
/// Maps the OAuth records: OpenIddict's own mapping, then our names and references on top.
/// </summary>
internal static partial class OAuthModel
{
    public static void ConfigureOAuth(this ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfiguration(
            new OpenIddictEntityFrameworkCoreApplicationConfiguration<OAuthClient, OAuthConnection, OAuthToken, Guid>());
        modelBuilder.ApplyConfiguration(
            new OpenIddictEntityFrameworkCoreAuthorizationConfiguration<OAuthConnection, OAuthClient, OAuthToken, Guid>());
        modelBuilder.ApplyConfiguration(
            new OpenIddictEntityFrameworkCoreTokenConfiguration<OAuthToken, OAuthClient, OAuthConnection, Guid>());
        modelBuilder.ApplyConfiguration(
            new OpenIddictEntityFrameworkCoreScopeConfiguration<OAuthScope, Guid>());

        modelBuilder.Entity<OAuthClient>(client =>
        {
            client.ToTable("oauth_clients");
            // A client may be identified by the address of its metadata document
            client.Property(c => c.ClientId).HasMaxLength(500);
            client.HasMany(c => c.Authorizations).WithOne(a => a.Application).OnDelete(DeleteBehavior.Cascade);
            client.HasMany(c => c.Tokens).WithOne(t => t.Application).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<OAuthConnection>(connection =>
        {
            connection.ToTable("oauth_connections");
            connection.HasMany(c => c.Tokens).WithOne(t => t.Authorization).OnDelete(DeleteBehavior.Cascade);
            connection.HasIndex(c => c.TenantId);
            connection.HasIndex(c => c.UserId);
            connection.HasOne(c => c.User).WithMany().HasForeignKey(c => c.UserId).OnDelete(DeleteBehavior.Cascade);
            connection.HasOne<Tenant>().WithMany().HasForeignKey(c => c.TenantId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<OAuthToken>().ToTable("oauth_tokens");
        modelBuilder.Entity<OAuthScope>().ToTable("oauth_scopes");

        modelBuilder.Entity<OAuthSignInRequest>(request =>
        {
            request.ToTable("oauth_sign_in_requests");
            request.Property(r => r.RequestIdHash).HasMaxLength(64);
            request.Property(r => r.ClientId).HasMaxLength(500);
            request.HasIndex(r => r.RequestIdHash).IsUnique();
            request.HasIndex(r => r.ExpiresAt);
        });

        foreach (var type in new[]
                 {
                     typeof(OAuthClient), typeof(OAuthConnection), typeof(OAuthToken), typeof(OAuthScope),
                     typeof(OAuthSignInRequest)
                 })
        {
            UseSnakeCase(modelBuilder, type);
        }
    }

    private static void UseSnakeCase(ModelBuilder modelBuilder, Type type)
    {
        var entity = modelBuilder.Entity(type).Metadata;
        var table = entity.GetTableName()!;

        foreach (var property in entity.GetProperties())
        {
            property.SetColumnName(SnakeCase(property.Name));
        }

        entity.FindPrimaryKey()!.SetName($"pk_{table}");
        foreach (var index in entity.GetIndexes())
        {
            index.SetDatabaseName($"ix_{table}_{string.Join('_', index.Properties.Select(p => SnakeCase(p.Name)))}");
        }
        foreach (var foreignKey in entity.GetForeignKeys())
        {
            foreignKey.SetConstraintName($"fk_{table}_{string.Join('_', foreignKey.Properties.Select(p => SnakeCase(p.Name)))}");
        }
    }

    private static string SnakeCase(string name) => WordStart().Replace(name, "_$0").ToLowerInvariant();

    [GeneratedRegex("(?<!^)[A-Z]")]
    private static partial Regex WordStart();
}
