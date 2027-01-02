using System.Security.Claims;
using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.ClientReleases;
using Lanyard.Application.Services.Tenancy;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.Models;
using Lanyard.Tests.Integration;
using Lanyard.Tests.Postgres;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Lanyard.Tests.VirtualKiosk;

// The real Lanyard server for the virtual kiosk: everything Program.cs sets up, listening on a real
// port, over a throwaway Postgres database built from the real migrations. (The integration tests'
// CustomWebApplicationFactory has no port another program could connect to, and no real database.)
//
// It runs inside the test, so a scenario can use the server's own services to do what an Admin
// does in the browser. That keeps the scenarios off the pages themselves, which change often.
internal sealed class VirtualKioskServer : WebApplicationFactory<Program>
{
    private readonly PostgresTestDatabase _database;
    private readonly ILoggerProvider _log;
    private readonly Action<IServiceCollection>? _changes;

    public int Port { get; private set; }

    private VirtualKioskServer(PostgresTestDatabase database, LineLog log, Action<IServiceCollection>? changes)
    {
        _database = database;
        _changes = changes;
        _log = new LineLogLoggerProvider(log);

        // Read straight from the environment by the exporters, so a developer's own Seq server
        // would otherwise be sent everything (see CustomWebApplicationFactory). KioskProcess takes
        // them back out for the kiosk, which has its own idea of what they mean.
        Environment.SetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT", "http://127.0.0.1:1");
        Environment.SetEnvironmentVariable("OTEL_EXPORTER_OTLP_TRACES_ENDPOINT", "http://127.0.0.1:1");
        Environment.SetEnvironmentVariable("OTEL_METRICS_EXPORTER", "none");
        Environment.SetEnvironmentVariable("OTEL_LOGS_EXPORTER", "none");

        UseKestrel(0);
    }

    // changes: for a scenario that can't wait as long as the real server does.
    public static VirtualKioskServer Start(PostgresTestDatabase database, LineLog log, Action<IServiceCollection>? changes = null)
    {
        VirtualKioskServer server = new(database, log, changes);

        try
        {
            server.StartServer();

            string address = server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            server.Port = new Uri(address).Port;

            return server;
        }
        catch
        {
            server.Dispose();
            throw;
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // Development, as the integration tests use: plain http on localhost, and no migrating at
        // start-up (the database arrives migrated).
        builder.UseEnvironment("Development");
        builder.UseSetting("Seed:AdminPassword", CustomWebApplicationFactory.SeedAdminPassword);
        builder.UseSetting("ConnectionStrings:DefaultConnection", _database.ConnectionString);

        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            // Added last, so it also beats a developer's appsettings.local.json: nothing a scenario
            // does should be able to send a real email.
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Email:ResendApiKey"] = string.Empty,
                ["Demo:Enabled"] = "false"
            });
        });

        builder.ConfigureLogging(logging =>
        {
            logging.ClearProviders();
            logging.AddProvider(_log);
        });

        builder.ConfigureServices(services =>
        {
            // Program.cs has already registered these from its own connection string, and a
            // developer's appsettings.local.json is read after the setting above. Registering them
            // again is what makes sure a scenario can only ever touch its own database.
            services.RemoveAll<DbContextOptions<ApplicationDbContext>>();
            services.RemoveAll<IDbContextFactory<ApplicationDbContext>>();
            services.RemoveAll<ApplicationDbContext>();

            services.AddDbContextFactory<ApplicationDbContext>(options => options.UseNpgsql(_database.ConnectionString, npgsql =>
            {
                npgsql.MigrationsAssembly("Lanyard.Infrastructure");
                npgsql.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery);
            }));

            services.AddCompanyTenancy();

            // Kiosks ask the server which version to run, and the server would ask GitHub.
            services.RemoveAll<IGitHubClientReleaseSource>();
            services.AddSingleton<IGitHubClientReleaseSource>(new FakeGitHubClientReleaseSource());
            _changes?.Invoke(services);
        });
    }

    // Runs something as the seeded Admin, signed in to the seed company, the way a page they had
    // open would: the same services in a scope of its own, with them as the signed-in user.
    public async Task<T> AsAdminAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        await using AsyncServiceScope scope = Services.CreateAsyncScope();

        UserManager<UserProfile> users = scope.ServiceProvider.GetRequiredService<UserManager<UserProfile>>();
        UserProfile admin = await users.FindByNameAsync("admin")
            ?? throw new VirtualKioskException("The server didn't create its admin user at start-up.");

        ClaimsPrincipal signedIn = await scope.ServiceProvider.GetRequiredService<IUserClaimsPrincipalFactory<UserProfile>>().CreateAsync(admin);
        int companyId = await KioskTestSupport.GetSeedCompanyIdAsync(this);
        ((ClaimsIdentity)signedIn.Identity!).AddClaim(new Claim(LocationClaimTypes.CompanyId, companyId.ToString()));

        ServerAuthenticationStateProvider authentication = (ServerAuthenticationStateProvider)scope.ServiceProvider.GetRequiredService<AuthenticationStateProvider>();
        authentication.SetAuthenticationState(Task.FromResult(new AuthenticationState(signedIn)));

        return await action(scope.ServiceProvider);
    }

    // Every company's data, for setting a scenario up and checking what the kiosk told the server.
    public async Task<ApplicationDbContext> OpenDatabaseAsync() =>
        await Services.GetRequiredService<ISystemDbContextFactory>().CreateDbContextAsync();

    private sealed class LineLogLoggerProvider(LineLog log) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new LineLogLogger(log, categoryName[(categoryName.LastIndexOf('.') + 1)..]);

        public void Dispose()
        {
            // The scenario owns the log: it's still wanted after the server has stopped.
        }
    }

    private sealed class LineLogLogger(LineLog log, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            log.Add($"{logLevel} {category}: {formatter(state, exception)}{(exception is null ? "" : $"{Environment.NewLine}{exception}")}");
        }
    }
}
