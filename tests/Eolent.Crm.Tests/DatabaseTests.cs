using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Eolent.Audit.Infrastructure;
using Eolent.Crm.DataContract;
using Eolent.Crm.Infrastructure;
using Eolent.Identity.Infrastructure;
using Eolent.Kernel.Data;
using Eolent.Kernel.Data.PostgreSql;
using Eolent.Kernel.Data.SqlServer;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Testing.Data.PostgreSql;
using Eolent.Kernel.Testing.Data.SqlServer;
using Eolent.Settings.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Crm.Tests;

// The data contract of the module (tests/Shared/CrmContract) on each tier 1 database, through the kernel's test packages: one server in Docker per run, a database per test whose schema is built
// from the models of the modules the contract's host installs. Every class carries the trait Category=Database, so the build job leaves them out, and Database=<name>, which the data jobs select by.

/// <summary>The context that builds the schema of a test database.</summary>
public sealed class SchemaContext(DbContextOptions<SchemaContext> options, IEnumerable<IModuleModel> models)
    : EolentDbContext(options, new AmbientTenantContext(), null, models);

internal static class Models
{
    public static IModuleModel[] All() => [new AuditModel(), new IdentityModel(), new SettingsModel(), new Eolent.Files.Infrastructure.FilesModel(), new Eolent.Parties.Infrastructure.PartiesModel(), new CrmModel()];
}

/// <summary>One PostgreSQL server for all tests of the collection.</summary>
public sealed class PostgreSqlFixture : IAsyncLifetime, IAsyncDisposable
{
    private readonly PostgreSqlTestServer _server = new();

    public Task InitializeAsync() => _server.StartAsync();

    public async Task DisposeAsync() => await _server.DisposeAsync();

    ValueTask IAsyncDisposable.DisposeAsync() => _server.DisposeAsync();

    /// <summary>The connection string of the database for <paramref name="name"/>; the database and the schema are created on first use.</summary>
    public string ConnectionString(string name) => _server.Database(name, static connectionString =>
    {
        var builder = new DbContextOptionsBuilder<SchemaContext>();
        builder.UseEolentPostgreSql(connectionString);
        using var context = new SchemaContext(builder.Options, Models.All());
        context.Database.EnsureCreated();
    });
}

/// <summary>One SQL Server (Developer edition of the Microsoft image, <c>ACCEPT_EULA=Y</c>: running these tests accepts Microsoft's licence terms for it) for all tests of the collection.</summary>
public sealed class SqlServerFixture : IAsyncLifetime, IAsyncDisposable
{
    private readonly SqlServerTestServer _server = new();

    public Task InitializeAsync() => _server.StartAsync();

    public async Task DisposeAsync() => await _server.DisposeAsync();

    ValueTask IAsyncDisposable.DisposeAsync() => _server.DisposeAsync();

    /// <summary>The connection string of the database for <paramref name="name"/>; the database and the schema are created on first use.</summary>
    public string ConnectionString(string name) => _server.Database(name, static connectionString =>
    {
        var builder = new DbContextOptionsBuilder<SchemaContext>();
        builder.UseEolentSqlServer(connectionString);
        using var context = new SchemaContext(builder.Options, Models.All());
        context.Database.EnsureCreated();
    });
}

[CollectionDefinition("postgresql")]
public sealed class PostgreSqlTestGroup : ICollectionFixture<PostgreSqlFixture>
{
}

[CollectionDefinition("sqlserver")]
public sealed class SqlServerTestGroup : ICollectionFixture<SqlServerFixture>
{
}

/// <summary>What the database does for the Crm module on a real PostgreSQL.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
[Trait("Database", "postgresql")]
public sealed class PostgreSqlCrmTests(PostgreSqlFixture fixture) : CrmDataContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentPostgreSql(fixture.ConnectionString(database));
}

/// <summary>What the database does for the Crm module on a real SQL Server.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
[Trait("Database", "sqlserver")]
public sealed class SqlServerCrmTests(SqlServerFixture fixture) : CrmDataContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(fixture.ConnectionString(database));
}
