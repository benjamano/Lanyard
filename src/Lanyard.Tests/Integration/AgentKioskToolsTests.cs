using System.Text.Json;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Lanyard.Shared.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Client;

namespace Lanyard.Tests.Integration;

[TestClass]
public class AgentKioskToolsTests : AgentMcpTestBase
{
    private readonly Guid _kiosk = Guid.NewGuid();
    private readonly Guid _theirs = Guid.NewGuid();

    private async Task<McpClient> StartAsync(string userName, params string[] roles)
    {
        await KioskTestSupport.RegisterKioskAsync(_factory, _kiosk, ApplicationDbContext.SeedPlay2DayCompanyId, "Arena PC");
        await KioskTestSupport.RegisterKioskAsync(_factory, _theirs, await KioskTestSupport.AddCompanyAsync(_factory, "Other Co"), "Their PC");

        return await ConnectAsync((await MakeKeyAsync(await AddUserAsync(userName, roles))).Token);
    }

    [TestMethod]
    public async Task AnAdmin_SeesAndChangesTheirOwnKiosks()
    {
        await using McpClient client = await StartAsync("kioskadmin", "Admin");

        string list = (await CallAsync(client, "lanyard_kiosks_list")).GetRawText();
        StringAssert.Contains(list, "Arena PC");
        StringAssert.Contains(list, "\"hasLaserTag\":false");
        Assert.IsFalse(list.Contains("Their PC"));

        JsonElement changed = await CallAsync(client, "lanyard_kiosks_update", new { kioskId = _kiosk, name = "Reception", locationId = Ipswich, bassDb = 4 });
        Assert.AreEqual(0, changed.GetProperty("notSaved").GetArrayLength());

        JsonElement settings = (await CallAsync(client, "lanyard_kiosks_get", new { kioskId = _kiosk })).GetProperty("settings");
        Assert.AreEqual("Reception", settings.GetProperty("name").GetString());
        Assert.AreEqual(Ipswich, settings.GetProperty("locationId").GetInt32());
        Assert.AreEqual(4, settings.GetProperty("equaliser").GetProperty("bassDb").GetInt32());

        // Only what was passed changed.
        await CallAsync(client, "lanyard_kiosks_update", new { kioskId = _kiosk, partyRoom = "Jungle" });
        settings = (await CallAsync(client, "lanyard_kiosks_get", new { kioskId = _kiosk })).GetProperty("settings");
        Assert.AreEqual("Reception", settings.GetProperty("name").GetString());
        Assert.AreEqual("Jungle", settings.GetProperty("partyRoom").GetString());

        StringAssert.Contains(await RefusalAsync(client, "lanyard_kiosks_update", new { kioskId = _kiosk, name = "X", musicCacheMb = 1 }), "Nothing was saved");
        StringAssert.Contains(await RefusalAsync(client, "lanyard_kiosks_update", new { kioskId = _kiosk, locationId = 987654 }), "locationId");
        StringAssert.Contains(await RefusalAsync(client, "lanyard_kiosks_update", new { kioskId = _kiosk, restartTime = "04:00" }), "autoRestart");
        StringAssert.Contains(await RefusalAsync(client, "lanyard_kiosks_update", new { kioskId = _kiosk, laserBoxIp = "nonsense" }), "laserBoxIp");
        StringAssert.Contains(await RefusalAsync(client, "lanyard_kiosks_restart", new { kioskId = _kiosk }), "not currently connected");

        // The nightly test is off until it's asked for, with something to test.
        Assert.IsFalse(settings.GetProperty("nightlyTest").GetProperty("on").GetBoolean());
        StringAssert.Contains(await RefusalAsync(client, "lanyard_kiosks_update", new { kioskId = _kiosk, nightlyTest = true }), "Pick at least one thing to test");
        StringAssert.Contains(await RefusalAsync(client, "lanyard_kiosks_update", new { kioskId = _kiosk, nightlyTestTime = "03:00" }), "nightlyTest");
        changed = await CallAsync(client, "lanyard_kiosks_update", new { kioskId = _kiosk, nightlyTest = true, nightlyTestTime = "03:00", nightlyTestParts = new[] { "Speakers", "Camera" } });
        Assert.AreEqual(0, changed.GetProperty("notSaved").GetArrayLength());
        JsonElement nightly = changed.GetProperty("settings").GetProperty("nightlyTest");
        Assert.IsTrue(nightly.GetProperty("on").GetBoolean());
        Assert.AreEqual("03:00", nightly.GetProperty("time").GetString());
        Assert.IsFalse(nightly.GetProperty("afterRestart").GetBoolean(), "A time on its own means that time");
        CollectionAssert.AreEqual(new[] { "Speakers", "Camera" }, nightly.GetProperty("parts").EnumerateArray().Select(x => x.GetString()).ToArray());
    }

    [TestMethod]
    public async Task AKiosksTimeline_SaysWhatHappenedAroundATime()
    {
        await using McpClient client = await StartAsync("kioskadmin", "Admin");
        DateTime crash = new(2026, 12, 27, 17, 17, 0, DateTimeKind.Utc);

        await using (AsyncServiceScope scope = _factory.Services.CreateAsyncScope())
        {
            await using ApplicationDbContext ctx = await scope.ServiceProvider.GetRequiredService<Lanyard.Infrastructure.DataAccess.Tenancy.ISystemDbContextFactory>().CreateDbContextAsync();

            KioskEvent Event(Infrastructure.Enum.KioskEventKind kind, int seconds, Infrastructure.Enum.KioskEventCause? cause = null) => new()
            {
                Id = Guid.NewGuid(), CompanyId = ApplicationDbContext.SeedPlay2DayCompanyId, ClientId = _kiosk, Kind = kind, Cause = cause, AtUtc = crash.AddSeconds(seconds)
            };

            ctx.KioskEvents.AddRange(
                Event(Infrastructure.Enum.KioskEventKind.Disconnected, 0),
                Event(Infrastructure.Enum.KioskEventKind.AppRestarted, 5, Infrastructure.Enum.KioskEventCause.Unexpected),
                Event(Infrastructure.Enum.KioskEventKind.Connected, 20),
                Event(Infrastructure.Enum.KioskEventKind.GameStarted, 7200));
            await ctx.SaveChangesAsync();
        }

        JsonElement timeline = await CallAsync(client, "lanyard_kiosks_timeline", new { kioskId = _kiosk, around = "2026-12-27 17:30" });
        JsonElement only = timeline.GetProperty("happened").EnumerateArray().Single();
        Assert.AreEqual("2026-12-27 17:17:00", only.GetProperty("time").GetString());
        Assert.AreEqual("AppCrashed", only.GetProperty("kind").GetString());
        Assert.IsTrue(only.GetProperty("problem").GetBoolean());
        Assert.AreEqual("2026-12-27 17:17", timeline.GetProperty("keptSince").GetString());

        StringAssert.Contains(await RefusalAsync(client, "lanyard_kiosks_timeline", new { kioskId = _kiosk, around = "2026-12-27 17:30", from = "2026-12-27 17:00" }), "not both");
        StringAssert.Contains(await RefusalAsync(client, "lanyard_kiosks_timeline", new { kioskId = _kiosk, from = "2026-12-01 00:00", until = "2026-12-27 17:00" }), "7 days");
    }

    [TestMethod]
    public async Task AnotherCompanysKiosk_IsRefusedByEveryTool()
    {
        await using McpClient client = await StartAsync("kioskadmin", "Admin");

        foreach ((string tool, object args) in new (string, object)[]
        {
            ("lanyard_kiosks_get", new { kioskId = _theirs }),
            ("lanyard_kiosks_update", new { kioskId = _theirs, name = "Mine now" }),
            ("lanyard_kiosks_restart", new { kioskId = _theirs }),
            ("lanyard_kiosks_update_now", new { kioskId = _theirs }),
            ("lanyard_kiosks_identify_screens", new { kioskId = _theirs }),
            ("lanyard_kiosks_offline_content", new { kioskId = _theirs }),
            ("lanyard_kiosks_renew_credential", new { kioskId = _theirs }),
            ("lanyard_kiosks_revoke", new { kioskId = _theirs }),
            ("lanyard_kiosks_log", new { kioskId = _theirs }),
            ("lanyard_kiosks_log", new { kioskId = _theirs, errorsOnly = true }),
            ("lanyard_kiosks_timeline", new { kioskId = _theirs }),
            ("lanyard_kiosks_screenshots", new { kioskId = _theirs }),
            ("lanyard_kiosks_self_test", new { kioskId = _theirs, parts = new[] { "Speakers" } }),
            ("lanyard_kiosks_self_test_history", new { kioskId = _theirs }),
            ("lanyard_kiosk_screens_list", new { kioskId = _theirs }),
            ("lanyard_kiosk_screens_add", new { kioskId = _theirs, display = 0, showId = Guid.NewGuid() }),
            ("lanyard_captures_list", new { kioskId = _theirs }),
            ("lanyard_captures_record", new { kioskId = _theirs }),
            ("lanyard_captures_replay", new { kioskId = _theirs, recordingId = Guid.NewGuid() }),
            ("lanyard_captures_stop", new { kioskId = _theirs }),
            ("lanyard_laser_guns_list", new { kioskId = _theirs }),
            ("lanyard_laser_guns_name", new { kioskId = _theirs, guns = new[] { new { gun = 1, name = "Fox" } } }),
            ("lanyard_laser_games", new { kioskId = _theirs }),
            ("lanyard_laser_leaderboard", new { kioskId = _theirs }),
            ("lanyard_shows_control", new { kioskId = _theirs, action = "Stop" }),
            ("lanyard_lighting_get", new { kioskId = _theirs }),
            ("lanyard_lighting_set_levels", new { kioskId = _theirs, levels = new[] { new { channel = 1, value = 255 } } }),
            ("lanyard_lighting_set_output", new { kioskId = _theirs, blackout = true }),
            ("lanyard_lighting_stop_scenes", new { kioskId = _theirs }),
            ("lanyard_lighting_scenes_add", new { kioskId = _theirs, name = "Mine" }),
            ("lanyard_lighting_fixtures", new { kioskId = _theirs }),
            ("lanyard_lighting_fixtures_save", new { kioskId = _theirs, name = "Mine", startChannel = 1, modeId = Guid.NewGuid() })
        })
        {
            StringAssert.Contains(await RefusalAsync(client, tool, args), "There is no kiosk with that id.", tool);
        }
    }

    [TestMethod]
    public async Task AManager_IsNotOfferedTheAdminTools()
    {
        await using McpClient client = await StartAsync("kioskmanager", "Manager", "CanUseAiAgents");
        HashSet<string> tools = [.. (await client.ListToolsAsync()).Select(x => x.Name)];

        Assert.IsTrue(tools.Contains("lanyard_shows_list"));
        Assert.IsFalse(tools.Any(x => x.StartsWith("lanyard_kiosks_") || x.StartsWith("lanyard_kiosk_screens_") || x.StartsWith("lanyard_captures_")
            || x.StartsWith("lanyard_lighting_") || x.StartsWith("lanyard_releases_") || x.StartsWith("lanyard_laser_guns_")), string.Join(", ", tools));
        await RefusalAsync(client, "lanyard_kiosks_list");
        await RefusalAsync(client, "lanyard_kiosks_restart", new { kioskId = _kiosk });
        await RefusalAsync(client, "lanyard_releases_list");
    }

    [TestMethod]
    public async Task Releases_AreForPlatformAdminsOnly()
    {
        await using McpClient client = await StartAsync("kioskadmin", "Admin");

        Assert.IsFalse((await client.ListToolsAsync()).Any(x => x.Name.StartsWith("lanyard_releases_")));
        await RefusalAsync(client, "lanyard_releases_promote", new { version = "1.0.0" });
    }

    [TestMethod]
    public async Task Restart_ReachesTheConnectedKiosk()
    {
        await using McpClient client = await StartAsync("kioskadmin", "Admin");
        Guid id = Guid.NewGuid();
        string token = await KioskTestSupport.RegisterKioskWithCredentialAsync(_factory, id, ApplicationDbContext.SeedPlay2DayCompanyId);
        ClientRestartType? asked = null;

        await using HubConnection kiosk = KioskTestSupport.CreateCredentialConnection(_factory, token, id);
        kiosk.On<ClientRestartType, bool>("RestartClient", type =>
        {
            asked = type;
            return true;
        });
        await kiosk.StartAsync();

        await WaitForKioskAsync(client, id);

        await CallAsync(client, "lanyard_kiosks_restart", new { kioskId = id, wholePc = true });
        Assert.AreEqual(ClientRestartType.Computer, asked);
    }

    [TestMethod]
    public async Task TheLogKeptOnAKiosksDisk_CanBeSearched_AndOnlyThatKioskCanAnswer()
    {
        await using McpClient client = await StartAsync("kioskadmin", "Admin");
        Guid id = Guid.NewGuid(), other = Guid.NewGuid();
        string token = await KioskTestSupport.RegisterKioskWithCredentialAsync(_factory, id, ApplicationDbContext.SeedPlay2DayCompanyId);
        string otherToken = await KioskTestSupport.RegisterKioskWithCredentialAsync(_factory, other, ApplicationDbContext.SeedPlay2DayCompanyId);
        KioskHistoryRequestDTO? asked = null;

        await using HubConnection otherKiosk = KioskTestSupport.CreateCredentialConnection(_factory, otherToken, other);
        await otherKiosk.StartAsync();

        await using HubConnection kiosk = KioskTestSupport.CreateCredentialConnection(_factory, token, id);
        kiosk.On<KioskHistoryRequestDTO, bool>(ClientHubMethods.RequestKioskHistory, request =>
        {
            asked = request;
            _ = Task.Run(async () =>
            {
                await otherKiosk.InvokeAsync(ClientHubMethods.SendKioskHistory, Reply(request, "Not this one"));
                await kiosk.InvokeAsync(ClientHubMethods.SendKioskHistory, Reply(request, "Opening http://x?secret=hunter2"));
            });

            return true;
        });
        await kiosk.StartAsync();
        await WaitForKioskAsync(client, id);
        await WaitForKioskAsync(client, other);

        JsonElement log = await CallAsync(client, "lanyard_kiosks_log", new { kioskId = id, from = "2027-01-31 14:30", until = "2027-01-31 14:30", errorsOnly = true, contains = "camera", take = 7, before = "20270131-12" });

        Assert.AreEqual("Opening http://x?secret=[REDACTED]", log.GetProperty("lines").EnumerateArray().Single().GetProperty("message").GetString());
        Assert.AreEqual("20270131-3", log.GetProperty("olderLinesBefore").GetString());
        KioskLogSearchDTO search = asked!.Log!;
        Assert.AreEqual(new DateTime(2027, 1, 31, 14, 30, 0), search.FromUtc);
        Assert.AreEqual(new DateTime(2027, 1, 31, 14, 31, 0).AddTicks(-1), search.ToUtc);
        Assert.AreEqual("Error", search.MinimumLevel);
        Assert.AreEqual("camera", search.Contains);
        Assert.AreEqual("20270131-12", search.Before);
        Assert.AreEqual(7, search.MaxLines);

        // The other kiosk has no handler, like one from before 1.0.57.
        StringAssert.Contains(await RefusalAsync(client, "lanyard_kiosks_log", new { kioskId = other, errorsOnly = true }), "1.0.57");
        StringAssert.Contains(await RefusalAsync(client, "lanyard_kiosks_log", new { kioskId = _kiosk, errorsOnly = true }), "isn't connected");
        StringAssert.Contains(await RefusalAsync(client, "lanyard_kiosks_log", new { kioskId = id, before = "nonsense" }), "olderLinesBefore");
        StringAssert.Contains(await RefusalAsync(client, "lanyard_kiosks_log", new { kioskId = id, from = "yesterday" }), "from must be");
        StringAssert.Contains(await RefusalAsync(client, "lanyard_kiosks_log", new { kioskId = id, lastFetched = true, errorsOnly = true }), "lastFetched");

        static KioskHistoryReplyDTO Reply(KioskHistoryRequestDTO request, string message) => new()
        {
            RequestId = request.RequestId,
            Log = new KioskLogPageDTO { Before = "20270131-3", Lines = [new ClientLogLineDTO { TimestampUtc = DateTime.UtcNow, Level = "Error", Category = "Test", Message = message }] }
        };
    }

    [TestMethod]
    public async Task TheLaserGamesAKioskRecordsByItself_CanBeListedAndRead()
    {
        await using McpClient client = await StartAsync("kioskadmin", "Admin");
        Guid id = Guid.NewGuid();
        string token = await KioskTestSupport.RegisterKioskWithCredentialAsync(_factory, id, ApplicationDbContext.SeedPlay2DayCompanyId);
        DateTime started = new(2027, 1, 31, 14, 30, 5, DateTimeKind.Utc);
        LaserPacketSearchDTO? asked = null;

        await using HubConnection kiosk = KioskTestSupport.CreateCredentialConnection(_factory, token, id);
        kiosk.On<KioskHistoryRequestDTO, bool>(ClientHubMethods.RequestKioskHistory, request =>
        {
            asked = request.Packets;
            KioskHistoryReplyDTO reply = new() { RequestId = request.RequestId };

            if (request.Games is not null)
            {
                reply.Games = new LaserGameListDTO { KeptSinceUtc = started, Games = [new RecordedLaserGameDTO { Id = "20270131-143005", StartedUtc = started, EndedUtc = started.AddMinutes(10), Packets = 2, Unrecognised = 1 }] };
            }
            else
            {
                reply.Packets = new LaserPacketPageDTO
                {
                    StartedUtc = started,
                    After = 2,
                    Packets = [new RecordedLaserPacketDTO { Number = 1, OffsetMs = -1500, Payload = "5,11,1,2"u8.ToArray() }, new RecordedLaserPacketDTO { Number = 2, Payload = "7,xxx"u8.ToArray(), Masked = true }]
                };
            }

            _ = Task.Run(() => kiosk.InvokeAsync(ClientHubMethods.SendKioskHistory, reply));

            return true;
        });
        await kiosk.StartAsync();
        await WaitForKioskAsync(client, id);

        JsonElement games = await CallAsync(client, "lanyard_captures_games", new { kioskId = id, from = "2027-01-31 14:00" });
        JsonElement game = games.GetProperty("games").EnumerateArray().Single();
        Assert.AreEqual("2027-01-31 14:30:05", game.GetProperty("startedAt").GetString());
        Assert.AreEqual(1, game.GetProperty("notRecognised").GetInt32());

        JsonElement page = await CallAsync(client, "lanyard_captures_packets", new { kioskId = id, gameId = "20270131-143005", notRecognisedOnly = true, fromSeconds = -2, after = 5, take = 9 });
        Assert.AreEqual(2, page.GetProperty("nextAfter").GetInt32());
        JsonElement[] packets = [.. page.GetProperty("packets").EnumerateArray()];
        Assert.AreEqual(-1.5, packets[0].GetProperty("seconds").GetDouble());
        Assert.AreEqual("Hit", packets[0].GetProperty("kind").GetString());
        Assert.AreEqual("11", packets[0].GetProperty("fields").GetProperty("gunHit").GetString());
        Assert.IsFalse(packets[1].GetProperty("recognised").GetBoolean());
        Assert.IsTrue(packets[1].GetProperty("lettersHidden").GetBoolean());
        Assert.AreEqual("372c787878", packets[1].GetProperty("hex").GetString());

        Assert.IsTrue(asked!.UnrecognisedOnly);
        Assert.AreEqual(-2, asked.FromSeconds);
        Assert.AreEqual(5, asked.After);
        Assert.AreEqual(9, asked.MaxPackets);

        StringAssert.Contains(await RefusalAsync(client, "lanyard_captures_packets", new { kioskId = id, gameId = "../secrets" }), "gameId must be");
        StringAssert.Contains(await RefusalAsync(client, "lanyard_captures_games", new { kioskId = _theirs }), "no kiosk");
        StringAssert.Contains(await RefusalAsync(client, "lanyard_captures_packets", new { kioskId = _theirs, gameId = "20270131-143005" }), "no kiosk");
    }

    // A kiosk counts as connected a moment after its connection is saved.
    private async Task WaitForKioskAsync(McpClient client, Guid id)
    {
        for (int attempt = 0; attempt < 50; attempt++)
        {
            if ((await CallAsync(client, "lanyard_kiosks_list")).EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == id).GetProperty("connected").GetBoolean())
            {
                return;
            }

            await Task.Delay(100);
        }

        Assert.Fail("The test kiosk never showed as connected.");
    }

    [TestMethod]
    public async Task Screens_CanBeSetUpScheduledAndRemoved()
    {
        await using McpClient client = await StartAsync("kioskadmin", "Admin");
        await WithDbAsync(async (ctx, _) =>
        {
            ctx.ClientAvailableScreens.Add(new ClientAvailableScreen { Id = Guid.NewGuid(), ClientId = _kiosk, Name = "TV", Width = 1920, Height = 1080, Index = 1, IsActive = true });
            await ctx.SaveChangesAsync();
        });

        Guid show = (await CallAsync(client, "lanyard_shows_add", new { name = "Welcome" })).GetProperty("id").GetGuid();
        object[] scenes = [new { layers = new[] { new { slot = 0, kind = "Text", settings = new { text = "Hello" } } } }];
        await CallAsync(client, "lanyard_shows_save_scenes", new { showId = show, scenes });

        StringAssert.Contains(await RefusalAsync(client, "lanyard_kiosk_screens_add", new { kioskId = _kiosk, display = 0, showId = show }), "no screen");
        StringAssert.Contains(await RefusalAsync(client, "lanyard_kiosk_screens_add", new { kioskId = _kiosk, display = 1, showId = Guid.NewGuid() }), "no show");

        JsonElement added = await CallAsync(client, "lanyard_kiosk_screens_add", new { kioskId = _kiosk, display = 1, showId = show });
        Guid screen = added.GetProperty("screenId").GetGuid();
        Assert.AreEqual(1920, added.GetProperty("width").GetInt32());

        // Staff sign-in is off until it's asked for, and needs a location.
        object before = new { kioskId = _kiosk, staffSignIn = true, screensBeforeSignIn = new[] { new { display = 1, beforeSignIn = "HideEverything" } } };
        StringAssert.Contains(await RefusalAsync(client, "lanyard_kiosks_update", before), "location");
        await CallAsync(client, "lanyard_kiosks_update", new { kioskId = _kiosk, locationId = Ipswich });
        JsonElement signIn = (await CallAsync(client, "lanyard_kiosks_update", before)).GetProperty("settings").GetProperty("staffSignIn");
        Assert.IsTrue(signIn.GetProperty("on").GetBoolean());
        Assert.AreEqual("HideEverything", signIn.GetProperty("screens")[0].GetProperty("beforeSignIn").GetString());
        StringAssert.Contains(await RefusalAsync(client, "lanyard_kiosks_update", new { kioskId = _kiosk, signOutAfterMinutes = 3 }), "signOutAfterMinutes");
        JsonElement chosen = (await CallAsync(client, "lanyard_kiosks_update", new { kioskId = _kiosk, screensBeforeSignIn = new[] { new { display = 1, beforeSignIn = "ChosenWidgets" } } })).GetProperty("settings").GetProperty("staffSignIn");
        Assert.AreEqual("ChosenWidgets", chosen.GetProperty("screens")[0].GetProperty("beforeSignIn").GetString());

        object[] noInput = [new { display = 1, beforeSignIn = "HideEverything", hasTouchscreenOrMouse = false }];
        StringAssert.Contains(await RefusalAsync(client, "lanyard_kiosks_update", new { kioskId = _kiosk, screensBeforeSignIn = noInput }), "signInWithQr");
        signIn = (await CallAsync(client, "lanyard_kiosks_update", new { kioskId = _kiosk, screensBeforeSignIn = noInput, signInWithQr = true })).GetProperty("settings").GetProperty("staffSignIn");
        Assert.IsTrue(signIn.GetProperty("withQr").GetBoolean());
        Assert.IsFalse(signIn.GetProperty("screens")[0].GetProperty("hasTouchscreenOrMouse").GetBoolean());
        await CallAsync(client, "lanyard_kiosks_update", new { kioskId = _kiosk, staffSignIn = false });
        StringAssert.Contains(await RefusalAsync(client, "lanyard_kiosks_update", new { kioskId = _kiosk, signOutAfterMinutes = 5 }), "staffSignIn");

        object[] times = [new { showId = show, days = new[] { "Monday", "Weekends" }, start = "09:00", end = "17:30" }];
        StringAssert.Contains(await RefusalAsync(client, "lanyard_kiosk_screens_set_schedule", new { screenId = screen, times }), "published");
        await CallAsync(client, "lanyard_shows_publish", new { showId = show });

        JsonElement time = (await CallAsync(client, "lanyard_kiosk_screens_set_schedule", new { screenId = screen, times })).GetProperty("schedule")[0];
        Assert.AreEqual("17:30", time.GetProperty("end").GetString());
        CollectionAssert.AreEquivalent(new[] { "Sunday", "Monday", "Saturday" }, time.GetProperty("days").EnumerateArray().Select(x => x.GetString()).ToArray());

        await CallAsync(client, "lanyard_kiosk_screens_remove", new { screenId = screen });
        Assert.AreEqual(0, (await CallAsync(client, "lanyard_kiosk_screens_list", new { kioskId = _kiosk })).GetProperty("setUp").GetArrayLength());
    }

    [TestMethod]
    public async Task GunNames_AreKeptForTheKiosksLocation()
    {
        await using McpClient client = await StartAsync("kioskadmin", "Admin");
        await CallAsync(client, "lanyard_kiosks_update", new { kioskId = _kiosk, locationId = Ipswich });

        await CallAsync(client, "lanyard_laser_guns_name", new { kioskId = _kiosk, guns = new object[] { new { gun = 3, name = "Fox" }, new { gun = 4, name = "Bear" } } });
        await CallAsync(client, "lanyard_laser_guns_name", new { kioskId = _kiosk, guns = new[] { new { gun = 4, name = "" } } });

        JsonElement guns = (await CallAsync(client, "lanyard_laser_guns_list", new { kioskId = _kiosk })).GetProperty("guns");
        Assert.AreEqual(1, guns.GetArrayLength());
        Assert.AreEqual("Fox", guns[0].GetProperty("name").GetString());
        StringAssert.Contains(await RefusalAsync(client, "lanyard_laser_guns_name", new { kioskId = _kiosk, guns = new[] { new { gun = 5, name = "Fox" } } }), "Same name".ToLowerInvariant());
    }
}
