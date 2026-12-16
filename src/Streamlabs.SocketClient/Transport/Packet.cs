namespace Streamlabs.SocketClient.Transport;

internal enum PacketKind
{
    Unknown,

    // Engine.IO packets
    Open,
    Close,
    Ping,
    Pong,
    Noop,

    // Socket.IO packets (wrapped in an Engine.IO "message" packet)
    Connect,
    Disconnect,
    Event,
    Ack,
    Error,
    Binary,
}

/// <summary>
/// A parsed Engine.IO / Socket.IO packet.
/// </summary>
internal sealed class Packet
{
    public Packet(
        PacketKind kind,
        string payload = "",
        string socketNamespace = SocketIoProtocol.DefaultNamespace,
        string? eventName = null,
        int? ackId = null
    )
    {
        Kind = kind;
        Payload = payload;
        SocketNamespace = socketNamespace;
        EventName = eventName;
        AckId = ackId;
    }

    public PacketKind Kind { get; }

    /// <summary>
    /// The packet data. For events, the JSON array of the event arguments (without the event name).
    /// </summary>
    public string Payload { get; }

    public string SocketNamespace { get; }

    public string? EventName { get; }

    public int? AckId { get; }

    public bool IsDefaultNamespace => SocketNamespace == SocketIoProtocol.DefaultNamespace;
}
