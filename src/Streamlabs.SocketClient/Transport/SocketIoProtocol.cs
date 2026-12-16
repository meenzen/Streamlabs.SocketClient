using System.Globalization;
using System.Text;
using System.Text.Json;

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

internal sealed record Packet(
    PacketKind Kind,
    string Payload = "",
    string SocketNamespace = SocketIoProtocol.DefaultNamespace,
    string? EventName = null,
    int? AckId = null
)
{
    public bool IsDefaultNamespace => SocketNamespace == SocketIoProtocol.DefaultNamespace;
}

internal sealed record EngineIoHandshake(string SessionId, TimeSpan PingInterval, TimeSpan PingTimeout);

/// <summary>
/// Minimal implementation of the Engine.IO v3 / Socket.IO v2 wire protocol over a WebSocket transport,
/// which is what the Streamlabs socket API speaks.
/// </summary>
/// <remarks>
/// See https://github.com/socketio/engine.io-protocol/tree/v3 and https://github.com/socketio/socket.io-protocol/tree/v4
/// </remarks>
internal static class SocketIoProtocol
{
    public const string DefaultNamespace = "/";

    public const string PingPacket = "2";
    public const string PongPacket = "3";
    public const string DisconnectPacket = "41";

    private static readonly TimeSpan MinHeartbeat = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan MaxHeartbeat = TimeSpan.FromMinutes(10);

    public static Uri BuildEndpoint(string url, string token)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            throw new ArgumentException($"'{url}' is not a valid absolute URL.", nameof(url));
        }

        var scheme = uri.Scheme.ToLowerInvariant() switch
        {
            "https" or "wss" => "wss",
            "http" or "ws" => "ws",
            _ => throw new ArgumentException($"Unsupported URL scheme '{uri.Scheme}'.", nameof(url)),
        };

        var builder = new UriBuilder(uri)
        {
            Scheme = scheme,
            Port = uri.IsDefaultPort ? -1 : uri.Port,
            Path = "/socket.io/",
            Query = $"token={Uri.EscapeDataString(token)}&EIO=3&transport=websocket",
            Fragment = string.Empty,
        };

        return builder.Uri;
    }

    public static Packet Parse(string text)
    {
        if (text.Length == 0)
        {
            return new Packet(PacketKind.Unknown);
        }

        return text[0] switch
        {
            '0' => new Packet(PacketKind.Open, text.Substring(1)),
            '1' => new Packet(PacketKind.Close, text.Substring(1)),
            '2' => new Packet(PacketKind.Ping, text.Substring(1)),
            '3' => new Packet(PacketKind.Pong, text.Substring(1)),
            '4' => ParseSocketIoPacket(text),
            '6' => new Packet(PacketKind.Noop),
            _ => new Packet(PacketKind.Unknown, text),
        };
    }

    public static EngineIoHandshake ParseHandshake(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException("Engine.IO handshake is not a JSON object.");
        }

        var sessionId =
            root.TryGetProperty("sid", out var sid) && sid.ValueKind == JsonValueKind.String
                ? sid.GetString() ?? string.Empty
                : string.Empty;

        return new EngineIoHandshake(
            sessionId,
            ReadMilliseconds(root, "pingInterval", TimeSpan.FromSeconds(25)),
            ReadMilliseconds(root, "pingTimeout", TimeSpan.FromSeconds(20))
        );
    }

    public static string CreateAck(int ackId) => "43" + ackId.ToString(CultureInfo.InvariantCulture) + "[]";

    private static TimeSpan ReadMilliseconds(JsonElement root, string name, TimeSpan fallback)
    {
        if (
            !root.TryGetProperty(name, out var value)
            || value.ValueKind != JsonValueKind.Number
            || !value.TryGetDouble(out var milliseconds)
        )
        {
            return fallback;
        }

        // Clamp before converting, TimeSpan.FromMilliseconds throws for huge values.
        if (double.IsNaN(milliseconds) || milliseconds < MinHeartbeat.TotalMilliseconds)
        {
            return MinHeartbeat;
        }

        return milliseconds > MaxHeartbeat.TotalMilliseconds ? MaxHeartbeat : TimeSpan.FromMilliseconds(milliseconds);
    }

    private static Packet ParseSocketIoPacket(string text)
    {
        if (text.Length < 2)
        {
            return new Packet(PacketKind.Unknown, text);
        }

        var index = 2;

        // Binary packets have an attachment count prefix ("<count>-"), we don't support them.
        if (text[1] is '5' or '6')
        {
            return new Packet(PacketKind.Binary, text);
        }

        var ns = DefaultNamespace;
        if (index < text.Length && text[index] == '/')
        {
            var comma = text.IndexOf(',', index);
            var end = comma < 0 ? text.Length : comma;
            ns = text.Substring(index, end - index);
            index = comma < 0 ? text.Length : comma + 1;
        }

        int? ackId = null;
        var idStart = index;
        while (index < text.Length && text[index] is >= '0' and <= '9')
        {
            index++;
        }

        if (
            index > idStart
            && int.TryParse(
                text.Substring(idStart, index - idStart),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var id
            )
        )
        {
            ackId = id;
        }

        var data = text.Substring(index);

        return text[1] switch
        {
            '0' => new Packet(PacketKind.Connect, data, ns),
            '1' => new Packet(PacketKind.Disconnect, data, ns),
            '2' => ParseEvent(text, data, ns, ackId),
            '3' => new Packet(PacketKind.Ack, data, ns, AckId: ackId),
            '4' => new Packet(PacketKind.Error, data, ns),
            _ => new Packet(PacketKind.Unknown, text, ns),
        };
    }

    private static Packet ParseEvent(string text, string data, string ns, int? ackId)
    {
        try
        {
            using var document = JsonDocument.Parse(data);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0)
            {
                return new Packet(PacketKind.Unknown, text, ns);
            }

            string? eventName = null;
            var args = new StringBuilder("[");
            var first = true;
            foreach (var element in root.EnumerateArray())
            {
                if (eventName is null)
                {
                    if (element.ValueKind != JsonValueKind.String)
                    {
                        return new Packet(PacketKind.Unknown, text, ns);
                    }

                    eventName = element.GetString() ?? string.Empty;
                    continue;
                }

                if (!first)
                {
                    args.Append(',');
                }

                // Preserve the payload exactly as it was sent by the server.
                args.Append(element.GetRawText());
                first = false;
            }

            args.Append(']');
            return new Packet(PacketKind.Event, args.ToString(), ns, eventName, ackId);
        }
        catch (JsonException)
        {
            return new Packet(PacketKind.Unknown, text, ns);
        }
    }
}
