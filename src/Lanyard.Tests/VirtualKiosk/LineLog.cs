namespace Lanyard.Tests.VirtualKiosk;

// What a program printed: kept in memory so a scenario can wait for a line, and written to a file
// so a failed run can be read afterwards.
internal sealed class LineLog : IDisposable
{
    private readonly object _lock = new();
    private readonly List<string> _lines = [];
    private readonly StreamWriter _file;
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? _endedBecause;
    private bool _disposed;

    public LineLog(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _file = new StreamWriter(path, append: true) { AutoFlush = true };
    }

    // How many lines there are so far. Pass it to WaitForAsync as "after" to wait for a new line
    // rather than find one from earlier.
    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _lines.Count;
            }
        }
    }

    public void Add(string line)
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _lines.Add(line);
            _file.WriteLine($"{DateTime.UtcNow:HH:mm:ss.fff} {line}");
            Signal();
        }
    }

    // No more lines are coming (the program closed), so anything still waiting fails straight away.
    public void End(string because)
    {
        lock (_lock)
        {
            _endedBecause ??= because;
            Signal();
        }
    }

    public async Task<string> WaitForAsync(string text, TimeSpan timeout, int after = 0)
    {
        DateTime giveUpAt = DateTime.UtcNow + timeout;
        int next = after;

        while (true)
        {
            Task changed;

            lock (_lock)
            {
                for (; next < _lines.Count; next++)
                {
                    if (_lines[next].Contains(text, StringComparison.OrdinalIgnoreCase))
                    {
                        return _lines[next];
                    }
                }

                if (_endedBecause is not null)
                {
                    throw new VirtualKioskException($"{_endedBecause} while waiting for it to say \"{text}\". {Tail()}");
                }

                changed = _changed.Task;
            }

            TimeSpan left = giveUpAt - DateTime.UtcNow;

            if (left <= TimeSpan.Zero || await Task.WhenAny(changed, Task.Delay(left)) != changed)
            {
                throw new VirtualKioskException($"Waited {timeout.TotalSeconds:0} seconds for \"{text}\", which never came. {Tail()}");
            }
        }
    }

    public bool Contains(string text, int after = 0)
    {
        lock (_lock)
        {
            return _lines.Skip(after).Any(x => x.Contains(text, StringComparison.OrdinalIgnoreCase));
        }
    }

    public int CountOf(string text)
    {
        lock (_lock)
        {
            return _lines.Count(x => x.Contains(text, StringComparison.OrdinalIgnoreCase));
        }
    }

    public string Tail(int lines = 15)
    {
        lock (_lock)
        {
            return _lines.Count == 0
                ? "It hasn't printed anything."
                : $"Its last lines were:{Environment.NewLine}{string.Join(Environment.NewLine, _lines.TakeLast(lines).Select(x => $"  {x}"))}";
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _file.Dispose();
        }
    }

    private void Signal()
    {
        TaskCompletionSource changed = _changed;
        _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        changed.SetResult();
    }
}

// A scenario didn't see what it was waiting for. Its message is what the pull request comment shows,
// so it says what was expected and what was there instead.
internal sealed class VirtualKioskException(string message) : Exception(message);
