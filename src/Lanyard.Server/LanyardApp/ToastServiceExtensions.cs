using System.Runtime.CompilerServices;
using Microsoft.FluentUI.AspNetCore.Components;

namespace Lanyard.App;

public static class ToastServiceExtensions
{
    // The problems on screen (or queued) for each circuit's notification service, so one that is
    // already showing isn't shown again on top of itself. Only errors and warnings: a second
    // "Shift added." is a second shift, and needs its own confirmation.
    private static readonly ConditionalWeakTable<INotificationService, HashSet<string>> Showing = [];

    public static void ShowSuccess(this INotificationService service, string message)
        => Show(service, ToastIntent.Success, message);

    public static void ShowError(this INotificationService service, string message)
        => Show(service, ToastIntent.Error, message);

    public static void ShowWarning(this INotificationService service, string message)
        => Show(service, ToastIntent.Warning, message);

    public static void ShowInfo(this INotificationService service, string message)
        => Show(service, ToastIntent.Info, message);

    private static void Show(INotificationService service, ToastIntent intent, string message)
    {
        bool isError = intent == ToastIntent.Error;
        HashSet<string> showing = Showing.GetOrCreateValue(service);
        string key = $"{(int)intent}:{message}";

        if (isError || intent == ToastIntent.Warning)
        {
            lock (showing)
            {
                if (!showing.Add(key))
                {
                    return;
                }
            }
        }

        Task shown;

        try
        {
            shown = service.ShowToastAsync(o =>
            {
                o.Intent = intent;
                o.Title = message;
                o.Lifetime = ToastTiming.Lifetime(message, isError);
                // Only an error interrupts a screen reader; "Saved." waits its turn.
                o.Politeness = isError ? ToastPoliteness.Assertive : ToastPoliteness.Polite;
            });
        }
        catch
        {
            Forget(showing, key);
            throw;
        }

        // The task ends when the toast closes, however it closed.
        _ = shown.ContinueWith(_ => Forget(showing, key), TaskScheduler.Default);
    }

    private static void Forget(HashSet<string> showing, string key)
    {
        lock (showing)
        {
            showing.Remove(key);
        }
    }
}
