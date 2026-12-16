using Microsoft.Extensions.Logging;

namespace Streamlabs.SocketClient.Transport;

internal static partial class TransportLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Streamlabs: WebSocket connected - {{ Sid: {Sid} }}")]
    public static partial void Connected(this ILogger logger, string sid);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Streamlabs: WebSocket disconnected - {Reason}")]
    public static partial void Disconnected(this ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Streamlabs: WebSocket disconnected unexpectedly")]
    public static partial void DisconnectedUnexpectedly(this ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Streamlabs: Connection attempt failed - {Reason}")]
    public static partial void ConnectFailed(this ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Streamlabs: Connection attempt failed unexpectedly")]
    public static partial void ConnectFailedUnexpectedly(this ILogger logger, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Streamlabs: Initial connection failed, retrying in the background"
    )]
    public static partial void InitialConnectFailed(this ILogger logger);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Streamlabs: Trying to reconnect in {Delay} - {{ Attempt: {Attempt} }}"
    )]
    public static partial void Reconnecting(this ILogger logger, TimeSpan delay, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Streamlabs: Reconnection is disabled, giving up")]
    public static partial void ReconnectionDisabled(this ILogger logger);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Streamlabs: ping")]
    public static partial void Ping(this ILogger logger);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Streamlabs: pong - {Time}ms")]
    public static partial void Pong(this ILogger logger, double time);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Streamlabs: Ignoring packet - {{ Kind: {Kind} }}")]
    public static partial void IgnoringPacket(this ILogger logger, PacketKind kind);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Streamlabs: Ignoring event - {{ Name: {Name} }}")]
    public static partial void IgnoringEvent(this ILogger logger, string? name);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Streamlabs: Graceful close failed")]
    public static partial void GracefulCloseFailed(this ILogger logger, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Streamlabs: Event handlers did not finish within {Timeout}, remaining events are discarded"
    )]
    public static partial void DrainTimedOut(this ILogger logger, TimeSpan timeout);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Streamlabs: Event handlers can't keep up, dropped the oldest events - {{ Dropped: {Dropped}, Capacity: {Capacity} }}"
    )]
    public static partial void EventsDropped(this ILogger logger, long dropped, int capacity);

    [LoggerMessage(Level = LogLevel.Error, Message = "Streamlabs: Unhandled exception in event handler")]
    public static partial void HandlerFailed(this ILogger logger, Exception exception);
}
