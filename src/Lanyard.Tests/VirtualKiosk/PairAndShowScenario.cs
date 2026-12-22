using Lanyard.Application.Services;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SkiaSharp;

namespace Lanyard.Tests.VirtualKiosk;

[TestClass]
[TestCategory(Category)]
public class PairAndShowScenario : VirtualKioskScenario
{
    [TestMethod(DisplayName = "Pairs with a code, then fills the screen with its show")]
    public Task PairAndShow() => RunStepAsync(async () =>
    {
        KioskProcess kiosk = StartKiosk();

        string line = await kiosk.Output.WaitForAsync("Pairing code: ", TimeSpan.FromSeconds(60));
        await SeeAsync(PairingScreenColour, "A new kiosk, waiting to be paired");

        Guid clientId = await ApproveAsync(line.Split("Pairing code: ")[1][..9]);
        await ShowAsync(clientId, new TestScene(SKColor.Parse("#0B6E4F"), "Welcome", TimeSpan.FromSeconds(30)));
        await SeeAsync(SKColor.Parse("#0B6E4F"), "Its show, filling the screen");

        Result<IEnumerable<ClientAvailableScreen>> screens = await Server.AsAdminAsync(services =>
            services.GetRequiredService<IClientService>().GetClientAvailableScreensAsync(clientId));

        using DesktopScreenshot screen = Desktop.TakeScreenshot();
        ClientAvailableScreen reported = Require(screens, "Reading the kiosk's screens").Single(x => x.Index == 0);
        Assert.AreEqual($"{screen.Width}x{screen.Height}", $"{reported.Width}x{reported.Height}", "The size of screen the kiosk told the server it has");
    });
}
