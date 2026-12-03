using Lanyard.Infrastructure.DataAccess;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Npgsql;

namespace Lanyard.Tests.Postgres;

// A throwaway Postgres database for one test, built from the real migrations.
//
// EF InMemory doesn't translate queries to SQL, doesn't enforce constraints and ignores raw-SQL
// migrations, so a query or a constraint can pass every InMemory test and still fail in
// production. Tests in the "Postgres" category run against a real server instead.
//
// Set LANYARD_TEST_POSTGRES to a connection string for a server the tests may create and drop
// databases on (its Database is only used to issue CREATE/DROP DATABASE). Without it, the tests
// are skipped as inconclusive. The first test in a run migrates a template database; every test
// then gets its own copy of it (CREATE DATABASE ... TEMPLATE), which takes well under a second.
internal sealed class PostgresTestDatabase : IAsyncDisposable
{
    public const string Category = "Postgres";
    public const string EnvironmentVariable = "LANYARD_TEST_POSTGRES";

    // Every database this run creates starts with this, so a crashed run's leftovers are easy to
    // spot (and PostgresTestRun drops the template at the end of a normal run).
    private static readonly string RunPrefix = $"lanyard_test_{DateTime.UtcNow:yyyyMMddHHmmss}_{Guid.NewGuid().ToString("N")[..6]}";

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static string? _templateName;

    private readonly string _serverConnectionString;

    public string Name { get; }
    public string ConnectionString { get; }
    public DbContextOptions<ApplicationDbContext> Options { get; }

    private PostgresTestDatabase(string serverConnectionString, string name)
    {
        _serverConnectionString = serverConnectionString;
        Name = name;
        ConnectionString = ForDatabase(serverConnectionString, name, pooling: true);
        Options = BuildOptions(ConnectionString);
    }

    public static string? ServerConnectionString =>
        Environment.GetEnvironmentVariable(EnvironmentVariable) is { Length: > 0 } value ? value : null;

    public static async Task<PostgresTestDatabase> CreateAsync()
    {
        if (ServerConnectionString is not string server)
        {
            Assert.Inconclusive($"{EnvironmentVariable} isn't set, so the Postgres tests were skipped. See AGENTS.md (Testing) for how to run them.");
            throw new InvalidOperationException("Unreachable");
        }

        await Gate.WaitAsync();

        try
        {
            _templateName ??= await CreateTemplateAsync(server);

            string name = $"{RunPrefix}_{Guid.NewGuid().ToString("N")[..8]}";
            await ExecuteAsync(server, $"""CREATE DATABASE "{name}" TEMPLATE "{_templateName}";""");

            return new PostgresTestDatabase(server, name);
        }
        finally
        {
            Gate.Release();
        }
    }

    // A context with no tenant: the "system" context, unfiltered, as background services get.
    public ApplicationDbContext CreateContext() => new(Options);

    public async ValueTask DisposeAsync()
    {
        await DropAsync(_serverConnectionString, Name, ConnectionString);
    }

    // Called once at the end of the run by PostgresTestRun.
    internal static async Task DropTemplateAsync()
    {
        if (ServerConnectionString is string server && _templateName is string template)
        {
            await DropAsync(server, template, connectionString: null);
            _templateName = null;
        }
    }

    // Identity builds its part of the model from IdentityOptions in the app's service provider.
    // Program.cs picks schema v3 (passkeys); a context without it would have no passkey table.
    private static readonly IServiceProvider AppServices = new ServiceCollection()
        .Configure<IdentityOptions>(options => options.Stores.SchemaVersion = IdentitySchemaVersions.Version3)
        .BuildServiceProvider();

    // Same provider settings as Program.cs, so queries translate the way they do in production.
    internal static DbContextOptions<ApplicationDbContext> BuildOptions(string connectionString, bool ignorePendingModelChanges = false)
    {
        DbContextOptionsBuilder<ApplicationDbContext> builder = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseApplicationServiceProvider(AppServices)
            .UseNpgsql(connectionString, b =>
            {
                b.MigrationsAssembly("Lanyard.Infrastructure");
                b.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery);
            });

        if (ignorePendingModelChanges)
        {
            // MigrateAsync refuses to run while the model and snapshot disagree. Building the
            // template shouldn't fail every test for that: MigrationTests reports it on its own.
            builder.ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning));
        }

        return builder.Options;
    }

    private static async Task<string> CreateTemplateAsync(string server)
    {
        string name = $"{RunPrefix}_template";
        await ExecuteAsync(server, $"""CREATE DATABASE "{name}";""");

        // No pooling: CREATE DATABASE ... TEMPLATE fails while anything is still connected to it.
        string connectionString = ForDatabase(server, name, pooling: false);

        try
        {
            await using ApplicationDbContext ctx = new(BuildOptions(connectionString, ignorePendingModelChanges: true));
            ctx.Database.SetCommandTimeout(TimeSpan.FromMinutes(5));
            await ctx.Database.MigrateAsync();
        }
        catch
        {
            await DropAsync(server, name, connectionString: null);
            throw;
        }

        return name;
    }

    private static async Task DropAsync(string server, string name, string? connectionString)
    {
        if (connectionString is not null)
        {
            using NpgsqlConnection pooled = new(connectionString);
            NpgsqlConnection.ClearPool(pooled);
        }

        // WITH (FORCE) ends any connection a test left open (Postgres 13+).
        await ExecuteAsync(server, $"""DROP DATABASE IF EXISTS "{name}" WITH (FORCE);""");
    }

    private static string ForDatabase(string server, string database, bool pooling)
    {
        NpgsqlConnectionStringBuilder builder = new(server) { Database = database, Pooling = pooling };
        return builder.ConnectionString;
    }

    private static async Task ExecuteAsync(string server, string sql)
    {
        NpgsqlConnectionStringBuilder builder = new(server) { Pooling = false };

        await using NpgsqlConnection connection = new(builder.ConnectionString);
        await connection.OpenAsync();

        // CREATE/DROP DATABASE copy or delete whole directories, which can take a while on a
        // busy machine; the 30-second default isn't enough for that.
        await using NpgsqlCommand command = new(sql, connection) { CommandTimeout = 300 };
        await command.ExecuteNonQueryAsync();
    }
}

// Drops the migrated template once every test has finished.
[TestClass]
public class PostgresTestRun
{
    [AssemblyCleanup]
    public static async Task DropTemplateAsync()
    {
        await PostgresTestDatabase.DropTemplateAsync();
    }
}
