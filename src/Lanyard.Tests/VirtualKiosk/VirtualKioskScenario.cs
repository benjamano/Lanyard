using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using Lanyard.Application.Services;
using Lanyard.Application.Services.Authentication;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Projection.Shows;
using Lanyard.Tests.Integration;
using Lanyard.Tests.Postgres;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SkiaSharp;

namespace Lanyard.Tests.VirtualKiosk;

// One full-screen colour with a title on it, which is easy to recognise in a photo of the screen.
internal sealed record TestScene(SKColor Colour, string Title, TimeSpan Length);

// The base of every virtual kiosk scenario: a real Lanyard server and database, the real kiosk app
// on this PC, a cable between them that can be pulled out, and eyes and ears on what the PC shows
// and plays. Each scenario gets all of it fresh.
//
// Only runs on Windows, where LANYARD_VIRTUAL_KIOSK_CLIENT says where the published kiosk app is.
// Everywhere else the scenarios are skipped as inconclusive, and on a PC that's a kiosk already they
// refuse. See the virtual-kiosk skill for how to run them and how to write one.
[DoNotParallelize]
public abstract class VirtualKioskScenario
{
    public const string Category = "VirtualKiosk";
    public const string ClientFolderVariable = "LANYARD_VIRTUAL_KIOSK_CLIENT";
    public const string OutputFolderVariable = "LANYARD_VIRTUAL_KIOSK_OUTPUT";
    public const string StuckDriverFolderVariable = "LANYARD_VIRTUAL_KIOSK_STUCK_DRIVER";

    // Windows gives the kiosk app a console window with its log in it when the Watchdog starts it. About
    // once in 400 starts the show used to open behind that and stay there, until the app began keeping
    // its show in front (see InFrontScenario). This gives that window its plain name if it ever is.
    private protected const string LogWindowTitle = KioskProfile.ClientProcessName + ".exe";

    private static readonly TimeSpan SeeTimeout = TimeSpan.FromSeconds(60);

    // PairingWindow.xaml's background.
    private protected static readonly SKColor PairingScreenColour = SKColor.Parse("#111111");

    private static readonly JsonSerializerOptions ReportJson = new(JsonSerializerDefaults.Web) { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly List<ReportPicture> _pictures = [];
    private readonly List<string> _notes = [];
    private readonly List<IAsyncDisposable> _started = [];
    private readonly Dictionary<string, LineLog> _logs = [];
    private string? _clientFolder;
    private string? _failure;
    private string? _skipped;
    private bool _ran;
    private PostgresTestDatabase? _database;
    private VirtualKioskServer? _server;
    private NetworkCable? _cable;

    public TestContext TestContext { get; set; } = null!;

    private protected VirtualKioskServer Server => _server ?? throw new InvalidOperationException("The server starts in SetUpAsync.");
    private protected NetworkCable Cable => _cable ?? throw new InvalidOperationException("The cable is plugged in in SetUpAsync.");

    // Everything the scenario leaves behind to look at: pictures, logs, recordings and a report.
    private protected string Folder { get; private set; } = string.Empty;

    [TestInitialize]
    public async Task SetUpAsync()
    {
        _clientFolder = Environment.GetEnvironmentVariable(ClientFolderVariable);

        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(_clientFolder))
        {
            Assert.Inconclusive($"{ClientFolderVariable} isn't set to a published kiosk app on a Windows PC, so the virtual kiosk was skipped. See the virtual-kiosk skill for how to run it.");
        }

        KioskProfile.RequireSparePc();
        _ran = true;

        string output = Environment.GetEnvironmentVariable(OutputFolderVariable) is { Length: > 0 } chosen
            ? chosen
            : Path.Combine(AppContext.BaseDirectory, "virtual-kiosk");

        Folder = Path.Combine(output, TestContext.TestName!);

        if (Directory.Exists(Folder))
        {
            Directory.Delete(Folder, recursive: true);
        }

        await KeepingFailureAsync(async () =>
        {
            KioskProfile.StartEmpty();
            Desktop.MinimiseEverything();

            _database = await PostgresTestDatabase.CreateAsync();
            _started.Add(_database);

            _server = VirtualKioskServer.Start(_database, NewLog("server"));
            _started.Add(_server);

            _cable = NetworkCable.To(_server.Port);
            _started.Add(_cable);
        });
    }

    [TestCleanup]
    public async Task CleanUpAsync()
    {
        if (!_ran)
        {
            return;
        }

        try
        {
            if (TestContext.CurrentTestOutcome != UnitTestOutcome.Passed && _skipped is null)
            {
                TakeFailurePicture();
            }

            await KeepingFailureAsync(async () =>
            {
                // Newest first: the kiosk goes before the server it talks to, and that before its database.
                foreach (IAsyncDisposable started in Enumerable.Reverse(_started))
                {
                    await started.DisposeAsync();
                }

                KioskProfile.Delete();
            });
        }
        finally
        {
            foreach (LineLog log in _logs.Values)
            {
                log.Dispose();
            }

            WriteReport();
        }
    }

    // The kiosk app on its own. Pass LanyardClient.Watchdog.exe to start it through the Watchdog, as
    // a venue PC does at logon.
    private protected KioskProcess StartKiosk(string program = "Lanyard.Client.exe", IReadOnlyDictionary<string, string>? settings = null)
    {
        string path = Path.Combine(_clientFolder!, program);

        if (!File.Exists(path))
        {
            throw new VirtualKioskException($"There's no {program} in {_clientFolder}. {ClientFolderVariable} should be the folder the kiosk app was published to.");
        }

        KioskProcess kiosk = KioskProcess.Start(path, Cable.Url, NewLog("kiosk"), settings);
        _started.Add(kiosk);

        return kiosk;
    }

    // Settings for StartKiosk that make it find a lighting driver which never answers. It looks in
    // the folders on PATH last, so a PC with the real driver would use that.
    private protected static IReadOnlyDictionary<string, string> StuckLightingDriver()
    {
        string? folder = Environment.GetEnvironmentVariable(StuckDriverFolderVariable);

        if (string.IsNullOrWhiteSpace(folder) || !File.Exists(Path.Combine(folder, "FTD2XX.DLL")))
        {
            Assert.Inconclusive($"{StuckDriverFolderVariable} isn't set to a folder with the pretend lighting driver in it. The workflow builds it from .github/scripts/virtual-kiosk/stuck-lighting-driver.c.");
        }

        return new Dictionary<string, string> { ["PATH"] = $"{folder}{Path.PathSeparator}{Environment.GetEnvironmentVariable("PATH")}" };
    }

    // A camera plugged into this kiosk (see FakeCamera), ready before anything asks to show it.
    private protected async Task<FakeCamera> PlugInCameraAsync(Guid clientId, bool videoBlocked = false)
    {
        int soFar = _logs["server"].Count;
        FakeCamera camera = FakeCamera.Start(Server, clientId, videoBlocked);
        _started.Add(camera);
        await _logs["server"].WaitForAsync($"Video publisher registered for client {clientId}", TimeSpan.FromSeconds(60), soFar);

        return camera;
    }

    // Until the kiosk has opened its own camera page, which it does when the server has given up on the
    // last one. There's no camera on this PC for it to find.
    private protected Task KioskOpensItsCameraPageAsync(Guid clientId, int after, TimeSpan timeout) =>
        _logs["server"].WaitForAsync($"Video publisher registered for client {clientId}", timeout, after);

    private protected int ServerLogSoFar => _logs["server"].Count;

    // Either end of a camera's connection tells the server when it's made.
    private protected bool CameraHasConnected => _logs["server"].Contains("[connection]: connected");

    // Closes the camera's window, and comes back once the server has let go of it. Screens showing it
    // are told at once, and try again a few seconds later.
    private protected async Task UnplugCameraAsync(FakeCamera camera, Guid clientId)
    {
        int soFar = _logs["server"].Count;
        camera.CloseWindow();
        await _logs["server"].WaitForAsync($"Video publisher unregistered for client {clientId}", TimeSpan.FromSeconds(15), soFar);
    }

    // What a release does to a kiosk: every connection drops at once, there's no server while the new
    // version starts, and it remembers nothing about what was playing or showing. (Both servers run
    // in this process, so a static field would survive. The only one that matters to a kiosk is the
    // hub's list of connections, and that empties as they drop.)
    private protected Task ReleaseNewServerAsync(TimeSpan away)
    {
        DateTime back = DateTime.UtcNow + away;

        return ReleaseNewServerAsync(() => WaitUntilTimeAsync(back));
    }

    // The same, with the new server kept away until something has happened on the kiosk without one.
    private protected async Task ReleaseNewServerAsync(Func<Task> untilItIsBack)
    {
        Cable.Cut();

        VirtualKioskServer old = Server;
        await old.DisposeAsync();
        _started.Remove(old);

        _server = VirtualKioskServer.Start(_database!, NewLog("server"));
        _started.Insert(_started.IndexOf(Cable), _server);

        await untilItIsBack();
        Cable.MoveTo(_server.Port);
        Cable.PlugIn();
    }

    // Pairs a new kiosk the way it's done at a venue: read the code off it, approve it as an Admin.
    // Returns the kiosk's id once it's connected.
    private protected async Task<Guid> PairAsync(KioskProcess kiosk)
    {
        string line = await kiosk.Output.WaitForAsync("Pairing code: ", TimeSpan.FromSeconds(60));
        string code = line.Split("Pairing code: ")[1][..9];

        return await ApproveAsync(code);
    }

    private protected async Task<Guid> ApproveAsync(string pairingCode)
    {
        Result<Guid> approved = await Server.AsAdminAsync(services =>
            services.GetRequiredService<IKioskEnrolmentService>().ApproveAsync(pairingCode, "Virtual kiosk", locationId: null));

        Guid clientId = Require(approved, "Approving the pairing code");
        await WaitUntilConnectedAsync(clientId);

        return clientId;
    }

    private protected async Task WaitUntilConnectedAsync(Guid clientId)
    {
        await WaitUntilAsync("the kiosk to connect to the server", TimeSpan.FromSeconds(60), async () =>
            (await Server.AsAdminAsync(services => services.GetRequiredService<IClientService>().IsClientConnectedAsync(clientId))).Data);
    }

    // Gives the kiosk's main screen a show, as assigning one on the Clients page does.
    private protected Task ShowAsync(Guid clientId, params TestScene[] scenes) =>
        ShowScenesAsync(clientId, ScenesFrom(scenes));

    // A show the kiosk could be given, without giving it. Returns its id.
    private protected Task<Guid> SaveShowAsync(params TestScene[] scenes) => SaveShowAsync(ScenesFrom(scenes));

    private protected static List<ShowScene> ScenesFrom(TestScene[] scenes) =>
        [.. scenes.Select((scene, index) => new ShowScene
        {
            SortOrder = index,
            Name = scene.Title,
            Layout = SceneLayout.Full,
            BackgroundKind = SceneBackgroundKind.Colour,
            BackgroundColour = DesktopScreenshot.Describe(scene.Colour),
            Transition = SceneTransition.Cut,
            AdvanceKind = SceneAdvanceKind.AfterTime,
            DurationMilliseconds = (int)scene.Length.TotalMilliseconds,
            Layers =
            [
                new ShowSceneLayer
                {
                    Kind = SceneLayerKind.Title,
                    SettingsJson = SceneLayerSettingsJson.Serialize(new TitleLayerSettings { Title = scene.Title, Subtitle = "Lanyard's virtual kiosk", Colour = "#ffffff" })
                }
            ]
        })];

    // The same as ShowAsync, with one scene that's a dashboard, filling the screen for good.
    private protected async Task ShowDashboardAsync(Guid clientId, params DashboardWidget[] widgets)
    {
        Dashboard dashboard = new()
        {
            Id = Guid.NewGuid(),
            CompanyId = await KioskTestSupport.GetSeedCompanyIdAsync(Server),
            Name = "Virtual kiosk dashboard",
            IsActive = true,
            FitToScreen = true,
            CreateDate = DateTime.UtcNow,
            Widgets = [.. widgets]
        };

        await using (ApplicationDbContext db = await Server.OpenDatabaseAsync())
        {
            db.Add(dashboard);
            await db.SaveChangesAsync();
        }

        await ShowScenesAsync(clientId, [new ShowScene
        {
            Name = dashboard.Name,
            Layout = SceneLayout.Full,
            BackgroundKind = SceneBackgroundKind.Colour,
            BackgroundColour = "#ffffff",
            Transition = SceneTransition.Cut,
            AdvanceKind = SceneAdvanceKind.AfterTime,
            DurationMilliseconds = (int)TimeSpan.FromMinutes(10).TotalMilliseconds,
            Layers =
            [
                new ShowSceneLayer
                {
                    Kind = SceneLayerKind.Dashboard,
                    SettingsJson = SceneLayerSettingsJson.Serialize(new DashboardLayerSettings { DashboardId = dashboard.Id })
                }
            ]
        }]);
    }

    private protected async Task ShowScenesAsync(Guid clientId, List<ShowScene> scenes)
    {
        Guid programId = await SaveShowAsync(scenes);

        Result<Guid> assigned = await Server.AsAdminAsync(services => services.GetRequiredService<IClientService>().AddClientProjectionAsync(
            new ClientProjectionSettings { ClientId = clientId, ProjectionProgramId = programId, DisplayIndex = 0, Width = 1920, Height = 1080 }));

        Require(assigned, "Giving the kiosk its show");
    }

    private async Task<Guid> SaveShowAsync(List<ShowScene> scenes)
    {
        DateTime now = DateTime.UtcNow;

        ProjectionProgram program = new()
        {
            Id = Guid.NewGuid(),
            CompanyId = await KioskTestSupport.GetSeedCompanyIdAsync(Server),
            Name = "Virtual kiosk show",
            IsActive = true,
            Revisions =
            [
                new ShowRevision
                {
                    State = ShowRevisionState.Published,
                    RevisionNumber = 1,
                    CreatedUtc = now,
                    UpdatedUtc = now,
                    PublishedUtc = now,
                    Scenes = scenes
                }
            ]
        };

        await using (ApplicationDbContext db = await Server.OpenDatabaseAsync())
        {
            db.Add(program);
            await db.SaveChangesAsync();
        }

        return program.Id;
    }

    // Makes a playlist of steady tones, one song each. Returns its id.
    private protected async Task<Guid> SavePlaylistAsync(TimeSpan songLength, params int[] tones)
    {
        int companyId = await KioskTestSupport.GetSeedCompanyIdAsync(Server);
        DateTime now = DateTime.UtcNow;

        Playlist playlist = new()
        {
            Id = Guid.NewGuid(),
            CompanyId = companyId,
            Name = "Virtual kiosk songs",
            CreateDate = now,
            Members = [.. tones.Select((tone, index) => new PlaylistSongMember
            {
                Position = index,
                CreateDate = now,
                Song = new Song
                {
                    Id = Guid.NewGuid(),
                    CompanyId = companyId,
                    Name = $"{tone} Hz",
                    AlbumName = "Test tones",
                    FilePath = TestSongs.Create(Path.Combine(Folder, "songs"), tone, songLength),
                    DurationSeconds = songLength.TotalSeconds,
                    CreateDate = now,
                    IsDownloaded = true,
                    IsActive = true,
                    BpmAnalysisStatus = BpmAnalysisStatus.Failed
                }
            })]
        };

        await using (ApplicationDbContext db = await Server.OpenDatabaseAsync())
        {
            db.Add(playlist);
            await db.SaveChangesAsync();
        }

        return playlist.Id;
    }

    // Makes a playlist of steady tones and presses play on it.
    private protected async Task PlayAsync(Guid clientId, TimeSpan songLength, params int[] tones)
    {
        Guid playlistId = await SavePlaylistAsync(songLength, tones);

        Result<bool> playing = await Server.Services.GetRequiredService<IMusicPlayerService>().Play(clientId, playlistId);
        Require(playing, "Playing the playlist");

        // The kiosk saves the song it's playing and the one after, which is all it has without a server.
        await WaitUntilAsync("the songs to be saved on the kiosk", TimeSpan.FromSeconds(30), () => Task.FromResult(KioskProfile.SavedSongs() >= Math.Min(tones.Length, 2)));
    }

    // Stops recording, keeps it with the pictures, and notes what was heard.
    private protected SoundRecording StopListening(SoundRecorder recorder)
    {
        SoundRecording recording = recorder.Stop(Path.Combine(Folder, "sound.wav"));
        Note($"Heard: {recording.Describe(TestSongs.LowTone, TestSongs.HighTone)}");

        // It would look like a song cut short.
        if (recording.Lost > TimeSpan.FromMilliseconds(50))
        {
            throw new VirtualKioskException($"The recording is missing {recording.Lost.TotalSeconds:0.00} seconds of sound because this PC was too busy to keep up, so it can't show what the kiosk played.");
        }

        return recording;
    }

    // Waits for the screen to be filled edge to edge with a colour, with words on it and nothing in
    // front of it, then keeps a picture.
    private protected async Task SeeAsync(SKColor colour, string caption)
    {
        DateTime giveUpAt = DateTime.UtcNow + SeeTimeout;
        double most = 0;
        string? wrong = null;

        while (true)
        {
            using DesktopScreenshot screen = Desktop.TakeScreenshot();
            double share = screen.ShareOf(colour);
            most = Math.Max(most, share);

            // Whatever else is on the screen by the time this gives up, such as the show's next scene,
            // what was wrong the last time this one was showing is what there is to say. (With another
            // window over some of it, it can be half hidden and still be showing.)
            if (share > 0.4)
            {
                OpenWindow? inFront = Desktop.InFrontOf(KioskProfile.ClientProcessName);
                wrong = screen.WrongWith(colour);

                if (inFront is null && wrong is null)
                {
                    KeepPicture(screen, caption);
                    return;
                }

                if (inFront is not null)
                {
                    wrong = $"{NameOf(inFront)} is in front of it{(wrong is null ? "" : $", and {wrong}")}";
                }
            }

            if (DateTime.UtcNow > giveUpAt)
            {
                string instead = wrong is null ? $"At most {most * 100:0}% of the screen was ever {DesktopScreenshot.Describe(colour)}" : $"It was showing, but {wrong}";
                throw new VirtualKioskException($"Waited {SeeTimeout.TotalSeconds:0} seconds to see \"{caption}\". {instead}.");
            }

            await Task.Delay(250);
        }
    }

    private protected static string NameOf(OpenWindow window) =>
        window.Words.Contains(LogWindowTitle, StringComparison.OrdinalIgnoreCase) ? "the kiosk app's own log window" : window.ToString();

    private protected async Task ChangeAsync(Func<ApplicationDbContext, Task> change)
    {
        await using ApplicationDbContext db = await Server.OpenDatabaseAsync();
        await change(db);
        await db.SaveChangesAsync();
    }

    // A widget only looks again every so often; a kiosk that has just started looks straight away.
    private protected async Task<KioskProcess> RestartAsync(KioskProcess kiosk, Guid clientId)
    {
        await kiosk.KillAsync();
        await WaitUntilAsync("the server to notice the kiosk has gone", TimeSpan.FromSeconds(60), async () =>
            !(await Server.AsAdminAsync(services => services.GetRequiredService<IClientService>().IsClientConnectedAsync(clientId))).Data);
        KioskProcess next = StartKiosk();
        await WaitUntilConnectedAsync(clientId);

        return next;
    }

    // Up, with nothing in front of it, and still the same a few seconds later. The caller disposes it.
    private protected async Task<DesktopScreenshot> SeeCardAsync(string caption)
    {
        DesktopScreenshot last = Desktop.TakeScreenshot();
        DateTime? sameSince = null;

        await WaitUntilAsync($"\"{caption}\"", TimeSpan.FromSeconds(90), async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(1));
            DesktopScreenshot next = Desktop.TakeScreenshot();
            bool same = next.ShareDifferentFrom(last) == 0 && HasTheCardOn(next) && Desktop.InFrontOf(KioskProfile.ClientProcessName) is null;
            last.Dispose();
            last = next;
            sameSince = same ? sameSince ?? DateTime.UtcNow : null;

            return DateTime.UtcNow - sameSince > TimeSpan.FromSeconds(5);
        });

        KeepPicture(last, caption);

        return last;
    }

    // Mostly white with a little of something on it. Before the page has loaded it is all one colour.
    private static bool HasTheCardOn(DesktopScreenshot screen) => screen.ShareOf(SKColors.White) is > 0.5 and < 0.998;

    private protected void KeepPicture(DesktopScreenshot screen, string caption)
    {
        string name = $"{_pictures.Count + 1:00}";
        screen.SavePng(Path.Combine(Folder, $"{name}.png"));
        screen.SaveSmallCopy(Path.Combine(Folder, $"{name}.webp"));
        _pictures.Add(new ReportPicture($"{name}.png", $"{name}.webp", caption, $"{screen.Width}x{screen.Height}"));
    }

    // Something measured that's worth reading even when it passed, such as how long a gap was.
    private protected void Note(string note)
    {
        TestContext.WriteLine(note);
        _notes.Add(note);
    }

    private protected static async Task WaitUntilAsync(string what, TimeSpan timeout, Func<Task<bool>> condition)
    {
        DateTime giveUpAt = DateTime.UtcNow + timeout;

        while (!await condition())
        {
            if (DateTime.UtcNow > giveUpAt)
            {
                throw new VirtualKioskException($"Waited {timeout.TotalSeconds:0} seconds for {what}, which never happened.");
            }

            await Task.Delay(250);
        }
    }

    private protected static async Task WaitUntilTimeAsync(DateTime time)
    {
        TimeSpan left = time - DateTime.UtcNow;

        if (left > TimeSpan.Zero)
        {
            await Task.Delay(left);
        }
    }

    private protected static T Require<T>(Result<T> result, string doing) =>
        result.IsSuccess ? result.Data! : throw new VirtualKioskException($"{doing} failed: {result.Error}");

    // kiosk.log, then kiosk-2.log for a second kiosk in the same scenario, and so on.
    private LineLog NewLog(string name)
    {
        string unused = name;

        for (int number = 2; _logs.ContainsKey(unused); number++)
        {
            unused = $"{name}-{number}";
        }

        return _logs[unused] = new LineLog(Path.Combine(Folder, $"{unused}.log"));
    }

    // Every scenario's test method is one call to this. Whatever the steps check, the kiosk mustn't
    // end up with a message box open: nobody at a venue is there to press OK. (The lighting driver's
    // library used to open two on any PC that had never had a lighting adapter, this one included.)
    private protected Task RunAsync(Func<Task> steps) => KeepingFailureAsync(async () =>
    {
        await steps();

        OpenWindow? unexpected = Desktop.MessageBoxesOf(KioskProfile.ClientProcessName).FirstOrDefault();

        if (unexpected is not null)
        {
            throw new VirtualKioskException($"The kiosk app has a message box open, which nobody at a venue would be there to close: \"{unexpected.Words}\"");
        }
    });

    // Keeps what went wrong for the report: MSTest doesn't give a test's clean-up the exception.
    private async Task KeepingFailureAsync(Func<Task> steps)
    {
        try
        {
            await steps();
        }
        catch (AssertInconclusiveException ex)
        {
            _skipped = WhySkipped(ex);
            throw;
        }
        catch (Exception ex)
        {
            // The first one is what went wrong; a clean-up that fails after it is only the result.
            _failure ??= ex is VirtualKioskException or AssertFailedException ? ex.Message : ex.ToString();
            throw;
        }
    }

    // Without the words MSTest puts in front.
    internal static string WhySkipped(AssertInconclusiveException ex) =>
        ex.Message.IndexOf(". ", StringComparison.Ordinal) is >= 0 and int end ? ex.Message[(end + 2)..] : ex.Message;

    private void TakeFailurePicture()
    {
        try
        {
            using DesktopScreenshot screen = Desktop.TakeScreenshot();
            KeepPicture(screen, "What the screen looked like when it failed");

            // Which can be the reason, and can be behind something else on the screen.
            foreach (OpenWindow box in Desktop.MessageBoxesOf(KioskProfile.ClientProcessName))
            {
                Note($"The kiosk app had a message box open: \"{box.Words}\"");
            }
        }
        catch (Exception ex)
        {
            TestContext.WriteLine($"Couldn't take a picture of the failure: {ex.Message}");
        }
    }

    private void WriteReport()
    {
        ReportScenario report = new(
            TestContext.TestDisplayName ?? TestContext.TestName!,
            _failure is null && TestContext.CurrentTestOutcome == UnitTestOutcome.Passed,
            _clock.Elapsed.TotalSeconds,
            _failure,
            _failure is null ? _skipped : null,
            _notes,
            _pictures);

        Directory.CreateDirectory(Folder);
        File.WriteAllText(Path.Combine(Folder, "report.json"), JsonSerializer.Serialize(report, ReportJson));
        TestContext.WriteLine($"Pictures, logs and recordings: {Folder}");
    }

    // report.json, which .github/scripts/virtual-kiosk/comment.mjs turns into the pull request comment.
    private sealed record ReportPicture(string File, string Small, string Caption, string Size);

    private sealed record ReportScenario(string Name, bool Passed, double Seconds, string? Failure, string? Skipped, IReadOnlyList<string> Notes, IReadOnlyList<ReportPicture> Pictures);
}
