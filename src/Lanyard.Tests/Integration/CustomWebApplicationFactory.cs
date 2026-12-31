using Lanyard.Application.Services.ClientReleases;
using Lanyard.Application.Services.Tenancy;
using Lanyard.Infrastructure.DataAccess;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lanyard.Tests.Integration;

// Boots the real app pipeline (auth middleware, routing, RouteAuthorizationGate, controllers)
// against an isolated in-memory database instead of the real Postgres Program.cs otherwise
// requires. One instance = one isolated database, so create a fresh instance per test rather
// than sharing one across tests.
public class CustomWebApplicationFactory : WebApplicationFactory<Program>
{
    private readonly string _databaseName = Guid.NewGuid().ToString();

    // Program.cs's own AddDbContextFactory(...UseNpgsql...) call already registered Npgsql's
    // internal EF services into the app's shared IServiceCollection. Removing the
    // DbContextOptions<T>/IDbContextFactory<T>/T registrations below doesn't remove those - EF
    // then finds both Npgsql's and InMemory's internal services in the same container and throws
    // "Only a single database provider can be registered". Giving InMemory its own isolated
    // internal service provider sidesteps the collision entirely instead of trying to surgically
    // un-register Npgsql's services.
    private readonly IServiceProvider _inMemoryServiceProvider = new ServiceCollection()
        .AddEntityFrameworkInMemoryDatabase()
        .BuildServiceProvider();

    public const string SeedAdminPassword = "Integration-Test-Admin-Pw1!";

    // What the app sees as GitHub's kiosk releases. Empty by default; tests add to it.
    public FakeGitHubClientReleaseSource GitHubReleases { get; } = new();

    public CustomWebApplicationFactory()
    {
        // Program.cs's per-signal AddOtlpExporter() calls read the OTEL_* variables from the
        // machine running the tests - e.g. a developer's real Seq server. Overriding them here keeps
        // the test host hermetic regardless of the local machine's environment; port 1 fails the
        // connection immediately rather than actually reaching anything, and metrics and logs are
        // not exported at all.
        Environment.SetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT", "http://127.0.0.1:1");
        Environment.SetEnvironmentVariable("OTEL_EXPORTER_OTLP_TRACES_ENDPOINT", "http://127.0.0.1:1");
        Environment.SetEnvironmentVariable("OTEL_METRICS_EXPORTER", "none");
        Environment.SetEnvironmentVariable("OTEL_LOGS_EXPORTER", "none");
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // "Development" avoids two things that would otherwise break this host: the
        // HTTPS-redirection/HSTS/forwarded-headers middleware Program.cs only adds outside
        // Development (this test client talks plain HTTP), and the explicit
        // Database.MigrateAsync() call Program.cs only makes outside Development - relational
        // migrations aren't a concept the EF InMemory provider supports and would throw.
        builder.UseEnvironment("Development");

        builder.UseSetting("Seed:AdminPassword", SeedAdminPassword);

        // Program.cs throws at startup if this is empty (see the guard clause right before
        // AddDbContextFactory). The value itself is never actually connected to - the
        // Npgsql-configured registration this satisfies gets removed and replaced below.
        builder.UseSetting("ConnectionStrings:DefaultConnection", "Host=unused;Database=unused;Username=unused;Password=unused");

        builder.ConfigureServices(services =>
        {
            services.RemoveAll<DbContextOptions<ApplicationDbContext>>();
            services.RemoveAll<IDbContextFactory<ApplicationDbContext>>();
            services.RemoveAll<ApplicationDbContext>();

            // AddDbContextFactory also registers ApplicationDbContext itself as directly
            // injectable (Identity's UserStore/RoleStore and DatabaseSeeder both take a
            // directly-injected ApplicationDbContext, not the factory) - one call here keeps
            // both resolution paths pointed at the same named in-memory database.
            services.AddDbContextFactory<ApplicationDbContext>(options =>
            {
                options.UseInMemoryDatabase(_databaseName);
                options.UseInternalServiceProvider(_inMemoryServiceProvider);
            });

            // Re-applied because the AddDbContextFactory above put back EF's own (untenanted)
            // factory - without this the test host wouldn't exercise company filtering at all.
            services.AddCompanyTenancy();

            // The kiosk release catalogue reads GitHub; keep the test host off the network.
            services.RemoveAll<IGitHubClientReleaseSource>();
            services.AddSingleton(GitHubReleases);
            services.AddSingleton<IGitHubClientReleaseSource>(sp => sp.GetRequiredService<FakeGitHubClientReleaseSource>());

            // So that a disposed server leaves memory. An HTTP client's handler would otherwise keep it
            // for two minutes.
            services.AddHostedService<TestServerRelease>();
            services.ConfigureHttpClientDefaults(x => x.SetHandlerLifetime(TimeSpan.FromSeconds(1)));
        });
    }
}
