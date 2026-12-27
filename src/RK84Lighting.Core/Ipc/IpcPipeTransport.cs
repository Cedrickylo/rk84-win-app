using System.IO.Pipes;
using System.Text;

namespace RK84Lighting.Core.Ipc;

/// <summary>
/// Lightweight, zero-disk-I/O Windows Named Pipe server hosted in the headless Service process.
/// Uses CurrentUserOnly ACLs and async IOCP waits (0% idle CPU, 0 allocations when no UI is attached).
/// </summary>
public sealed class IpcPipeServer : IDisposable
{
    private readonly string _pipeName;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private volatile StreamWriter? _activeWriter;
    private bool _disposed;

    public bool HasConnectedClient => _activeWriter is not null;

    public event Action? ClientConnected;
    public event Action? ClientDisconnected;
    public event Action<IpcCommand>? CommandReceived;

    public IpcPipeServer(string pipeName = IpcConstants.PipeName)
    {
        _pipeName = pipeName;
    }

    public void Start()
    {
        _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public void SendSnapshot(EngineSnapshot snapshot)
    {
        var writer = _activeWriter;
        if (writer is null || _disposed) return;

        string payload;
        try
        {
            payload = IpcSerializer.SerializeSnapshot(snapshot);
        }
        catch
        {
            return;
        }

        _ = WriteLineAsync(writer, payload);
    }

    private async Task WriteLineAsync(StreamWriter writer, string line)
    {
        try
        {
            await _writeLock.WaitAsync(_cts.Token).ConfigureAwait(false);
            try
            {
                if (!ReferenceEquals(_activeWriter, writer)) return;
                await writer.WriteLineAsync(line).ConfigureAwait(false);
                await writer.FlushAsync().ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }
        catch
        {
            // Pipe closed by UI process exit/crash — handled gracefully by AcceptLoopAsync
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.InOut,
                    maxNumberOfServerInstances: 2,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
                    inBufferSize: 16384,
                    outBufferSize: 32768);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
                using var writer = new StreamWriter(server, new UTF8Encoding(false), bufferSize: 8192, leaveOpen: true);

                _activeWriter = writer;
                ClientConnected?.Invoke();

                while (!ct.IsCancellationRequested && server.IsConnected)
                {
                    var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    if (line is null) break;
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    try
                    {
                        var cmd = IpcSerializer.DeserializeCommand(line);
                        if (cmd is not null)
                            CommandReceived?.Invoke(cmd);
                    }
                    catch
                    {
                        // Ignore malformed messages without taking down the service
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Transient pipe error or client crash — recover cleanly and wait for next UI connection
                try { await Task.Delay(120, ct).ConfigureAwait(false); } catch { break; }
            }
            finally
            {
                if (_activeWriter is not null)
                {
                    _activeWriter = null;
                    ClientDisconnected?.Invoke();
                }

                try { server?.Dispose(); } catch { }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _activeWriter = null;
        try { _cts.Cancel(); } catch { }
        _cts.Dispose();
        _writeLock.Dispose();
    }
}

/// <summary>
/// Auto-reconnecting Named Pipe client hosted in the UI process.
/// If the background Service process crashes, this client survives, triggers automatic service recovery,
/// and seamlessly reconnects without crashing the Settings UI.
/// </summary>
public sealed class IpcPipeClient : IDisposable
{
    private readonly string _pipeName;
    private readonly Action? _ensureServiceRunning;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private volatile StreamWriter? _writer;
    private volatile EngineSnapshot? _latestSnapshot;
    private bool _disposed;

    public bool IsConnectedToService => _writer is not null;
    public EngineSnapshot? LatestSnapshot => _latestSnapshot;

    public event Action<EngineSnapshot>? SnapshotReceived;
    public event Action<bool>? ServiceConnectionChanged;

    public IpcPipeClient(string pipeName = IpcConstants.PipeName, Action? ensureServiceRunning = null)
    {
        _pipeName = pipeName;
        _ensureServiceRunning = ensureServiceRunning;
    }

    public void Start()
    {
        _ = Task.Run(() => ConnectionLoopAsync(_cts.Token));
    }

    public void SendCommand(IpcCommand command)
    {
        var writer = _writer;
        if (writer is null || _disposed) return;

        string payload;
        try
        {
            payload = IpcSerializer.SerializeCommand(command);
        }
        catch
        {
            return;
        }

        _ = WriteLineAsync(writer, payload);
    }

    private async Task WriteLineAsync(StreamWriter writer, string line)
    {
        try
        {
            await _writeLock.WaitAsync(_cts.Token).ConfigureAwait(false);
            try
            {
                if (!ReferenceEquals(_writer, writer)) return;
                await writer.WriteLineAsync(line).ConfigureAwait(false);
                await writer.FlushAsync().ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }
        catch
        {
            // Disconnection handled by ConnectionLoopAsync
        }
    }

    private async Task ConnectionLoopAsync(CancellationToken ct)
    {
        var failedAttempts = 0;

        while (!ct.IsCancellationRequested)
        {
            NamedPipeClientStream? client = null;
            try
            {
                client = new NamedPipeClientStream(
                    ".",
                    _pipeName,
                    PipeDirection.InOut,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await client.ConnectAsync(1200, ct).ConfigureAwait(false);
                failedAttempts = 0;

                using var reader = new StreamReader(client, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 8192, leaveOpen: true);
                using var writer = new StreamWriter(client, new UTF8Encoding(false), bufferSize: 4096, leaveOpen: true);

                _writer = writer;
                ServiceConnectionChanged?.Invoke(true);

                // Request fresh authoritative snapshot immediately on connect
                SendCommand(new IpcCommand { Type = IpcCommandType.GetSnapshot });

                while (!ct.IsCancellationRequested && client.IsConnected)
                {
                    var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    if (line is null) break;
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    try
                    {
                        var snap = IpcSerializer.DeserializeSnapshot(line);
                        if (snap is not null)
                        {
                            _latestSnapshot = snap;
                            SnapshotReceived?.Invoke(snap);
                        }
                    }
                    catch
                    {
                        // Ignore malformed frame
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                failedAttempts++;
                if (failedAttempts == 1 || failedAttempts % 3 == 0)
                {
                    // Auto-recover if the background service process crashed or exited unexpectedly
                    try { _ensureServiceRunning?.Invoke(); } catch { }
                }
            }
            finally
            {
                if (_writer is not null)
                {
                    _writer = null;
                    ServiceConnectionChanged?.Invoke(false);
                }

                try { client?.Dispose(); } catch { }
            }

            try
            {
                await Task.Delay(failedAttempts <= 2 ? 250 : 750, ct).ConfigureAwait(false);
            }
            catch
            {
                break;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _writer = null;
        try { _cts.Cancel(); } catch { }
        _cts.Dispose();
        _writeLock.Dispose();
    }
}
