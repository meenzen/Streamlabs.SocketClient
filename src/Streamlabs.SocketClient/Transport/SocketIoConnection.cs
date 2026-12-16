using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using Microsoft.Extensions.Logging;
using Streamlabs.SocketClient.InternalExtensions;

namespace Streamlabs.SocketClient.Transport;

/// <summary>
/// A single, established Socket.IO connection. Instances are never reused: once <see cref="RunAsync"/> ends,
/// the connection is dead and a new one has to be opened.
/// </summary>
internal sealed class SocketIoConnection : IDisposable
{
    private const int BufferSize = 16 * 1024;
    private const string StreamlabsEventName = "event";

    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static readonly TimeSpan LoopShutdownTimeout = TimeSpan.FromSeconds(5);

    private readonly ClientWebSocket _socket;
    private readonly ILogger _logger;
    private readonly TimeSpan _sendTimeout;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly byte[] _buffer = new byte[BufferSize];
    private long _lastReceivedTicks;
    private long _pingSentTicks;

    private readonly int _maxMessageSize;

    private SocketIoConnection(ClientWebSocket socket, ILogger logger, TimeSpan sendTimeout, int maxMessageSize)
    {
        _maxMessageSize = maxMessageSize;
        _socket = socket;
        _logger = logger;
        _sendTimeout = sendTimeout;
        TouchLastReceived();
    }

    public EngineIoHandshake Handshake { get; private set; } = new(string.Empty, TimeSpan.Zero, TimeSpan.Zero);

    private TimeSpan LastReceived => TimeSpan.FromTicks(Interlocked.Read(ref _lastReceivedTicks));

    /// <summary>
    /// Opens the WebSocket and performs the Engine.IO and Socket.IO handshakes.
    /// The whole process is bounded by <paramref name="timeout"/>.
    /// </summary>
    public static async Task<SocketIoConnection> OpenAsync(
        Uri endpoint,
        TimeSpan timeout,
        int maxMessageSize,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        var socket = new ClientWebSocket();
        var connection = new SocketIoConnection(socket, logger, timeout, maxMessageSize);
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);
            try
            {
                await socket.ConnectAsync(endpoint, timeoutCts.Token).ConfigureAwait(false);
                await connection.HandshakeAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"Timed out after {timeout} while connecting to the server.");
            }

            return connection;
        }
        catch
        {
            connection.Abort();
            connection.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Receives packets and keeps the connection alive until it fails or is cancelled.
    /// This method never returns normally, it always throws once the connection is gone.
    /// </summary>
    public async Task RunAsync(Action<string> onEvent, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var receive = ReceiveLoopAsync(onEvent, cts.Token);
        var heartbeat = HeartbeatLoopAsync(cts.Token);

        var completed = await Task.WhenAny(receive, heartbeat).ConfigureAwait(false);

        // Tear everything down, whichever loop ended first. Aborting guarantees that pending
        // socket operations complete even if they don't honor cancellation.
        await cts.CancelCompatAsync().ConfigureAwait(false);
        Abort();

        var other = completed == receive ? heartbeat : receive;
        await Task.WhenAny(other, Task.Delay(LoopShutdownTimeout, CancellationToken.None)).ConfigureAwait(false);
        _ = other.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );

        await completed.ConfigureAwait(false);
        throw new StreamlabsConnectionException("The connection was closed.");
    }

    /// <summary>
    /// Best effort graceful disconnect. Never throws.
    /// </summary>
    public async Task CloseAsync(TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            if (_socket.State != WebSocketState.Open)
            {
                return;
            }

            await SendAsync(SocketIoProtocol.DisconnectPacket, cts.Token).ConfigureAwait(false);

            await _sendLock.WaitAsync(cts.Token).ConfigureAwait(false);
            try
            {
                await _socket
                    .CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Client disconnect", cts.Token)
                    .ConfigureAwait(false);
            }
            finally
            {
                _sendLock.Release();
            }
        }
        catch (Exception e)
        {
            // Deliberately catch everything: closing is best effort and must never prevent the session from stopping.
            SafeLog.Try(() => _logger.GracefulCloseFailed(e));
        }
    }

    public void Abort()
    {
        try
        {
            _socket.Abort();
        }
        catch (Exception e) when (e is ObjectDisposedException or WebSocketException)
        {
            // already gone
        }
    }

    public void Dispose() => _socket.Dispose();

    private async Task HandshakeAsync(CancellationToken cancellationToken)
    {
        EngineIoHandshake? handshake = null;
        while (true)
        {
            var text = await ReceiveTextAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new StreamlabsConnectionException("The server closed the connection during the handshake.");

            var packet = SocketIoProtocol.Parse(text);
            switch (packet.Kind)
            {
                case PacketKind.Open:
                    handshake = SocketIoProtocol.ParseHandshake(packet.Payload);
                    break;
                case PacketKind.Connect when packet.IsDefaultNamespace:
                    Handshake = handshake
                        ?? throw new StreamlabsConnectionException(
                            "The server sent a Socket.IO connect packet before the Engine.IO handshake."
                        );
                    return;
                case PacketKind.Error when packet.IsDefaultNamespace:
                    throw new StreamlabsConnectionException($"The server rejected the connection: {packet.Payload}");
                case PacketKind.Close:
                case PacketKind.Disconnect when packet.IsDefaultNamespace:
                    throw new StreamlabsConnectionException("The server closed the connection during the handshake.");
                case PacketKind.Ping:
                    await SendAsync(SocketIoProtocol.PongPacket + packet.Payload, cancellationToken)
                        .ConfigureAwait(false);
                    break;
                default:
                    SafeLog.Try(() => _logger.IgnoringPacket(packet.Kind));
                    break;
            }
        }
    }

    private async Task ReceiveLoopAsync(Action<string> onEvent, CancellationToken cancellationToken)
    {
        while (true)
        {
            var text = await ReceiveTextAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new StreamlabsConnectionException("The server closed the WebSocket connection.");

            var packet = SocketIoProtocol.Parse(text);
            switch (packet.Kind)
            {
                case PacketKind.Pong:
                    var roundTrip = (
                        Clock.Elapsed - TimeSpan.FromTicks(Interlocked.Read(ref _pingSentTicks))
                    ).TotalMilliseconds;
                    SafeLog.Try(() => _logger.Pong(roundTrip));
                    break;
                case PacketKind.Ping:
                    await SendAsync(SocketIoProtocol.PongPacket + packet.Payload, cancellationToken)
                        .ConfigureAwait(false);
                    break;
                case PacketKind.Event when packet.IsDefaultNamespace:
                    if (packet.AckId is { } ackId)
                    {
                        await SendAsync(SocketIoProtocol.CreateAck(ackId), cancellationToken).ConfigureAwait(false);
                    }

                    if (packet.EventName == StreamlabsEventName)
                    {
                        onEvent(packet.Payload);
                    }
                    else
                    {
                        SafeLog.Try(() => _logger.IgnoringEvent(packet.EventName));
                    }

                    break;
                case PacketKind.Disconnect when packet.IsDefaultNamespace:
                    throw new StreamlabsConnectionException("The server disconnected the client.");
                case PacketKind.Close:
                    throw new StreamlabsConnectionException("The server closed the Engine.IO session.");
                case PacketKind.Error when packet.IsDefaultNamespace:
                    throw new StreamlabsConnectionException($"The server reported an error: {packet.Payload}");
                default:
                    SafeLog.Try(() => _logger.IgnoringPacket(packet.Kind));
                    break;
            }
        }
    }

    /// <summary>
    /// Engine.IO v3: the client sends a ping every pingInterval and the server answers with a pong.
    /// If nothing at all is received for pingInterval + pingTimeout, the connection is considered dead.
    /// This catches half-open TCP connections, which would otherwise block ReceiveAsync forever.
    /// </summary>
    private async Task HeartbeatLoopAsync(CancellationToken cancellationToken)
    {
        var interval = Handshake.PingInterval;
        var timeout = Handshake.PingTimeout;
        var nextPing = Clock.Elapsed + interval;

        while (true)
        {
            var now = Clock.Elapsed;
            var lastReceived = LastReceived;
            var deadline = lastReceived + interval + timeout;
            if (now >= deadline)
            {
                throw new TimeoutException(
                    $"Nothing received from the server for {now - lastReceived}, the connection is considered dead."
                );
            }

            if (now >= nextPing)
            {
                Interlocked.Exchange(ref _pingSentTicks, now.Ticks);
                await SendAsync(SocketIoProtocol.PingPacket, cancellationToken).ConfigureAwait(false);
                SafeLog.Try(() => _logger.Ping());
                nextPing = now + interval;
                continue;
            }

            var wait = (nextPing < deadline ? nextPing : deadline) - now;
            if (wait < TimeSpan.FromMilliseconds(1))
            {
                wait = TimeSpan.FromMilliseconds(1);
            }

            await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Receives one complete text message. Binary messages are skipped. Returns null when the server
    /// initiated the WebSocket close handshake.
    /// </summary>
    private async Task<string?> ReceiveTextAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            // Only allocated for messages that don't fit into the receive buffer.
            byte[]? fragments = null;
            var length = 0;
            WebSocketReceiveResult result;
            do
            {
                result = await _socket
                    .ReceiveAsync(new ArraySegment<byte>(_buffer), cancellationToken)
                    .ConfigureAwait(false);
                TouchLastReceived();

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return null;
                }

                if (length + result.Count > _maxMessageSize)
                {
                    throw new StreamlabsConnectionException(
                        $"Received a message larger than {_maxMessageSize} bytes (see StreamlabsOptions.MaxMessageSize)."
                    );
                }

                if (!result.EndOfMessage || fragments is not null)
                {
                    fragments = AppendFragment(fragments, length, result.Count);
                }

                length += result.Count;
            } while (!result.EndOfMessage);

            if (result.MessageType != WebSocketMessageType.Text)
            {
                SafeLog.Try(() => _logger.IgnoringPacket(PacketKind.Binary));
                continue;
            }

            return Encoding.UTF8.GetString(fragments ?? _buffer, 0, length);
        }
    }

    /// <summary>
    /// Appends the current contents of the receive buffer to the fragment buffer, growing it as needed.
    /// </summary>
    private byte[] AppendFragment(byte[]? fragments, int length, int count)
    {
        fragments ??= new byte[BufferSize * 2];
        if (fragments.Length < length + count)
        {
            Array.Resize(ref fragments, Math.Max(fragments.Length * 2, length + count));
        }

        Buffer.BlockCopy(_buffer, 0, fragments, length, count);
        return fragments;
    }

    private async Task SendAsync(string text, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_sendTimeout);
        try
        {
            await _sendLock.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            try
            {
                await _socket
                    .SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, timeoutCts.Token)
                    .ConfigureAwait(false);
            }
            finally
            {
                _sendLock.Release();
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out after {_sendTimeout} while sending data to the server.");
        }
    }

    private void TouchLastReceived() => Interlocked.Exchange(ref _lastReceivedTicks, Clock.Elapsed.Ticks);
}
