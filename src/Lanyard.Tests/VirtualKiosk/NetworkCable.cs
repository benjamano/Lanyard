using System.Net;
using System.Net.Sockets;

namespace Lanyard.Tests.VirtualKiosk;

// The cable between the kiosk and the server, which a scenario can pull out and put back. The kiosk
// is given this address instead of the server's, and everything it sends goes through here.
internal sealed class NetworkCable : IAsyncDisposable
{
    private readonly List<TcpListener> _listeners = [];
    private readonly HashSet<Socket> _sockets = [];
    private readonly object _lock = new();
    private readonly CancellationTokenSource _closing = new();

    // Completed while the cable is in; replaced by one that isn't while it's out.
    private TaskCompletionSource _pluggedIn = Completed();
    private bool _refusing;
    private volatile int _serverPort;

    public int Port { get; }

    // "localhost", because that's the one plain-http address browsers treat as secure (the camera
    // needs that) and the one the server's Content-Security-Policy allows sockets to in development.
    public Uri Url => new($"http://localhost:{Port}");

    private NetworkCable(int serverPort)
    {
        _serverPort = serverPort;

        // Both kinds of localhost: Windows tries ::1 first and takes two seconds to give up on a
        // port nothing is listening on.
        TcpListener v4 = new(IPAddress.Loopback, 0);
        v4.Start();
        Port = ((IPEndPoint)v4.LocalEndpoint).Port;
        _listeners.Add(v4);

        try
        {
            TcpListener v6 = new(IPAddress.IPv6Loopback, Port);
            v6.Start();
            _listeners.Add(v6);
        }
        catch (SocketException)
        {
            // No IPv6 on this machine (or the port is taken there): localhost then means 127.0.0.1.
        }
    }

    public static NetworkCable To(int serverPort)
    {
        NetworkCable cable = new(serverPort);

        foreach (TcpListener listener in cable._listeners)
        {
            _ = Task.Run(() => cable.AcceptAsync(listener));
        }

        return cable;
    }

    // As when the broadband or a switch dies: connections stay open but nothing arrives, and a new
    // one gets no answer. This is the harder case, because the kiosk isn't told anything is wrong.
    public void Unplug()
    {
        lock (_lock)
        {
            if (_pluggedIn.Task.IsCompleted)
            {
                _pluggedIn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }

    // As when the server restarts: every connection is cut and new ones are turned away at once.
    public void Cut()
    {
        List<Socket> open;

        lock (_lock)
        {
            _refusing = true;
            open = [.. _sockets];
        }

        foreach (Socket socket in open)
        {
            Reset(socket);
        }
    }

    // Anything held up while the cable was out carries on, as it does when a real one goes back in.
    public void PlugIn()
    {
        TaskCompletionSource waiting;

        lock (_lock)
        {
            _refusing = false;
            waiting = _pluggedIn;
        }

        waiting.TrySetResult();
    }

    // The server has come back somewhere else: new connections go there, at the same address as far
    // as the kiosk can tell.
    public void MoveTo(int serverPort) => _serverPort = serverPort;

    public async ValueTask DisposeAsync()
    {
        await _closing.CancelAsync();

        foreach (TcpListener listener in _listeners)
        {
            listener.Stop();
        }

        Cut();
        PlugIn();
    }

    private async Task AcceptAsync(TcpListener listener)
    {
        while (!_closing.IsCancellationRequested)
        {
            Socket kiosk;

            try
            {
                kiosk = await listener.AcceptSocketAsync(_closing.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                if (_closing.IsCancellationRequested)
                {
                    return;
                }

                continue;
            }

            _ = Task.Run(() => CarryAsync(kiosk));
        }
    }

    private async Task CarryAsync(Socket kiosk)
    {
        if (!TryTrack(kiosk))
        {
            Reset(kiosk);
            return;
        }

        Socket server = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        kiosk.NoDelay = true;

        try
        {
            await WaitUntilPluggedInAsync();

            if (!TryTrack(server))
            {
                return;
            }

            await server.ConnectAsync(IPAddress.Loopback, _serverPort, _closing.Token);

            Task up = PumpAsync(kiosk, server);
            Task down = PumpAsync(server, kiosk);

            // Each finishes by itself when its sender closes normally. If one fails, an end went
            // away for good, and the other would otherwise wait on it for ever.
            await await Task.WhenAny(up, down);
            await Task.WhenAll(up, down);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // Closing both sockets below is how the other end finds out - but not until the cable
            // is back, since nothing could have told it before then.
            await WaitQuietlyUntilPluggedInAsync();
        }
        finally
        {
            Forget(kiosk);
            Forget(server);
            kiosk.Dispose();
            server.Dispose();
        }
    }

    private async Task PumpAsync(Socket from, Socket to)
    {
        await Task.Yield();

        byte[] buffer = new byte[32 * 1024];

        while (true)
        {
            int read = await from.ReceiveAsync(buffer, SocketFlags.None, _closing.Token);

            await WaitUntilPluggedInAsync();

            if (read == 0)
            {
                to.Shutdown(SocketShutdown.Send);
                return;
            }

            for (int sent = 0; sent < read;)
            {
                sent += await to.SendAsync(buffer.AsMemory(sent, read - sent), SocketFlags.None, _closing.Token);
            }
        }
    }

    private Task WaitUntilPluggedInAsync()
    {
        lock (_lock)
        {
            return _pluggedIn.Task.WaitAsync(_closing.Token);
        }
    }

    private async Task WaitQuietlyUntilPluggedInAsync()
    {
        try
        {
            await WaitUntilPluggedInAsync();
        }
        catch (OperationCanceledException)
        {
            // The scenario is over.
        }
    }

    private bool TryTrack(Socket socket)
    {
        lock (_lock)
        {
            if (_refusing)
            {
                return false;
            }

            _sockets.Add(socket);
            return true;
        }
    }

    private void Forget(Socket socket)
    {
        lock (_lock)
        {
            _sockets.Remove(socket);
        }
    }

    // Lingering for zero seconds makes the close a reset, so the other end hears about it at once.
    private static void Reset(Socket socket)
    {
        try
        {
            socket.LingerState = new LingerOption(true, 0);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            // Already gone.
        }

        socket.Dispose();
    }

    private static TaskCompletionSource Completed()
    {
        TaskCompletionSource source = new(TaskCreationOptions.RunContinuationsAsynchronously);
        source.SetResult();
        return source;
    }
}
