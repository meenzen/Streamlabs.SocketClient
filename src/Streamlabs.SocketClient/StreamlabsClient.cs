using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Streamlabs.SocketClient.Events;
using Streamlabs.SocketClient.Events.Abstractions;
using Streamlabs.SocketClient.InternalExtensions;
using Streamlabs.SocketClient.Messages;
using Streamlabs.SocketClient.Transport;

namespace Streamlabs.SocketClient;

public sealed class StreamlabsClient : IStreamlabsClient
{
    private readonly ILogger<StreamlabsClient> _logger;
    private readonly IOptions<StreamlabsOptions> _options;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private SocketIoSession? _session;

    /// <summary>
    /// The session whose first connection attempt is in progress, so DisconnectAsync can interrupt it.
    /// </summary>
    private SocketIoSession? _starting;
    private volatile bool _disposed;

    public StreamlabsClient(ILogger<StreamlabsClient> logger, IOptions<StreamlabsOptions> options)
    {
        _logger = logger;
        _options = options;
    }

    /// <inheritdoc />
    public bool IsConnected => Volatile.Read(ref _session)?.IsConnected ?? false;

    public event EventHandler<string>? OnEventRaw;
    public event EventHandler<IStreamlabsEvent>? OnEvent;
    public event EventHandler<DonationMessage>? OnDonation;
    public event EventHandler<BitsMessage>? OnBits;
    public event EventHandler<DonationDeleteMessage>? OnDonationDelete;
    public event EventHandler<BitsAlertPlayingMessage>? OnBitsAlertPlaying;
    public event EventHandler<SubscriptionAlertPlayingMessage>? OnSubscriptionAlertPlaying;
    public event EventHandler<SubMysteryGiftAlertPlayingMessage>? OnSubMysteryGiftAlertPlaying;
    public event EventHandler<RaidAlertPlayingMessage>? OnRaidAlertPlaying;
    public event EventHandler<FollowAlertPlayingMessage>? OnFollowAlertPlaying;
    public event EventHandler<FollowMessage>? OnFollow;
    public event EventHandler<RaidMessage>? OnRaid;
    public event EventHandler<RollEndCreditsMessage>? OnRollEndCredits;
    public event EventHandler<StreamlabelsMessage>? OnStreamlabels;
    public event EventHandler<StreamlabelsUnderlyingMessage>? OnStreamlabelsUnderlying;
    public event EventHandler<SubMysteryGiftMessage>? OnSubMysteryGift;
    public event EventHandler<SubscriptionMessage>? OnSubscription;
    public event EventHandler<AlertPlayingMessage>? OnSubscriptionPlaying;
    public event EventHandler<MuteVolumeEvent>? OnMuteVolume;

    public void Dispatch(string json)
    {
        // Diagnostic logging must never prevent event delivery. Errors are still logged unguarded below.
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            SafeLog.Try(() => _logger.LogDebug("Streamlabs: Event received - {Payload}", json));
        }

        OnEventRaw?.Invoke(this, json);

        IReadOnlyCollection<IStreamlabsEvent> streamlabsEvents;
        try
        {
            streamlabsEvents = json.Deserialize();
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Streamlabs: {Message}", e.Message);
            _logger.LogError("Streamlabs: Error deserializing event - {Payload}", json);
            return;
        }

        if (streamlabsEvents.Count > 1 && _logger.IsEnabled(LogLevel.Warning))
        {
            SafeLog.Try(() =>
                _logger.LogWarning(
                    "Streamlabs: Multiple events received, normalizing - Count: {Count}",
                    streamlabsEvents.Count
                )
            );
        }

        foreach (var streamlabsEvent in streamlabsEvents)
        {
            Dispatch(streamlabsEvent);
        }
    }

    private void Dispatch(IStreamlabsEvent streamlabsEvent)
    {
        if (_logger.IsEnabled(LogLevel.Information))
        {
            string? eventId = (streamlabsEvent as IHasEventId)?.EventId;

            SafeLog.Try(() =>
                _logger.LogInformation(
                    "Streamlabs: Handling event - {{ Type: {Type}, EventId: {EventId} }}",
                    streamlabsEvent.GetType().Name,
                    eventId
                )
            );
        }

        OnEvent?.Invoke(this, streamlabsEvent);

        switch (streamlabsEvent)
        {
            case DonationEvent donationEvent:
                foreach (var message in donationEvent.Messages)
                {
                    OnDonation?.Invoke(this, message);
                }

                break;
            case BitsEvent bitsEvent:
                foreach (var message in bitsEvent.Messages)
                {
                    OnBits?.Invoke(this, message);
                }

                break;
            case RaidEvent raidEvent:
                foreach (var message in raidEvent.Messages)
                {
                    OnRaid?.Invoke(this, message);
                }

                break;
            case DonationDeleteEvent donationDeleteEvent:
                OnDonationDelete?.Invoke(this, donationDeleteEvent.Message);
                break;
            case FollowEvent followEvent:
                foreach (var message in followEvent.Messages)
                {
                    OnFollow?.Invoke(this, message);
                }

                break;
            case RollEndCreditsEvent rollEndCreditsEvent:
                OnRollEndCredits?.Invoke(this, rollEndCreditsEvent.Message);
                break;
            case StreamlabelsEvent streamlabelsEvent:
                OnStreamlabels?.Invoke(this, streamlabelsEvent.Message);
                break;
            case StreamlabelsUnderlyingEvent streamlabelsUnderlyingEvent:
                OnStreamlabelsUnderlying?.Invoke(this, streamlabelsUnderlyingEvent.Message);
                break;
            case MuteVolumeEvent muteVolumeEvent:
                OnMuteVolume?.Invoke(this, muteVolumeEvent);
                break;
            case SubMysteryGiftEvent subMysteryGiftEvent:
                foreach (var message in subMysteryGiftEvent.Messages)
                {
                    OnSubMysteryGift?.Invoke(this, message);
                }

                break;
            case SubscriptionEvent subscriptionEvent:
                foreach (var message in subscriptionEvent.Messages)
                {
                    OnSubscription?.Invoke(this, message);
                }

                break;
            case SubscriptionPlayingEvent subscriptionPlayingEvent:
                OnSubscriptionPlaying?.Invoke(this, subscriptionPlayingEvent.Message);
                break;
            case AlertPlayingEvent alertPlayingEvent:
                switch (alertPlayingEvent.Message)
                {
                    case BitsAlertPlayingMessage bitsAlert:
                        OnBitsAlertPlaying?.Invoke(this, bitsAlert);
                        break;
                    case SubscriptionAlertPlayingMessage subscriptionAlert:
                        OnSubscriptionAlertPlaying?.Invoke(this, subscriptionAlert);
                        break;
                    case SubMysteryGiftAlertPlayingMessage subMysteryGiftAlert:
                        OnSubMysteryGiftAlertPlaying?.Invoke(this, subMysteryGiftAlert);
                        break;
                    case RaidAlertPlayingMessage raidAlert:
                        OnRaidAlertPlaying?.Invoke(this, raidAlert);
                        break;
                    case FollowAlertPlayingMessage followAlert:
                        OnFollowAlertPlaying?.Invoke(this, followAlert);
                        break;
                    default:
                        _logger.LogError(
                            "Streamlabs: Unsupported AlertPlayingMessage type - {Type}",
                            alertPlayingEvent.Message.GetType().Name
                        );
                        break;
                }
                break;

            default:
                _logger.LogError("Streamlabs: Unsupported event type - {Type}", streamlabsEvent.GetType().Name);
                break;
        }
    }

    /// <summary>
    /// Stops the client immediately, without waiting for a graceful disconnect.
    /// Events that were not yet delivered to the event handlers are discarded.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        // Deliberately not taking the lifecycle lock: Dispose must not block. A ConnectAsync call that is in progress
        // observes _disposed once its session returns and throws an ObjectDisposedException.
        _disposed = true;
        Interlocked.Exchange(ref _session, null)?.Dispose();
    }

    /// <summary>
    /// Starts the connection and waits for the first connection attempt to complete.
    /// </summary>
    /// <remarks>
    /// If <see cref="StreamlabsOptions.Reconnection"/> is enabled (the default), this method does not throw when
    /// the first attempt fails: the client keeps reconnecting in the background until <see cref="DisconnectAsync"/>
    /// is called. Use <see cref="IsConnected"/> to check the connection state. If reconnection is disabled, a failed
    /// attempt throws a <see cref="StreamlabsConnectionException"/>.
    /// Calling this method while the client is already running has no effect.
    /// </remarks>
    public async Task ConnectAsync()
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();

            var existing = Volatile.Read(ref _session);
            if (existing is { IsRunning: true })
            {
                return;
            }

            if (existing is not null)
            {
                // The previous session gave up (reconnection disabled), replace it.
                try
                {
                    await existing.StopAsync().ConfigureAwait(false);
                }
                finally
                {
                    Interlocked.CompareExchange(ref _session, null, existing);
                }
            }

            var options = _options.Value;
            ValidateOptions(options);
            var endpoint = SocketIoProtocol.BuildEndpoint(options.Url, options.Token);

            if (_logger.IsEnabled(LogLevel.Information))
            {
                SafeLog.Try(() => _logger.LogInformation("Streamlabs: Connecting..."));
            }

            // Published before starting, so Dispose can stop a session whose first attempt is still running.
            var session = new SocketIoSession(endpoint, options, _logger, Dispatch);
            try
            {
                Volatile.Write(ref _session, session);
                Volatile.Write(ref _starting, session);
                await session.StartAsync().ConfigureAwait(false);
            }
            catch
            {
                session.Dispose();
                Interlocked.CompareExchange(ref _session, null, session);
                ThrowIfDisposed();
                throw;
            }
            finally
            {
                Interlocked.CompareExchange(ref _starting, null, session);
            }

            if (_disposed)
            {
                session.Dispose();
                ThrowIfDisposed();
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    /// <summary>
    /// Disconnects and stops reconnecting. Events that were already received are delivered before this returns,
    /// unless the event handlers take longer than <see cref="StreamlabsOptions.DispatchDrainTimeout"/>.
    /// </summary>
    /// <remarks>
    /// This can safely be called from an event handler, in which case the remaining events are discarded.
    /// </remarks>
    public async Task DisconnectAsync()
    {
        // A pending ConnectAsync holds the lock until its first attempt completes, which can take up to
        // ConnectionTimeout. Abort that attempt instead of waiting for it.
        Volatile.Read(ref _starting)?.Dispose();

        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var session = Volatile.Read(ref _session);
            if (session is null)
            {
                return;
            }

            if (_logger.IsEnabled(LogLevel.Information))
            {
                SafeLog.Try(() => _logger.LogInformation("Streamlabs: Disconnecting..."));
            }

            try
            {
                await session.StopAsync().ConfigureAwait(false);
            }
            finally
            {
                Interlocked.CompareExchange(ref _session, null, session);
            }

            if (_logger.IsEnabled(LogLevel.Information))
            {
                SafeLog.Try(() => _logger.LogInformation("Streamlabs: WebSocket disconnected"));
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private void ThrowIfDisposed()
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(StreamlabsClient));
        }
#endif
    }

    private static void ValidateOptions(StreamlabsOptions options)
    {
        if (options.ReconnectionDelay <= TimeSpan.Zero)
        {
            throw new ArgumentException("ReconnectionDelay must be positive.", nameof(options));
        }

        if (options.ReconnectionDelayMax < options.ReconnectionDelay)
        {
            throw new ArgumentException(
                "ReconnectionDelayMax must be greater than or equal to ReconnectionDelay.",
                nameof(options)
            );
        }

        if (options.ReconnectionDelayMax > ReconnectBackoff.MaxDelay)
        {
            throw new ArgumentException(
                $"ReconnectionDelayMax must not exceed {ReconnectBackoff.MaxDelay}.",
                nameof(options)
            );
        }

        ValidateTimeout(options.ConnectionTimeout, nameof(options.ConnectionTimeout));

        if (options.EventQueueCapacity <= 0)
        {
            throw new ArgumentException("EventQueueCapacity must be positive.", nameof(options));
        }

        if (options.EventQueueMaxBytes <= 0)
        {
            throw new ArgumentException("EventQueueMaxBytes must be positive.", nameof(options));
        }

        if (options.MaxMessageSize <= 0)
        {
            throw new ArgumentException("MaxMessageSize must be positive.", nameof(options));
        }
        ValidateTimeout(options.DispatchDrainTimeout, nameof(options.DispatchDrainTimeout));
    }

    private static void ValidateTimeout(TimeSpan value, string name)
    {
        if (value <= TimeSpan.Zero || value > ReconnectBackoff.MaxDelay)
        {
            throw new ArgumentException(
                $"{name} must be positive and must not exceed {ReconnectBackoff.MaxDelay}.",
                nameof(value)
            );
        }
    }
}
