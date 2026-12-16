namespace Streamlabs.SocketClient.Transport;

internal sealed record EngineIoHandshake(string SessionId, TimeSpan PingInterval, TimeSpan PingTimeout);
