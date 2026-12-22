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

    // A venue's screen is watched by its customers, and none of them can click a window out of the way.
    [TestMethod(DisplayName = "Other windows open over the show: it stays in front, until somebody uses the PC")]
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

        // The show used to open behind this now and then. On top of the pile is as far forward as
        // an ordinary window gets, so this is that, every time.
        nint logWindow = 0;
        await WaitUntilAsync("the kiosk app's log window to open", TimeSpan.FromSeconds(30), () => Task.FromResult((logWindow = Desktop.WindowTitled(LogWindowTitle)) != 0));

        Desktop.PutOnTop(logWindow);
        await Task.Delay(LongEnoughToNotice);
        await SeeAsync(Teal, "The app's own log window put on top of the pile: the show is still in front");

        using Process popUp = OpenPopUp();

        try
        {
            OpenWindow? box = null;
            await WaitUntilAsync("another program to open a window", TimeSpan.FromSeconds(60), () => Task.FromResult((box = PopUp()) is not null));

            Desktop.PutOnTop(box!.Handle);
            await Task.Delay(LongEnoughToNotice);
            await SeeAsync(Teal, "Another program's window put on top of the pile: the show is still in front");

            if (Desktop.SinceLastUsed() < sinceItStarted.Elapsed)
            {
                throw new VirtualKioskException("Somebody used this PC's mouse or keyboard while this was running, which lets other windows in front of the show, as it's meant to. Run it again with hands off.");
            }

            // Whoever sits down at the PC has to be able to get at the rest of it.
            Desktop.MoveTheMouse();

            await WaitUntilAsync("the other program's window to come in front once somebody was using the PC", TimeSpan.FromSeconds(15), () =>
            {
                Desktop.PutOnTop(box.Handle);
                return Task.FromResult(Desktop.InFrontOf(KioskProfile.ClientProcessName)?.Words.Contains(PopUpWords, StringComparison.Ordinal) == true);
            });

            using DesktopScreenshot screen = Desktop.TakeScreenshot();
            KeepPicture(screen, "Somebody is using the PC: the other window can come in front");
        }
        finally
        {
            popUp.Kill(entireProcessTree: true);
        }
    });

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
