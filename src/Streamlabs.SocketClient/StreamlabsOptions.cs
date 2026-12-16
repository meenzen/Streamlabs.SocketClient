namespace Streamlabs.SocketClient;

public sealed class StreamlabsOptions
{
    /// <summary>
    /// The base URL of the Streamlabs socket API.
    /// </summary>
    public string Url { get; set; } = "https://sockets.streamlabs.com";

    /// <summary>
    /// Your Streamlabs socket API token.
    /// </summary>
    public string Token { get; set; } = string.Empty;

    /// <summary>
    /// Whether the client automatically reconnects after the connection is lost or an attempt fails.
    /// When enabled, the client retries forever until it is disconnected.
    /// </summary>
    public bool Reconnection { get; set; } = true;

    /// <summary>
    /// The delay before the first reconnection attempt. It doubles after each consecutive failure,
    /// up to <see cref="ReconnectionDelayMax"/>. A random jitter of +/- 50% is applied.
    /// </summary>
    public TimeSpan ReconnectionDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The maximum delay between reconnection attempts.
    /// </summary>
    public TimeSpan ReconnectionDelayMax { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The maximum time a single connection attempt (including the handshake) may take, and the maximum time
    /// sending a packet may take before the connection is considered broken.
    /// </summary>
    public TimeSpan ConnectionTimeout { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// How long <see cref="IStreamlabsClient.DisconnectAsync"/> waits for event handlers to process events
    /// that were already received. Remaining events are discarded afterwards.
    /// </summary>
    public TimeSpan DispatchDrainTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// A connection has to stay up at least this long for the reconnection backoff to reset. This prevents
    /// hammering the server when it accepts connections but drops them right away.
    /// </summary>
    /// <summary>
    /// The maximum number of received events waiting for the event handlers. When the handlers fall further behind,
    /// the oldest events are dropped (with a warning) instead of growing memory without bounds.
    /// </summary>
    public int EventQueueCapacity { get; set; } = 10_000;

    /// <summary>
    /// The maximum total in-memory size of events waiting for the event handlers, in bytes. When exceeded, newly
    /// received events are dropped (with a warning). Complements <see cref="EventQueueCapacity"/>, since a single
    /// event can be large.
    /// </summary>
    public long EventQueueMaxBytes { get; set; } = 64L * 1024 * 1024;

    /// <summary>
    /// The maximum size of a single message received from the server, in bytes. A larger message is treated as a
    /// protocol error and the connection is re-established.
    /// </summary>
    public int MaxMessageSize { get; set; } = 16 * 1024 * 1024;

    internal TimeSpan StableConnectionThreshold { get; set; } = TimeSpan.FromMinutes(1);
}
