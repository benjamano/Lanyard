using System.Globalization;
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

    // Every database this run creates starts with this. The timestamp lets a later run recognise
    // and drop what a cancelled or crashed run left behind (see DropAbandonedAsync).
    private const string NamePrefix = "lanyard_test_";
    private const string TimestampFormat = "yyyyMMddHHmmss";
    private static readonly TimeSpan AbandonedAfter = TimeSpan.FromHours(6);
    private static readonly string RunPrefix = $"{NamePrefix}{DateTime.UtcNow.ToString(TimestampFormat)}_{Guid.NewGuid().ToString("N")[..6]}";

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static string? _templateName;

    // Set when building the template failed, so later tests fail at once with the same error
    // instead of each retrying a migration that can take minutes.
    private static Exception? _templateError;

    // Set when the model has changes no migration covers. The template then lacks columns the
    // model expects, so other tests would fail with confusing SQL errors; they stop with this instead.
    private static bool _templateHasPendingModelChanges;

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

    // allowPendingModelChanges: only for PostgresMigrationTests, which reports those changes itself.
    public static async Task<PostgresTestDatabase> CreateAsync(bool allowPendingModelChanges = false)
    {
        if (ServerConnectionString is not string server)
        {
            Assert.Inconclusive($"{EnvironmentVariable} isn't set, so the Postgres tests were skipped. See AGENTS.md (Testing) for how to run them.");
            throw new InvalidOperationException("Unreachable");
        }

        await Gate.WaitAsync();

        try
        {
            if (_templateError is not null)
            {
                throw new InvalidOperationException("Building the migrated template database failed earlier in this run.", _templateError);
            }

            if (_templateName is null)
            {
                try
                {
                    await DropAbandonedAsync(server);
                    _templateName = await CreateTemplateAsync(server);
                }
                catch (Exception ex)
                {
                    _templateError = ex;
                    throw;
                }
            }

            if (_templateHasPendingModelChanges && !allowPendingModelChanges)
            {
                Assert.Fail("The model has changes no migration covers, so the test database doesn't match it. "
                    + "PostgresMigrationTests.Model_MatchesTheMigrations_NoChangesWaitingForAMigration lists them.");
            }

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
            _templateHasPendingModelChanges = ctx.Database.HasPendingModelChanges();
        }
        catch
        {
            await DropAsync(server, name, connectionString: null);
            throw;
        }

        return name;
    }

    // Databases from runs that never reached cleanup (cancelled, crashed, killed by a timeout).
    // Only ones well past any run's length, so a run going on alongside keeps its own.
    private static async Task DropAbandonedAsync(string server)
    {
        List<string> abandoned = [];

        await using (NpgsqlConnection connection = new(new NpgsqlConnectionStringBuilder(server) { Pooling = false }.ConnectionString))
        {
            await connection.OpenAsync();

            await using NpgsqlCommand command = new($"SELECT datname FROM pg_database WHERE starts_with(datname, '{NamePrefix}')", connection);
            await using NpgsqlDataReader reader = await command.ExecuteReaderAsync();

            while (await reader.ReadAsync())
            {
                string name = reader.GetString(0);
                string stamp = name.Length >= NamePrefix.Length + TimestampFormat.Length
                    ? name.Substring(NamePrefix.Length, TimestampFormat.Length)
                    : "";

                if (DateTime.TryParseExact(stamp, TimestampFormat, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTime createdUtc)
                    && DateTime.UtcNow - createdUtc > AbandonedAfter)
                {
                    abandoned.Add(name);
                }
            }
        }

        foreach (string name in abandoned)
        {
            await DropAsync(server, name, connectionString: null);
        }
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
