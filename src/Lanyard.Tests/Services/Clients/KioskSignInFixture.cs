using Lanyard.Application.Services;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Application.Services.VideoStreaming;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Clients;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.Clients;

// A kiosk called Arena PC whose first screen asks for sign-in, with Amy and Ben clocked in at its
// location. Everything is the real thing except the clock and the database.
internal sealed class KioskSignInFixture
{
    public const string AmyPin = "1234";
    public const string BenPin = "5678";

    public required DbContextOptions<ApplicationDbContext> Options { get; init; }
    public required TestClock Clock { get; init; }
    public required Company Company { get; init; }
    public required Location Location { get; init; }
    public required UserProfile Amy { get; init; }
    public required UserProfile Ben { get; init; }
    public required Guid KioskId { get; init; }
    public required string Token { get; init; }
    public required VideoStreamTokenService ViewerTokens { get; init; }
    public required TerminalEphemeralTokenService Tokens { get; init; }
    public required TerminalEventBus Bus { get; init; }
    public required ClockInPinService Pins { get; init; }
    public required KioskSessionService Sessions { get; init; }
    public required KioskSignInService SignIn { get; init; }
    public required KioskQrCodes QrCodes { get; init; }
    public required TimeEntryService TimeEntries { get; init; }
    public required ClockInTerminal Terminal { get; init; }

    public static Task<KioskSignInFixture> CreateAsync() => CreateAsync(SchedulingTestHelpers.GetInMemoryOptions());

    public static async Task<KioskSignInFixture> CreateAsync(DbContextOptions<ApplicationDbContext> options)
    {
        (Company company, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(options);
        UserProfile amy = await SchedulingTestHelpers.SeedUserAsync(options, location, "Amy");
        UserProfile ben = await SchedulingTestHelpers.SeedUserAsync(options, location, "Ben");
        ClockInTerminal terminal = await SchedulingTestHelpers.SeedTerminalAsync(options, location);
        TestClock clock = new(new DateTime(2026, 12, 28, 10, 0, 0));
        ISystemDbContextFactory factory = SchedulingTestHelpers.GetFactory(options);
        Guid kioskId = Guid.NewGuid();

        await using (ApplicationDbContext ctx = new(options))
        {
            ProjectionProgram show = new() { Id = Guid.NewGuid(), CompanyId = company.Id, Name = "Arena" };
            ctx.ProjectionPrograms.Add(show);
            ctx.Clients.Add(new Client { Id = kioskId, CompanyId = company.Id, Name = "Arena PC", LocationId = location.Id, SignInEnabled = true, CreateDate = clock.UtcNow });

            foreach (int display in new[] { 0, 1 })
            {
                ctx.ClientProjectionSettings.Add(new ClientProjectionSettings
                {
                    Id = Guid.NewGuid(), ClientId = kioskId, DisplayIndex = display, ProjectionProgramId = show.Id, IsActive = true,
                    SignInMode = KioskSignInMode.HideEverything
                });
            }

            foreach (UserProfile person in new[] { amy, ben })
            {
                ctx.TimeEntries.Add(new TimeEntry
                {
                    Id = Guid.NewGuid(), LocationId = location.Id, UserId = person.Id, IsActive = true,
                    ClockInUtc = clock.UtcNow.AddHours(-1), ClockInMethod = ClockMethod.Pin
                });
            }

            await ctx.SaveChangesAsync();
        }

        ClockInPinService pins = new(factory, new PasswordHasher<UserProfile>());
        await pins.SetOwnPinAsync(amy.Id, AmyPin);
        await pins.SetOwnPinAsync(ben.Id, BenPin);

        VideoStreamTokenService viewerTokens = new(new EphemeralDataProtectionProvider(), clock, null);
        TerminalEphemeralTokenService tokens = new(clock);
        TerminalEventBus bus = new();
        KioskSessionService sessions = new(factory, viewerTokens, bus, clock, NullLogger<KioskSessionService>.Instance);

        KioskQrCodes qrCodes = new(clock);

        return new KioskSignInFixture
        {
            QrCodes = qrCodes,
            Options = options, Clock = clock, Company = company, Location = location, Amy = amy, Ben = ben,
            KioskId = kioskId, Token = viewerTokens.IssueViewerToken(kioskId), ViewerTokens = viewerTokens,
            Tokens = tokens, Bus = bus, Pins = pins, Sessions = sessions, Terminal = terminal,
            SignIn = new KioskSignInService(factory, sessions, new KioskPinThrottle(clock), pins, tokens, viewerTokens, qrCodes, clock, NullLogger<KioskSignInService>.Instance),
            TimeEntries = new TimeEntryService(factory, pins,
                new ClockInTerminalService(factory, clock, NullLogger<ClockInTerminalService>.Instance),
                new SchedulingSettingsService(factory), tokens, bus, clock, NullLogger<TimeEntryService>.Instance)
        };
    }

    // The server started again: nothing held in memory, the same database and viewer tokens.
    public KioskSessionService Restarted() =>
        new(SchedulingTestHelpers.GetFactory(Options), ViewerTokens, new TerminalEventBus(), Clock, NullLogger<KioskSessionService>.Instance);

    public KioskPage Page(int display = 0) => Sessions.OpenPage(KioskId, display, Token);

    // The first screen also takes QR codes and, without input, only those.
    public Task AllowQrAsync(bool hasInput = true) => ChangeAsync(async ctx =>
    {
        (await ctx.Clients.SingleAsync()).SignInWithQr = true;
        (await ctx.ClientProjectionSettings.SingleAsync(x => x.DisplayIndex == 0)).HasInput = hasInput;
    });

    public async Task<string> QrCodeAsync(KioskPage page)
    {
        Result<string> code = await SignIn.IssueQrCodeAsync(page);
        Assert.IsTrue(code.IsSuccess, code.Error);

        return code.Data!;
    }

    public async Task<KioskSession> SignInAsync(KioskPage page, UserProfile person)
    {
        Result<KioskSession> result = await SignIn.SignInWithPinAsync(page, person.Id, person.Id == Amy.Id ? AmyPin : BenPin);
        Assert.IsTrue(result.IsSuccess, result.Error);

        return result.Data!;
    }

    // Time passing on a page that is still open and connected, but not touched.
    public void Wait(KioskPage page, TimeSpan time)
    {
        for (TimeSpan left = time; left > TimeSpan.Zero; left -= TimeSpan.FromSeconds(5))
        {
            Clock.Advance(left < TimeSpan.FromSeconds(5) ? left : TimeSpan.FromSeconds(5));
            Sessions.Seen(page);
        }
    }

    public async Task ChangeAsync(Func<ApplicationDbContext, Task> change)
    {
        await using ApplicationDbContext ctx = new(Options);
        await change(ctx);
        await ctx.SaveChangesAsync();
    }

    public async Task<List<KioskSignIn>> RecordsAsync()
    {
        await using ApplicationDbContext ctx = new(Options);
        return await ctx.KioskSignIns.AsNoTracking().OrderBy(x => x.StartedAtUtc).ToListAsync();
    }

    // Ends found while reading are written in the background.
    public async Task<KioskSignIn> EndedRecordAsync(Guid signInId)
    {
        for (int i = 0; i < 100; i++)
        {
            KioskSignIn row = (await RecordsAsync()).Single(x => x.Id == signInId);

            if (row.EndedAtUtc is not null)
            {
                return row;
            }

            await Task.Delay(20);
        }

        throw new AssertFailedException("The sign-in's end was never recorded.");
    }
}
