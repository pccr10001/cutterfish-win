using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Android14Win.Services;

/// <summary>
/// Local TCP server on 127.0.0.1:27183 that accepts outbound connections from
/// HostImeBridge.apk running inside Android (10.0.2.2:27183).
/// Enables zero-latency Windows Host Chinese IME direct text commit into Android,
/// real-time bidirectional Host <-> Guest clipboard sync, and live Guest display
/// rotation event reporting — all working independently of ADB status.
/// </summary>
public sealed class ImeBridgeServer : IDisposable
{
    public const int Port = 27183;
    public const int MaxClipboardBytes = 2 * 1024 * 1024;

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _writeLock = new();
    private StreamWriter? _writer;
    private TcpClient? _client;
    private bool _disposed;

    public bool IsConnected => _writer != null;
    public bool IsInputFocused { get; private set; }
    public int LastGuestRotation { get; private set; } = -1;

    public event Action<bool>? ConnectionChanged;
    public event Action<bool>? InputFocusChanged;
    public event Action<string>? ClipboardReceived;
    /// <summary>Raised when Android Display 0 rotation changes: (rotation 0..3, displayWidth, displayHeight).</summary>
    public event Action<int, int, int>? GuestRotationChanged;

    public ImeBridgeServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, Port);
        _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _listener.Start();
        _ = Task.Run(AcceptLoopAsync);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                client.NoDelay = true;
                _ = Task.Run(() => HandleClientAsync(client));
            }
            catch (OperationCanceledException) { break; }
            catch { await Task.Delay(300); }
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        StreamWriter? myWriter = null;
        try
        {
            var stream = client.GetStream();
            myWriter = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            using var reader = new StreamReader(stream, Encoding.UTF8);

            lock (_writeLock)
            {
                try { _client?.Close(); } catch { }
                _client = client;
                _writer = myWriter;
            }
            ConnectionChanged?.Invoke(true);

            while (!_cts.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(_cts.Token);
                if (line == null) break;
                if (line.StartsWith("FOCUS ", StringComparison.Ordinal))
                {
                    bool focused = line.Length >= 7 && line[6] == '1';
                    IsInputFocused = focused;
                    InputFocusChanged?.Invoke(focused);
                }
                else if (line.StartsWith("CLIP ", StringComparison.Ordinal))
                {
                    try
                    {
                        byte[] raw = Convert.FromBase64String(line[5..]);
                        if (raw.Length > 0 && raw.Length <= MaxClipboardBytes)
                        {
                            string text = Encoding.UTF8.GetString(raw);
                            ClipboardReceived?.Invoke(text);
                        }
                    }
                    catch { }
                }
                else if (line.StartsWith("ROTATION ", StringComparison.Ordinal))
                {
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 4 &&
                        int.TryParse(parts[1], out int rot) &&
                        int.TryParse(parts[2], out int w) &&
                        int.TryParse(parts[3], out int h))
                    {
                        rot = ((rot % 4) + 4) % 4;
                        LastGuestRotation = rot;
                        GuestRotationChanged?.Invoke(rot, Math.Max(1, w), Math.Max(1, h));
                    }
                }
            }
        }
        catch { }
        finally
        {
            lock (_writeLock)
            {
                if (ReferenceEquals(_writer, myWriter))
                {
                    _writer = null;
                    _client = null;
                    IsInputFocused = false;
                }
            }
            try { client.Close(); } catch { }
            ConnectionChanged?.Invoke(IsConnected);
            InputFocusChanged?.Invoke(false);
        }
    }

    private bool SendLine(string line)
    {
        lock (_writeLock)
        {
            if (_writer == null) return false;
            try
            {
                _writer.WriteLine(line);
                return true;
            }
            catch
            {
                _writer = null;
                try { _client?.Close(); } catch { }
                _client = null;
                ConnectionChanged?.Invoke(false);
                return false;
            }
        }
    }

    public bool SendCommitText(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
        return SendLine("COMMIT " + b64);
    }

    public bool SendComposingText(string text)
    {
        string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(text ?? string.Empty));
        return SendLine("COMPOSE " + b64);
    }

    public bool SendFinishComposing() => SendLine("FINISH");
    public bool SendBackspace() => SendLine("BACKSPACE");
    public bool SendEnter() => SendLine("ENTER");

    public bool SendSetClipboard(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        if (utf8.Length > MaxClipboardBytes) return false;
        return SendLine("SET_CLIP " + Convert.ToBase64String(utf8));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        lock (_writeLock)
        {
            try { _client?.Close(); } catch { }
            _client = null;
            _writer = null;
        }
        _cts.Dispose();
    }
}
