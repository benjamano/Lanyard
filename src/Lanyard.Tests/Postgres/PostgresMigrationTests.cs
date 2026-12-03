using System.Reflection;
using Lanyard.Infrastructure.DataAccess;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Postgres;

// Every migration applies to an empty database, and together they produce the schema the model
// expects. Production applies migrations at startup, so a broken one takes the site down.
[TestClass]
[TestCategory(PostgresTestDatabase.Category)]
public class PostgresMigrationTests
{
    [TestMethod]
    public async Task EveryMigration_AppliesToAnEmptyDatabase()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync(allowPendingModelChanges: true);
        await using ApplicationDbContext ctx = db.CreateContext();

        List<string> all = [.. ctx.Database.GetMigrations()];
        List<string> applied = [.. await ctx.Database.GetAppliedMigrationsAsync()];

        Assert.IsNotEmpty(all);
        CollectionAssert.AreEqual(all, applied, "Not every migration was applied to the template database.");
    }

    [TestMethod]
    public async Task Model_MatchesTheMigrations_NoChangesWaitingForAMigration()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync(allowPendingModelChanges: true);
        await using ApplicationDbContext ctx = db.CreateContext();

        // Not empty when a model change was made without `dotnet ef migrations add`, or the
        // snapshot drifted (e.g. after a merge). Production would then run with a schema the
        // model doesn't expect, and the next migration someone adds picks up the stray changes.
        List<string> differences = PendingModelChanges(ctx);

        Assert.IsEmpty(differences,
            "The model has changes no migration covers. Add a migration with `dotnet ef migrations add`:"
            + Environment.NewLine + string.Join(Environment.NewLine, differences));
    }

    // What `dotnet ef migrations add` would put in a new migration: the same comparison
    // Database.HasPendingModelChanges() makes, but listing the differences.
    private static List<string> PendingModelChanges(ApplicationDbContext ctx)
    {
        IModel? snapshot = ctx.GetService<IMigrationsAssembly>().ModelSnapshot?.Model;

        if (snapshot is IMutableModel mutable)
        {
            snapshot = mutable.FinalizeModel();
        }

        if (snapshot is not null)
        {
            snapshot = ctx.GetService<IModelRuntimeInitializer>().Initialize(snapshot);
        }

        IModel model = ctx.GetService<IDesignTimeModel>().Model;

        return [.. ctx.GetService<IMigrationsModelDiffer>()
            .GetDifferences(snapshot?.GetRelationalModel(), model.GetRelationalModel())
            .Select(Describe)];
    }

    private static string Describe(MigrationOperation operation)
    {
        string? Read(string property) =>
            operation.GetType().GetProperty(property, BindingFlags.Public | BindingFlags.Instance)?.GetValue(operation)?.ToString();

        string target = string.Join(".", new[] { Read("Table"), Read("Name") }.Where(x => !string.IsNullOrEmpty(x)));

        return $"  {operation.GetType().Name.Replace("Operation", "")} {target}".TrimEnd();
    }
}
