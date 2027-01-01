---
name: virtual-kiosk
description: The virtual kiosk - CI runs the real kiosk app (Lanyard.Client.exe, and the Watchdog) on a real Windows PC against the branch's own server, checks what its screen shows and what its speakers play, and comments on the PR with pictures. Use when a change touches the kiosk app or anything a kiosk shows, plays or reports (pairing, shows, music, offline mode, SignalR, restarts), when a PR's "Virtual kiosk" comment or check needs reading or fixing, and before writing "not tried on a real kiosk" in a PR.
---

# The virtual kiosk

`src/Lanyard.Tests/VirtualKiosk/` holds scenarios that start a real Lanyard server and database, then the real published kiosk app, and judge it the way somebody standing in the venue would: by looking at the screen and listening to the speakers. `.github/workflows/virtual-kiosk.yml` runs them on GitHub's Windows machines, which cost nothing while this repository is public.

It runs by itself on pull requests into `dev` and `main` that touch kiosk code (see the workflow's `paths`), and leaves one comment on the PR, updated on every push. When you add code a kiosk uses, add its path there. A path starting with `!` leaves out a file that can't change what a kiosk shows, plays or does, and has to come after the ones it narrows. For any other branch, run it by hand (GitHub allows this once the workflow is on `main`):

```bash
gh workflow run virtual-kiosk.yml --ref <branch>
```

It isn't a required check, so a red one doesn't block merging. Take it as a kiosk misbehaving until you've shown it isn't.

**Two machines share the scenarios**, at the same time. Each asks the test runner for all of them and works out its own part (`split.mjs`), so a new scenario needs nothing extra. The `kiosk` job is the overall result: it's red if either machine failed, was stopped or tested nothing, or if any scenario ran on neither machine or on both, and the comment says which. `durations.json` only keeps the two parts even, and a scenario it doesn't have counts as 90 seconds. If one machine takes ten minutes longer than the other, bring it up to date from a run that passed:

```bash
gh run download <run id> --pattern 'virtual-kiosk-part-*' --dir parts
mkdir results && cp parts/*/half-*.trx results/
node .github/scripts/virtual-kiosk/split.mjs durations results
```

**It never tries the same files twice.** A run where every scenario passed on both machines, with none skipped, is remembered for two weeks by its git tree, which stands for every file in the repository (`already-passed.mjs`). A later pull request with the same tree, usually the release that follows, skips the scenarios and comments with a link to that run. If anything is in doubt, the scenarios run. To run them anyway, use **Re-run all jobs**, or start the workflow by hand.

## Reading a result

The comment has what failed, in words, with a picture of the screen at that moment. The run's `virtual-kiosk-part-1` and `virtual-kiosk-part-2` artifacts have a folder per scenario, each in the one for the machine it ran on:

| File | What it is |
|---|---|
| `kiosk.log` | Everything the kiosk app printed, each line timed. `kiosk-2.log` is the second one started in the same scenario |
| `server.log` | The server's side of it |
| `sound.wav` | What came out of the speakers |
| `01.png`, `02.png`... | The whole screen, full size |
| `report.json` | What the comment is made from |

Line the two logs up by time first. Then decide which is wrong, the kiosk or the scenario: a scenario that's red for a reason no venue would ever see is a bug in the scenario.

## Trying your change on it

If your change is something a kiosk does and no scenario covers it, add one. A scenario is one test method:

```csharp
[TestClass]
[TestCategory(Category)]
public class CountdownScenario : VirtualKioskScenario
{
    [TestMethod(DisplayName = "Shows the countdown before a game")]
    public Task Countdown() => RunAsync(async () =>
    {
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);

        // Do what an Admin would, through the server's own services...
        await ShowAsync(clientId, new TestScene(SKColors.Teal, "Game on", TimeSpan.FromSeconds(30)));

        // ...then look at the screen.
        await SeeAsync(SKColors.Teal, "The countdown, filling the screen");
    });
}
```

What there is to use, all in `VirtualKioskScenario`:

- `StartKiosk()` starts the kiosk app, and `StartKiosk("LanyardClient.Watchdog.exe")` starts it the way a venue PC does. `kiosk.KillAsync()` is a power cut.
- `PairAsync`, `ShowAsync` and `PlayAsync` pair it, give it a show and start a playlist. For anything else, `Server.AsAdminAsync(services => ...)` runs any server service signed in as the Admin.
- `SeeAsync(colour, caption)` waits until the screen is filled edge to edge with a colour, with words on it and nothing in front of it, then keeps a picture. Give each scene its own plain colour, so there's no doubt which one is showing.
- `SoundRecorder.Start()`, then `StopListening(recorder).AssertPlayedThrough(...)`. Each test song is one steady tone, so the recording says which song played when, and a single missed sound buffer (60 ms) shows up as a gap. If the PC was too busy to record all of it, `StopListening` fails and says so, because a song would look cut short.
- `Assert.Inconclusive("why")` skips a scenario that can't run now, such as one about today's parties just before midnight. The comment lists it as skipped, with the reason. That isn't a failure, but a run where everything skipped itself is.
- `Cable.Unplug()` is the network going quiet, which takes the kiosk up to 30 seconds to notice. `Cable.Cut()` drops every connection at once. `Cable.PlugIn()` puts it back. `ReleaseNewServerAsync` swaps the server for a new one, after a set time or once something has happened on the kiosk without one.
- A full-screen show behaves like a screen saver: it stays in front of everything until somebody uses the PC, and covers everything again two minutes after they stop. `Desktop.MoveTheMouse()` is somebody sitting down at the PC, so a scenario that needs something in front of the show has to call it first. `Desktop.PutAboveEverything(window)` makes another program's window always-on-top, which is as far forward as a program can put one by itself. `Desktop.PutOnTop(window)` only works on the kiosk app's own log window: Windows ignores it for a program nobody is using. `Desktop.CanBeSeen(window)` says whether a window has nothing in front of it.
- `kiosk.Output.WaitForAsync("words from its log", timeout, after)` is for timing, not for proof. The log says what the kiosk thinks it did.
- `PlugInCameraAsync(clientId)` gives the kiosk a pretend camera that shows plain grey (`FakeCamera.Colour`), through the real publisher page and WebRTC. It opens that page itself, so it doesn't test the kiosk app opening it.
- `StuckLightingDriver()` gives the settings for `StartKiosk` that make the kiosk app find a pretend lighting driver which never answers (`.github/scripts/virtual-kiosk/stuck-lighting-driver.c`, built by the workflow). For checking that a hung piece of equipment doesn't take anything else with it.
- `Note(...)` puts a measurement in the comment.

Three rules keep scenarios worth having:

- **Judge by the screen, the speakers or what the server was told**, never only by a log line or by nothing having thrown.
- **See it fail.** Run it once with the fix taken out, or with the thing it checks broken on purpose. An early version of the server-release scenario passed while the music had stopped for good.
- **Look at the pictures when it passes, too.** The first `SeeAsync` was happy with a Windows notice in the middle of the show, and the second with words too small to read.

Do what an Admin does through services, not by clicking through pages. The pages change often; the kiosk doesn't care.

Every scenario also fails if the kiosk app ends up with a message box open, because nobody at a venue is there to press OK.

## Scenarios that are switched off

A scenario marked `[Ignore]` is a fault the kiosk app has today, not a flaky test. Its reason says what goes wrong. If you fix that fault, take the `[Ignore]` off in the same PR, and the run proves the fix. Don't switch off a scenario just because it went red.

## What it can't see

The machine has one 1920x1080 screen and a pretend sound card, with the server on the same PC. It has no lighting adapter, laser tag system, real camera or second screen, and its graphics are done in software. So DMX lights, game data, real cameras and capture cards, the kiosk app starting its own camera window, several displays and how smooth animation looks still need trying at a venue. Say so in the PR when your change touches them.

It also starts from an empty PC each time, with the kiosk app built from the branch. It doesn't update from the last release the way a venue's kiosk does.

## Running it on your own Windows PC

It needs Postgres (the docker-compose one will do) and a published kiosk app. It takes over the screen, records whatever the PC plays, and wipes the kiosk app's folders after each scenario, so it refuses to run on a PC that already has a kiosk set up. Keep your hands off the mouse and keyboard while it runs: a show steps back for anybody using the PC, and `InFrontScenario` fails if somebody is.

```powershell
dotnet publish src/Lanyard.Client/Lanyard.Client.csproj -c Release -r win-x64 --self-contained -o ./publish
$env:LANYARD_VIRTUAL_KIOSK_CLIENT = "$PWD\publish"
$env:LANYARD_TEST_POSTGRES = "Host=localhost;Port=5432;Username=lanyard_dev;Password=lanyard_dev_password;Database=postgres"
dotnet test src/Lanyard.Tests/Lanyard.Tests.csproj --filter "TestCategory=VirtualKiosk"
```

Don't run `.github/scripts/virtual-kiosk/prepare-pc.ps1` on your own PC. It changes the screen size and installs a sound driver, and refuses to run anywhere but GitHub.

On Linux the scenarios skip themselves, but `VirtualKioskHarnessTests` (the harness's own eyes and ears) runs anywhere, and `VirtualKioskServerTests` runs with the other Postgres tests. To poke at a running server and kiosk by hand instead, use the `kiosk-client-dev-stack` skill.
