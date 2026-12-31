using System.Net.Sockets;
using System.Text;

namespace OpenQCY_Desktop.Linux.Services;

public sealed class SingleInstanceGuard : IDisposable
{
    private readonly string _socketPath;
    private readonly Socket? _serverSocket;
    private readonly CancellationTokenSource _cts = new();
    private int _disposed;

    private SingleInstanceGuard(string socketPath, Socket? serverSocket)
    {
        _socketPath = socketPath;
        _serverSocket = serverSocket;
    }

    public event Action? ActivationRequested;

    public static SingleInstanceGuard? TryAcquire(bool notifyExistingIfPresent, string? customSocketPath = null)
    {
        var socketPath = customSocketPath ?? GetDefaultSocketPath();
        var directory = Path.GetDirectoryName(socketPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        if (File.Exists(socketPath))
        {
            if (TrySignalExisting(socketPath, notifyExistingIfPresent))
            {
                return null;
            }

            try
            {
                File.Delete(socketPath);
            }
            catch
            {
            }
        }

        try
        {
            var server = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            server.Bind(new UnixDomainSocketEndPoint(socketPath));
            server.Listen(4);
            var guard = new SingleInstanceGuard(socketPath, server);
            _ = guard.AcceptLoopAsync();
            return guard;
        }
        catch
        {
            // If another instance won the bind race, signal it and exit cleanly.
            if (TrySignalExisting(socketPath, notifyExistingIfPresent))
            {
                return null;
            }

            // No other instance answered; allow the app to launch without IPC rather than silently exiting.
            return new SingleInstanceGuard(socketPath, serverSocket: null);
        }
    }

    private static bool TrySignalExisting(string socketPath, bool sendShow)
    {
        try
        {
            using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            client.Connect(new UnixDomainSocketEndPoint(socketPath));
            if (sendShow)
            {
                client.Send("SHOW"u8);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task AcceptLoopAsync()
    {
        if (_serverSocket is null)
        {
            return;
        }

        var buffer = new byte[16];
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                using var client = await _serverSocket.AcceptAsync(_cts.Token);
                var bytesRead = await client.ReceiveAsync(buffer, SocketFlags.None, _cts.Token);
                if (bytesRead > 0 &&
                    Encoding.UTF8.GetString(buffer, 0, bytesRead).Contains("SHOW", StringComparison.Ordinal))
                {
                    ActivationRequested?.Invoke();
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
            }
        }
    }

    public static string GetDefaultSocketPath()
    {
        var runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!string.IsNullOrWhiteSpace(runtimeDir) && Directory.Exists(runtimeDir))
        {
            return Path.Combine(runtimeDir, "openqcy-desktop.sock");
        }

        return Path.Combine(Path.GetTempPath(), $"openqcy-desktop-{Environment.UserName}.sock");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _cts.Cancel();
        try
        {
            _serverSocket?.Dispose();
        }
        catch
        {
        }

        try
        {
            if (_serverSocket is not null && File.Exists(_socketPath))
            {
                File.Delete(_socketPath);
            }
        }
        catch
        {
        }

        _cts.Dispose();
    }
}
