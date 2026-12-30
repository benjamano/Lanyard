using System.Runtime.CompilerServices;
using Microsoft.FluentUI.AspNetCore.Components;

namespace Lanyard.App;

/// <summary>
/// One message on its way to the screen, or on it. No lifetime means it stays until it's closed.
/// <paramref name="Times"/> goes up when the same problem happens again while it's still there.
/// </summary>
public sealed record ShownMessage(long Id, ToastIntent Intent, string Text, TimeSpan? Lifetime, int Times = 1);

/// <summary>
/// Where ShowSuccess, ShowError and the rest go in the new look: LyMessages, once the page is live.
/// There is one for each circuit's notification service, found through it, so the call sites don't
/// change. With nothing attached (the classic look, and the prerender) a message is Fluent's own
/// toast, as before.
/// </summary>
public sealed class MessageOutlet
{
    // The page says when each one has gone. If it couldn't (the connection dropped), the oldest go
    // from here instead; on screen they aren't affected.
    public const int Most = 20;

    private static readonly ConditionalWeakTable<INotificationService, MessageOutlet> Outlets = [];

    private readonly Lock _lock = new();
    private readonly List<ShownMessage> _messages = [];
    private Attachment? _attached;
    private long _lastId;

    public static MessageOutlet For(INotificationService service) => Outlets.GetValue(service, _ => new MessageOutlet());

    public IReadOnlyList<ShownMessage> Messages
    {
        get
        {
            lock (_lock)
            {
                return [.. _messages];
            }
        }
    }

    /// <summary><paramref name="changed"/> is called from any thread when <see cref="Messages"/> changes.</summary>
    public IDisposable Attach(Action changed)
    {
        Attachment attachment = new(this, changed);

        lock (_lock)
        {
            _attached = attachment;
            _messages.Clear();
        }

        return attachment;
    }

    /// <summary>False when nothing is on screen to show it.</summary>
    public bool TryShow(ToastIntent intent, string text)
    {
        Attachment? attached;

        lock (_lock)
        {
            attached = _attached;

            if (attached is null)
            {
                return false;
            }

            // Only errors and warnings: a second "Shift added." is a second shift, and needs its own
            // confirmation. An error stays up, so failing the same way again has to show somehow.
            int same = intent is ToastIntent.Error or ToastIntent.Warning
                ? _messages.FindIndex(x => x.Intent == intent && x.Text == text)
                : -1;

            if (same >= 0)
            {
                _messages[same] = _messages[same] with { Times = _messages[same].Times + 1 };
            }
            else
            {
                _messages.Add(new ShownMessage(++_lastId, intent, text,
                    intent == ToastIntent.Error ? null : ToastTiming.Lifetime(text, isError: false)));

                if (_messages.Count > Most)
                {
                    // An error only when there's nothing else: nobody may have seen it yet.
                    int oldest = _messages.FindIndex(x => x.Lifetime is not null);
                    _messages.RemoveAt(Math.Max(oldest, 0));
                }
            }
        }

        attached.Changed();

        return true;
    }

    /// <summary>
    /// A message has gone from the screen, having been shown <paramref name="times"/> times. If the
    /// problem has happened again since, it stays, and the page shows it again.
    /// </summary>
    public void Closed(long id, int times)
    {
        lock (_lock)
        {
            _messages.RemoveAll(x => x.Id == id && x.Times <= times);
        }
    }

    private void Detach(Attachment attachment)
    {
        lock (_lock)
        {
            if (ReferenceEquals(_attached, attachment))
            {
                _attached = null;
                _messages.Clear();
            }
        }
    }

    private sealed class Attachment(MessageOutlet outlet, Action changed) : IDisposable
    {
        public Action Changed { get; } = changed;

        public void Dispose() => outlet.Detach(this);
    }
}
