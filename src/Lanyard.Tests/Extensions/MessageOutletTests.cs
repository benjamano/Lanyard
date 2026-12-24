using Lanyard.App;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.JSInterop;
using Moq;

namespace Lanyard.Tests.Extensions;

[TestClass]
public class MessageOutletTests
{
    private readonly INotificationService _service = CreateService();
    private int _changes;

    private IReadOnlyList<ShownMessage> Shown => MessageOutlet.For(_service).Messages;

    // Fluent's own: the interface has internal members, so Moq can't stand in for it.
    private static INotificationService CreateService() => new ServiceCollection()
        .AddLogging()
        .AddSingleton(Mock.Of<IJSRuntime>())
        .AddFluentUIComponents()
        .BuildServiceProvider()
        .CreateScope().ServiceProvider.GetRequiredService<INotificationService>();

    private IDisposable Attach() => MessageOutlet.For(_service).Attach(() => _changes++);

    [TestMethod]
    public void Attached_ShowsEachKind()
    {
        using IDisposable attachment = Attach();

        _service.ShowSuccess("Saved.");
        _service.ShowWarning("Check the time.");
        _service.ShowInfo("Reading the rota.");

        CollectionAssert.AreEqual(new[] { "Saved.", "Check the time.", "Reading the rota." }, Shown.Select(x => x.Text).ToArray());
        Assert.IsTrue(Shown.All(x => x.Lifetime == TimeSpan.FromSeconds(5)));
    }

    [TestMethod]
    public void Error_StaysUntilClosed()
    {
        using IDisposable attachment = Attach();

        _service.ShowError("Couldn't save the shift.");

        Assert.IsNull(Shown.Single().Lifetime);
    }

    [TestMethod]
    public void SameProblemWhileShowing_IsPointedAt_NotShownTwice()
    {
        using IDisposable attachment = Attach();

        _service.ShowError("Couldn't save the shift.");
        _service.ShowError("Couldn't save the shift.");

        Assert.HasCount(1, Shown);
        Assert.AreEqual(2, Shown[0].Times);
        Assert.AreEqual(2, _changes);
    }

    [TestMethod]
    public void SameProblemAfterClosing_IsShownAgain()
    {
        using IDisposable attachment = Attach();

        _service.ShowError("Couldn't save the shift.");
        MessageOutlet.For(_service).Closed(Shown[0].Id, 1);
        Assert.IsEmpty(Shown);

        _service.ShowError("Couldn't save the shift.");

        Assert.AreEqual(1, Shown.Single().Times);
    }

    [TestMethod]
    public void SameProblemAsTheFirstIsClosed_StaysToBeShownAgain()
    {
        using IDisposable attachment = Attach();

        _service.ShowError("Couldn't save the shift.");
        _service.ShowError("Couldn't save the shift.");
        MessageOutlet.For(_service).Closed(Shown[0].Id, 1);

        Assert.HasCount(1, Shown);
    }

    [TestMethod]
    public void NeverToldTheyHaveGone_DropsTheOldestThatIsNotAnError()
    {
        using IDisposable attachment = Attach();

        _service.ShowError("Couldn't save the shift.");

        for (int i = 0; i < MessageOutlet.Most; i++)
        {
            _service.ShowSuccess($"Shift {i} added.");
        }

        Assert.HasCount(MessageOutlet.Most, Shown);
        Assert.AreEqual("Couldn't save the shift.", Shown[0].Text);
        Assert.AreEqual("Shift 1 added.", Shown[1].Text);
    }

    [TestMethod]
    public void SameTextAsAnErrorAndAWarning_AreTwoMessages()
    {
        using IDisposable attachment = Attach();

        _service.ShowError("The kiosk is offline.");
        _service.ShowWarning("The kiosk is offline.");

        Assert.HasCount(2, Shown);
    }

    [TestMethod]
    public void SameSuccessTwice_IsShownTwice()
    {
        using IDisposable attachment = Attach();

        _service.ShowSuccess("Shift added.");
        _service.ShowSuccess("Shift added.");

        Assert.HasCount(2, Shown);
    }

    [TestMethod]
    public void NothingAttached_IsNotShown()
    {
        Assert.IsFalse(MessageOutlet.For(_service).TryShow(ToastIntent.Success, "Saved."));
    }

    [TestMethod]
    public void OldPageLeavingAfterTheNewOneAttached_KeepsTheNewOne()
    {
        IDisposable old = Attach();
        using IDisposable current = Attach();

        old.Dispose();

        Assert.IsTrue(MessageOutlet.For(_service).TryShow(ToastIntent.Success, "Saved."));
    }

    [TestMethod]
    public void EachPersonsMessagesAreTheirOwn()
    {
        using IDisposable attachment = Attach();
        INotificationService someoneElse = CreateService();

        Assert.IsFalse(MessageOutlet.For(someoneElse).TryShow(ToastIntent.Error, "Couldn't save."));
        Assert.IsEmpty(Shown);
    }
}
