using Lanyard.Infrastructure.DTO;
using Microsoft.AspNetCore.Components;

namespace Lanyard.App.Services.Undo;

// "Deleted. Undo" in place of "Are you sure?", for small things that are easy to make again (one
// per circuit; the toast is LyUndoToast in the staff shell).
//
// The action is held back: nothing is saved, sent or notified until the toast goes, so Undo simply
// means it never happens. The page takes the row off screen straight away and keeps it off with
// IsHeld. What's held also goes through as soon as another Undo is offered, when they move to
// another page, when their circuit closes and when the app shuts down - "held" never means "lost".
//
// Until it goes through, the row still exists for everything else: validation, ordering, other
// people. A page that can change the same list in another way (add, move, edit) calls FlushAsync
// first, so that change is made against what the list really holds.
public interface IUndoService
{
    // Whether there's a toast on screen to offer Undo from. False in the classic look and on
    // screens outside the staff shell, where callers ask first instead.
    bool IsAvailable { get; }

    // What the toast shows, or null for nothing.
    UndoToast? Current { get; }

    // The toast changed. May be raised from any thread.
    event Action? Changed;

    // Something that was held back turned out not to be possible. May be raised from any thread.
    event Action<string>? Failed;

    // True while a row is waiting to be removed (or being removed). Lists filter on it when they
    // load, so a refresh during the window doesn't bring the row back.
    bool IsHeld(string key);

    // Shows the toast. Settles whatever was offered before it.
    //
    // False when it wasn't taken up, and the page then leaves the row where it is: the row is
    // already on its way out, or this came so soon after the last offer that it is the same click
    // or key press landing twice (see UndoService.RepeatGuard).
    bool Offer(UndoRequest request);

    // They pressed Undo. False when there was nothing left to undo: the toast had already gone.
    Task<bool> UndoAsync();

    // Carries out anything held back, now, and completes when it has landed.
    Task FlushAsync();

    // The pointer or keyboard focus is on the toast: stop the clock, then start it again. A pause
    // can't hold an action back for good: see UndoService.LongestPause.
    void Pause();
    void Resume();

    // A leave guard has been asked whether they may leave the page and hasn't answered yet
    // ("Leave without saving?"). While one is deciding, moving on doesn't settle what is held: if
    // they stay, Undo is still there. Dispose once it has decided.
    IDisposable DecidingToLeave();
    bool IsDecidingToLeave { get; }

    // The toast attaches itself, handing over a way to run work on its circuit. Dispose to detach.
    IDisposable Attach(Func<Func<Task>, Task> dispatcher);
}

public sealed record UndoRequest
{
    // What has happened, as the toast says it: "Deleted “Fire drill”".
    public required string Message { get; init; }

    // Does it for real. Returns what went wrong, or null. It may run after the page has gone, so it
    // only calls services and touches nothing on the page.
    public required Func<Task<string?>> Commit { get; init; }

    // Rows to keep off screen while it waits. See UndoKey.
    public IReadOnlyList<string> Keys { get; init; } = [];

    // Called when it's back: after Undo, or when it turned out not to be possible. The page loads
    // its list again here.
    public EventCallback Refresh { get; init; }

    // What the toast says once it has been undone.
    public string UndoneMessage { get; init; } = "Undone";
}

public sealed record UndoToast(long Id, string Message, bool CanUndo, bool IsPaused);

public static class UndoKey
{
    // "Announcement:7". The type keeps ids of different things apart; more than one id is for a
    // row that is a pairing (a song in a playlist).
    public static string For<T>(params object[] ids) => $"{typeof(T).Name}:{string.Join(':', ids)}";
}

public static class UndoServiceExtensions
{
    // The usual case: one row, removed by a service call that returns a Result. "failure" names
    // what couldn't be done ("Couldn't delete “Fire drill”"), since it's reported seconds later.
    // False when it wasn't taken up (see Offer): leave the row on the page.
    public static bool Hold<T>(this IUndoService undo, string message, string key, Func<Task<Result<T>>> action, string failure, EventCallback refresh) =>
        undo.Offer(new UndoRequest
        {
            Message = message,
            Keys = [key],
            Commit = async () =>
            {
                Result<T> result = await action();

                return result.IsSuccess ? null : Describe(failure, result.Error);
            },
            Refresh = refresh
        });

    public static string Describe(string failure, string? error) =>
        string.IsNullOrWhiteSpace(error) ? $"{failure}." : $"{failure}: {error}";
}
