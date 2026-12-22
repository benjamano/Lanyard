using System.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SkiaSharp;

namespace Lanyard.Tests.VirtualKiosk;

[TestClass]
[TestCategory(Category)]
public class InFrontScenario : VirtualKioskScenario
{
    private const string PopUpWords = "Not the kiosk";

    private static readonly SKColor Teal = SKColor.Parse("#0E6B6B");

    // The kiosk app looks at what's in front once a second.
    private static readonly TimeSpan LongEnoughToNotice = TimeSpan.FromSeconds(3);

    // How long the kiosk app goes on counting the PC as in use after the last touch.
    private static readonly TimeSpan InUseFor = TimeSpan.FromMinutes(2);

    // A venue's screen is watched by its customers, and none of them can click a window out of the
    // way. Whoever does sit down at the PC has to be able to get at the rest of it, and the show
    // has to cover it again once they've gone, the way a screen saver would.
    [TestMethod(DisplayName = "Other windows open over the show: it stays in front, and steps back while somebody uses the PC")]
    public Task StaysInFront() => RunAsync(async () =>
    {
        // Paired on its own first, as in WatchdogScenario, then started as a venue PC starts it,
        // which is what gives the kiosk app a log window.
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);
        await ShowAsync(clientId, new TestScene(Teal, "On all day", TimeSpan.FromMinutes(10)));
        await SeeAsync(Teal, "Paired and showing its show");
        await kiosk.KillAsync();

        Stopwatch sinceItStarted = Stopwatch.StartNew();
        StartKiosk("LanyardClient.Watchdog.exe");
        await SeeAsync(Teal, "Started as a venue PC starts it");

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

            if (Desktop.SinceLastUsed() < sinceItStarted.Elapsed)
            {
                throw new VirtualKioskException("Somebody used this PC's mouse or keyboard while this was running, which lets other windows in front of the show, as it's meant to. Run it again with hands off.");
            }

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
