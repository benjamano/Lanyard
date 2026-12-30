using System.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SkiaSharp;

namespace Lanyard.Tests.VirtualKiosk;

[TestClass]
[TestCategory(Category)]
public class InFrontScenario : VirtualKioskScenario
{
    private const string PopUpWords = "Not the kiosk";

    // ProjectionWindow.xaml's title.
    private const string ShowWindowTitle = "Lanyard Projection";

    private static readonly SKColor Teal = SKColor.Parse("#0E6B6B");

    // The kiosk app looks at what's in front once a second.
    private static readonly TimeSpan LongEnoughToNotice = TimeSpan.FromSeconds(3);

    // Long enough for Windows to have put its taskbar back, if it were going to.
    private static readonly TimeSpan LongEnoughToSettle = TimeSpan.FromSeconds(8);

    // How long the kiosk app goes on counting the PC as in use after the last touch.
    private static readonly TimeSpan InUseFor = TimeSpan.FromMinutes(2);

    // A venue's screen is watched by its customers, and none of them can click a window out of the
    // way. Whoever does sit down at the PC has to be able to get at the rest of it, and the show
    // has to cover it again once they've gone, the way a screen saver would.
    [TestMethod(DisplayName = "Other windows open over the show: it stays in front, and steps back while somebody uses the PC")]
    public Task StaysInFront() => RunAsync(async () =>
    {
        Stopwatch sinceItStarted = await StartAsAVenuePcAsync();

        nint logWindow = 0;
        await WaitUntilAsync("the kiosk app's log window to open", TimeSpan.FromSeconds(30), () => Task.FromResult((logWindow = Desktop.WindowTitled(LogWindowTitle)) != 0));

        using Process popUp = OpenPopUp();

        try
        {
            OpenWindow? box = null;
            await WaitUntilAsync("another program to open a window", TimeSpan.FromSeconds(60), () => Task.FromResult((box = PopUp()) is not null));

            Desktop.PutAboveEverything(box!.Handle);

            if (!Desktop.IsAlwaysOnTop(box.Handle))
            {
                throw new VirtualKioskException("Windows wouldn't let the test make another program's window always-on-top, so there was nothing for the show to stay in front of.");
            }

            await Task.Delay(LongEnoughToNotice);
            await SeeAsync(Teal, "Another program opens an always-on-top window: the show is still in front");

            // The show used to open behind this now and then.
            Desktop.PutOnTop(logWindow);
            await Task.Delay(LongEnoughToNotice);
            await SeeAsync(Teal, "The app's own log window put on top of the pile: the show is still in front");

            RequireHandsOff(sinceItStarted);

            // Somebody sits down at the PC.
            Desktop.MoveTheMouse();

            await WaitUntilAsync("the other program's window to be in front once somebody was using the PC", TimeSpan.FromSeconds(15),
                () => Task.FromResult(Desktop.InFrontOf(KioskProfile.ClientProcessName)?.Words.Contains(PopUpWords, StringComparison.Ordinal) == true));

            KeepPictureOfTheScreen("Somebody moves the mouse: the other program's window is in front");

            // They close that, bring the log window forward to read it, and leave it there.
            popUp.Kill(entireProcessTree: true);

            await WaitUntilAsync("the kiosk app's log window to come forward for somebody using the PC", TimeSpan.FromSeconds(15), () =>
            {
                Desktop.PutOnTop(logWindow);
                return Task.FromResult(Desktop.CanBeSeen(logWindow));
            });

            KeepPictureOfTheScreen("They close it, and leave the app's log window in front");

            // Then nobody touches anything.
            Stopwatch leftAlone = Stopwatch.StartNew();

            while (Desktop.InFrontOf(KioskProfile.ClientProcessName) is not null)
            {
                if (leftAlone.Elapsed > InUseFor + TimeSpan.FromSeconds(50))
                {
                    throw new VirtualKioskException($"Nobody had used the PC for {Desktop.SinceLastUsed().TotalSeconds:0} seconds, and the show still hadn't come back in front of the window that was left open.");
                }

                await Task.Delay(250);
            }

            TimeSpan unused = Desktop.SinceLastUsed();
            Assert.IsTrue(unused > InUseFor - TimeSpan.FromSeconds(10), $"The show came back in front only {unused.TotalSeconds:0} seconds after the PC was last used, in front of somebody who could still be using it.");
            Note($"The show came back in front {unused.TotalSeconds:0} seconds after the PC was last used.");
            await SeeAsync(Teal, "Two minutes after the PC was last used: the show is back in front");

            // And when they come back, it's as they left it, without having to find the window again.
            Desktop.MoveTheMouse();

            await WaitUntilAsync("the log window to be back in front, where it was left, when the mouse next moved", TimeSpan.FromSeconds(15),
                () => Task.FromResult(Desktop.CanBeSeen(logWindow)));

            KeepPictureOfTheScreen("The mouse moves again: the log window is back in front, as it was left");
        }
        finally
        {
            if (!popUp.HasExited)
            {
                popUp.Kill(entireProcessTree: true);
            }
        }
    });

    // Nobody is at a venue's PC, but its mouse gets knocked, or somebody dusts the keyboard. Windows
    // counts that as the PC being used, so the show stops being always-on-top for two minutes. With
    // nothing else open there's nothing to let through, and the people watching the screen
    // shouldn't be able to tell: no taskbar, no log window.
    [TestMethod(DisplayName = "The mouse gets knocked with nothing else open: the show stays as it is")]
    public Task MouseKnocked() => RunAsync(async () =>
    {
        Stopwatch sinceItStarted = await StartAsAVenuePcAsync();

        nint show = 0;
        await WaitUntilAsync("the show's window to open", TimeSpan.FromSeconds(30), () => Task.FromResult((show = Desktop.WindowTitled(ShowWindowTitle)) != 0));

        RequireHandsOff(sinceItStarted);
        await KnockTheMouseAsync(show, "first");
        await SeeAsync(Teal, "The mouse gets knocked: nothing on the screen changes");

        // By the second knock the show has stepped back and come forward once already, which is
        // how a venue's screen spends most of its day.
        await KnockTheMouseAsync(show, "second");
        await SeeAsync(Teal, "Knocked again two minutes later: still nothing changes");
    });

    // Waits for the show to be always-on-top, as it is while nobody is using the PC, knocks the
    // mouse, and watches what's in front of the show until Windows has had time to react.
    private async Task KnockTheMouseAsync(nint show, string which)
    {
        await WaitUntilAsync("the show to be always-on-top while nobody is using the PC", InUseFor + TimeSpan.FromSeconds(30), () => Task.FromResult(Desktop.IsAlwaysOnTop(show)));

        Desktop.MoveTheMouse();

        Stopwatch sinceTheKnock = Stopwatch.StartNew();
        TimeSpan? steppedBackAfter = null;
        OpenWindow? inFrontLastTime = null;

        while (sinceTheKnock.Elapsed < LongEnoughToSettle)
        {
            OpenWindow? inFront = Desktop.InFrontOf(KioskProfile.ClientProcessName);

            // Twice running, so it's something a person would see and not one odd reading.
            if (inFront is not null && inFrontLastTime is not null)
            {
                throw new VirtualKioskException($"With nothing else open, {NameOf(inFront)} was in front of the show {sinceTheKnock.Elapsed.TotalSeconds:0.0} seconds after the mouse was knocked the {which} time.");
            }

            inFrontLastTime = inFront;

            if (steppedBackAfter is null && !Desktop.IsAlwaysOnTop(show))
            {
                steppedBackAfter = sinceTheKnock.Elapsed;
            }

            await Task.Delay(200);
        }

        // Otherwise the kiosk app never noticed the mouse, and this showed nothing.
        if (steppedBackAfter is not TimeSpan after)
        {
            throw new VirtualKioskException($"The show was still always-on-top {LongEnoughToSettle.TotalSeconds:0} seconds after the mouse was knocked the {which} time, so this didn't see what a knocked mouse does.");
        }

        Note($"The {which} knock: the show stopped being always-on-top {after.TotalSeconds:0.0} seconds later, and nothing came in front of it.");
    }

    // Paired on its own first, as in WatchdogScenario, then started as a venue PC starts it, which
    // is what gives the kiosk app a log window. Returns a clock started just before that.
    private async Task<Stopwatch> StartAsAVenuePcAsync()
    {
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);
        await ShowAsync(clientId, new TestScene(Teal, "On all day", TimeSpan.FromMinutes(10)));
        await SeeAsync(Teal, "Paired and showing its show");
        await kiosk.KillAsync();

        Stopwatch sinceItStarted = Stopwatch.StartNew();
        StartKiosk("LanyardClient.Watchdog.exe");
        await SeeAsync(Teal, "Started as a venue PC starts it");

        return sinceItStarted;
    }

    // The kiosk app only keeps its show always-on-top while nobody has touched the PC.
    private static void RequireHandsOff(Stopwatch sinceItStarted)
    {
        if (Desktop.SinceLastUsed() < sinceItStarted.Elapsed)
        {
            throw new VirtualKioskException("Somebody used this PC's mouse or keyboard while this was running, which lets other windows in front of the show, as it's meant to. Run it again with hands off.");
        }
    }

    private void KeepPictureOfTheScreen(string caption)
    {
        using DesktopScreenshot screen = Desktop.TakeScreenshot();
        KeepPicture(screen, caption);
    }

    private static OpenWindow? PopUp() => Desktop.MessageBoxesOf("powershell").FirstOrDefault(x => x.Words.Contains(PopUpWords, StringComparison.Ordinal));

    // A window from a program that has nothing to do with the kiosk.
    private static Process OpenPopUp()
    {
        ProcessStartInfo start = new("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add($"Add-Type -AssemblyName System.Windows.Forms; [System.Windows.Forms.MessageBox]::Show('{PopUpWords}')");

        return Process.Start(start)!;
    }
}
