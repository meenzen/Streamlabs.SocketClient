using System.Diagnostics;
using System.Net.WebSockets;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Streamlabs.SocketClient.InternalExtensions;

namespace Streamlabs.SocketClient.Transport;

/// <summary>
/// Keeps a Socket.IO connection alive from <see cref="StartAsync"/> until <see cref="StopAsync"/> or
/// <see cref="Dispose"/>. Whatever happens to an individual connection, the supervisor loop opens a new one
/// (with exponential backoff), so the session can never get stuck in a disconnected state.
/// </summary>
internal sealed class SocketIoSession : IDisposable
{
    private const int MaxAttempt = 1000;

    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static readonly TimeSpan GracefulCloseTimeout = TimeSpan.FromSeconds(2);

    private readonly Uri _endpoint;
    private readonly StreamlabsOptions _options;
    private readonly ILogger _logger;
    private readonly Action<string> _dispatch;
    private readonly CancellationTokenSource _stopping = new();
    private readonly TaskCompletionSource<Exception?> _firstAttempt = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private readonly Channel<string> _events;

    /// <summary>
    /// The session whose event handler is currently running synchronously on this thread. Used to detect
    /// <see cref="StopAsync"/> being called (and possibly blocked on) from an event handler. Unlike an AsyncLocal,
    /// this does not leak into background work that handlers start.
    /// </summary>
    [ThreadStatic]
    private static SocketIoSession? t_dispatchingSession;

    private readonly Random _random = new();
    private Task _supervisor = Task.CompletedTask;
    private Task _dispatcher = Task.CompletedTask;
    private SocketIoConnection? _current;
    private int _attempt;
    private int _stopCalled;
    private int _connected;
    private long _droppedEvents;
    private long _queuedChars;
    private readonly long _maxQueuedChars;
    private volatile bool _stopRequested;
    private volatile bool _discardEvents;

    public SocketIoSession(Uri endpoint, StreamlabsOptions options, ILogger logger, Action<string> dispatch)
    {
        _endpoint = endpoint;
        _options = options;
        _logger = logger;
        _dispatch = dispatch;

        // Queued events are strings: UTF-16, two bytes per char.
        _maxQueuedChars = options.EventQueueMaxBytes / sizeof(char);
        _events = Channel.CreateBounded<string>(
            new BoundedChannelOptions(options.EventQueueCapacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,

                // StopAsync discards the backlog while the dispatcher may still be reading.
                SingleReader = false,
                SingleWriter = true,
            },
            OnEventDropped
        );
    }

    /// <summary>
    /// False once the supervisor stopped, which only happens when the session is stopped or disposed,
    /// or when reconnection is disabled and the connection was lost.
    /// </summary>
    public bool IsRunning => !_supervisor.IsCompleted;

    public bool IsConnected => Volatile.Read(ref _connected) == 1;

    private bool IsStopping => _stopRequested || _stopping.IsCancellationRequested;

    /// <summary>
    /// Starts the session and waits for the outcome of the first connection attempt.
    /// If it fails and reconnection is enabled, the session keeps retrying in the background.
    /// </summary>
    public async Task StartAsync()
    {
        // Don't capture the caller's ExecutionContext (logging scopes, Activity, AsyncLocals) for the whole
        // lifetime of the session.
        using (ExecutionContext.SuppressFlow())
        {
            _dispatcher = Task.Run(DispatchLoopAsync, CancellationToken.None);
            _supervisor = Task.Run(() => SuperviseAsync(_stopping.Token), CancellationToken.None);
        }

#pragma warning disable VSTHRD003 // The awaited tasks are owned by this class.
        var failure = await _firstAttempt.Task.ConfigureAwait(false);
#pragma warning restore VSTHRD003
        if (failure is null || IsStopping)
        {
            return;
        }

        if (_options.Reconnection)
        {
            SafeLog.Try(() => _logger.InitialConnectFailed());
            return;
        }

        await StopAsync().ConfigureAwait(false);
        throw failure as StreamlabsConnectionException
            ?? new StreamlabsConnectionException("Failed to connect to Streamlabs.", failure);
    }

    /// <summary>
    /// Disconnects gracefully and stops reconnecting. Events that were already received are delivered before
    /// this returns, unless the event handlers take longer than <see cref="StreamlabsOptions.DispatchDrainTimeout"/>
    /// or this is called from an event handler.
    /// </summary>
    public async Task StopAsync()
    {
        // Must be checked before the first await, while still on the caller's thread.
        var calledFromHandler = t_dispatchingSession == this;

        if (Interlocked.Exchange(ref _stopCalled, 1) == 1)
        {
            return;
        }

        _stopRequested = true;
        try
        {
            try
            {
                var current = Volatile.Read(ref _current);
                if (current is not null)
                {
                    await current.CloseAsync(GracefulCloseTimeout).ConfigureAwait(false);
                }
            }
            finally
            {
                await _stopping.CancelCompatAsync().ConfigureAwait(false);

#pragma warning disable VSTHRD003 // The awaited task is owned by this class.
                await _supervisor.ConfigureAwait(false);
#pragma warning restore VSTHRD003
            }
        }
        finally
        {
            _events.Writer.TryComplete();
            await DrainEventsAsync(calledFromHandler).ConfigureAwait(false);
        }

        _stopping.Dispose();
    }

    /// <summary>
    /// Stops the session without waiting. Events that were not yet delivered are discarded.
    /// </summary>
    public void Dispose()
    {
        _stopRequested = true;
        _discardEvents = true;
        try
        {
            _stopping.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // already stopped
        }

        Volatile.Read(ref _current)?.Abort();
        _events.Writer.TryComplete();
        DiscardQueuedEvents();
    }

    private async Task DrainEventsAsync(bool calledFromHandler)
    {
        if (calledFromHandler)
        {
            // Called from an event handler: waiting for the dispatcher would wait for ourselves.
            _discardEvents = true;
            DiscardQueuedEvents();
            return;
        }

        var timeout = _options.DispatchDrainTimeout;
        using var delayCts = new CancellationTokenSource();
#pragma warning disable VSTHRD003 // The awaited task is owned by this class.
        var completed = await Task.WhenAny(_dispatcher, Task.Delay(timeout, delayCts.Token)).ConfigureAwait(false);
#pragma warning restore VSTHRD003
        await delayCts.CancelCompatAsync().ConfigureAwait(false);

        if (completed != _dispatcher)
        {
            _discardEvents = true;
            DiscardQueuedEvents();
            SafeLog.Try(() => _logger.DrainTimedOut(timeout));
        }
    }

    /// <summary>
    /// Releases queued events, so a stuck event handler doesn't keep them in memory.
    /// </summary>
    private void DiscardQueuedEvents()
    {
        while (_events.Reader.TryRead(out var json))
        {
            Interlocked.Add(ref _queuedChars, -json.Length);
        }
    }

    private async Task SuperviseAsync(CancellationToken stoppingToken)
    {
        while (!IsStopping)
        {
            TimeSpan? delay;
            try
            {
                delay = await RunAttemptAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                // Only reachable through bugs, the supervisor must never die while the session is running.
                _firstAttempt.TrySetResult(e);
                delay = _options.Reconnection ? _options.ReconnectionDelayMax : null;
            }

            if (delay is not { } wait || IsStopping)
            {
                break;
            }

            try
            {
                await Task.Delay(ReconnectBackoff.Clamp(wait), stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        _firstAttempt.TrySetResult(new OperationCanceledException("The connection was stopped."));
    }

    /// <summary>
    /// Runs one connection until it ends. Returns the delay before the next attempt, or null to stop.
    /// </summary>
    private async Task<TimeSpan?> RunAttemptAsync(CancellationToken stoppingToken)
    {
        TimeSpan? connectedAt = null;
        Exception failure;
        try
        {
            await RunConnectionAsync(
                    () =>
                    {
                        connectedAt = Clock.Elapsed;
                        _firstAttempt.TrySetResult(null);
                    },
                    stoppingToken
                )
                .ConfigureAwait(false);
            failure = new StreamlabsConnectionException("The connection was closed.");
        }
        catch (Exception) when (IsStopping)
        {
            return null;
        }
        catch (Exception e)
        {
            // Any exception means this connection attempt failed or the connection was lost: always reconnect.
            failure = e;
        }

        _firstAttempt.TrySetResult(failure);
        SafeLog.Try(() => LogFailure(failure, wasConnected: connectedAt is not null));

        if (!_options.Reconnection)
        {
            SafeLog.Try(() => _logger.ReconnectionDisabled());
            return null;
        }

        if (connectedAt is { } since && Clock.Elapsed - since >= _options.StableConnectionThreshold)
        {
            _attempt = 0;
        }

        var delay = ReconnectBackoff.Compute(
            _attempt,
            _options.ReconnectionDelay,
            _options.ReconnectionDelayMax,
            _random.NextDouble()
        );
        _attempt = Math.Min(_attempt + 1, MaxAttempt);
        var attempt = _attempt;
        SafeLog.Try(() => _logger.Reconnecting(delay, attempt));
        return delay;
    }

    private async Task RunConnectionAsync(Action onConnected, CancellationToken stoppingToken)
    {
        using var connection = await SocketIoConnection
            .OpenAsync(_endpoint, _options.ConnectionTimeout, _options.MaxMessageSize, _logger, stoppingToken)
            .ConfigureAwait(false);

        Volatile.Write(ref _current, connection);
        try
        {
            stoppingToken.ThrowIfCancellationRequested();

            // Before onConnected, which lets ConnectAsync return: IsConnected must be true by then.
            Volatile.Write(ref _connected, 1);
            onConnected();
            SafeLog.Try(() => _logger.Connected(connection.Handshake.SessionId));

            await connection.RunAsync(EnqueueEvent, stoppingToken).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _connected, 0);
            Interlocked.CompareExchange(ref _current, null, connection);
        }
    }

    private void EnqueueEvent(string json)
    {
        if (_discardEvents)
        {
            return;
        }

        if (Interlocked.Read(ref _queuedChars) + json.Length > _maxQueuedChars)
        {
            // The handlers are far behind and the queue holds a lot of data: drop the new event.
            CountDroppedEvent();
            return;
        }

        Interlocked.Add(ref _queuedChars, json.Length);
        if (!_events.Writer.TryWrite(json))
        {
            Interlocked.Add(ref _queuedChars, -json.Length);
        }
    }

    private void OnEventDropped(string json)
    {
        Interlocked.Add(ref _queuedChars, -json.Length);
        CountDroppedEvent();
    }

    private void CountDroppedEvent()
    {
        var dropped = Interlocked.Increment(ref _droppedEvents);
        if (dropped == 1 || dropped % 1000 == 0)
        {
            SafeLog.Try(() => _logger.EventsDropped(dropped, _options.EventQueueCapacity));
        }
    }

    private static void SetDispatchingSession(SocketIoSession? session) => t_dispatchingSession = session;

    private async Task DispatchLoopAsync()
    {
        var reader = _events.Reader;
        while (await reader.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false))
        {
            while (reader.TryRead(out var json))
            {
                Interlocked.Add(ref _queuedChars, -json.Length);
                if (_discardEvents)
                {
                    continue;
                }

                SetDispatchingSession(this);
                try
                {
                    _dispatch(json);
                }
                catch (Exception e)
                {
                    // A faulty event handler must not stop event delivery.
                    SafeLog.Try(() => _logger.HandlerFailed(e));
                }
                finally
                {
                    SetDispatchingSession(null);
                }
            }
        }
    }

    private void LogFailure(Exception failure, bool wasConnected)
    {
        var expected = failure is StreamlabsConnectionException or WebSocketException or TimeoutException;
        switch (wasConnected, expected)
        {
            case (true, true):
                _logger.Disconnected(failure.Message);
                break;
            case (true, false):
                _logger.DisconnectedUnexpectedly(failure);
                break;
            case (false, true):
                _logger.ConnectFailed(failure.Message);
                break;
            default:
                _logger.ConnectFailedUnexpectedly(failure);
                break;
        }
    }
}
