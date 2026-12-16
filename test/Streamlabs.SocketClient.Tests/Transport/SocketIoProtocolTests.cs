using AwesomeAssertions;
using Streamlabs.SocketClient.Transport;

namespace Streamlabs.SocketClient.Tests.Transport;

internal sealed class SocketIoProtocolTests
{
    [Test]
    [Arguments(
        "https://sockets.streamlabs.com",
        "wss://sockets.streamlabs.com/socket.io/?token=abc&EIO=3&transport=websocket"
    )]
    [Arguments("http://localhost:1234/", "ws://localhost:1234/socket.io/?token=abc&EIO=3&transport=websocket")]
    [Arguments("wss://example.com:8443", "wss://example.com:8443/socket.io/?token=abc&EIO=3&transport=websocket")]
    public async Task BuildEndpoint(string url, string expected)
    {
        SocketIoProtocol.BuildEndpoint(url, "abc").AbsoluteUri.Should().Be(expected);
        await Task.CompletedTask;
    }

    [Test]
    [Arguments("ftp://example.com")]
    [Arguments("not a url")]
    public async Task BuildEndpoint_rejects_invalid_urls(string url)
    {
        var act = () => SocketIoProtocol.BuildEndpoint(url, "abc");
        act.Should().Throw<ArgumentException>();
        await Task.CompletedTask;
    }

    [Test]
    public async Task Parses_event_and_preserves_raw_arguments()
    {
        var packet = SocketIoProtocol.Parse("""42["event",{"type":"follow","name":"ü"},  {"b":1}]""");

        packet.Kind.Should().Be(PacketKind.Event);
        packet.EventName.Should().Be("event");
        packet.Payload.Should().Be("""[{"type":"follow","name":"ü"},{"b":1}]""");
        packet.IsDefaultNamespace.Should().BeTrue();
        packet.AckId.Should().BeNull();
        await Task.CompletedTask;
    }

    [Test]
    public async Task Parses_event_with_namespace_and_ack_id()
    {
        var packet = SocketIoProtocol.Parse("""42/admin,17["event",1]""");

        packet.Kind.Should().Be(PacketKind.Event);
        packet.SocketNamespace.Should().Be("/admin");
        packet.AckId.Should().Be(17);
        packet.Payload.Should().Be("[1]");
        SocketIoProtocol.CreateAck(17).Should().Be("4317[]");
        await Task.CompletedTask;
    }

    [Test]
    [Arguments("0{}", PacketKind.Open)]
    [Arguments("1", PacketKind.Close)]
    [Arguments("2", PacketKind.Ping)]
    [Arguments("3", PacketKind.Pong)]
    [Arguments("6", PacketKind.Noop)]
    [Arguments("40", PacketKind.Connect)]
    [Arguments("41", PacketKind.Disconnect)]
    [Arguments("44\"nope\"", PacketKind.Error)]
    [Arguments("451-[\"event\",{\"_placeholder\":true,\"num\":0}]", PacketKind.Binary)]
    [Arguments("42not json", PacketKind.Unknown)]
    [Arguments("42[1]", PacketKind.Unknown)]
    [Arguments("", PacketKind.Unknown)]
    [Arguments("9", PacketKind.Unknown)]
    public async Task Parses_packet_kinds(string text, PacketKind expected)
    {
        SocketIoProtocol.Parse(text).Kind.Should().Be(expected);
        await Task.CompletedTask;
    }

    [Test]
    public async Task Parses_handshake()
    {
        var handshake = SocketIoProtocol.ParseHandshake(
            """{"sid":"abc","upgrades":[],"pingInterval":25000,"pingTimeout":60000}"""
        );

        handshake.SessionId.Should().Be("abc");
        handshake.PingInterval.Should().Be(TimeSpan.FromSeconds(25));
        handshake.PingTimeout.Should().Be(TimeSpan.FromSeconds(60));
        await Task.CompletedTask;
    }

    [Test]
    [Arguments("""{"pingInterval":null,"pingTimeout":"60000"}""")]
    [Arguments("""{"pingInterval":true}""")]
    [Arguments("{}")]
    [Arguments("""{"pingInterval":"NaN"}""")]
    public async Task Handshake_falls_back_to_defaults_for_invalid_values(string json)
    {
        var handshake = SocketIoProtocol.ParseHandshake(json);

        handshake.PingInterval.Should().Be(TimeSpan.FromSeconds(25));
        handshake.PingTimeout.Should().Be(TimeSpan.FromSeconds(20));
        await Task.CompletedTask;
    }

    [Test]
    public async Task Backoff_is_clamped_to_the_supported_range()
    {
        var delay = ReconnectBackoff.Compute(1000, TimeSpan.FromSeconds(1), TimeSpan.MaxValue, 0.99);

        delay.Should().Be(ReconnectBackoff.MaxDelay);
        ReconnectBackoff.Clamp(TimeSpan.MaxValue).Should().Be(ReconnectBackoff.MaxDelay);
        ReconnectBackoff.Clamp(TimeSpan.FromSeconds(-1)).Should().Be(TimeSpan.Zero);
        await Task.CompletedTask;
    }

    [Test]
    public async Task Handshake_clamps_nonsensical_values()
    {
        var handshake = SocketIoProtocol.ParseHandshake("""{"pingInterval":0,"pingTimeout":1e308}""");

        handshake.PingInterval.Should().BePositive();
        handshake.PingTimeout.Should().BeLessThanOrEqualTo(TimeSpan.FromMinutes(10));
        await Task.CompletedTask;
    }

    [Test]
    [Arguments(0, 0.5, 1000)]
    [Arguments(1, 0.5, 2000)]
    [Arguments(3, 0.5, 8000)]
    [Arguments(10, 0.5, 30000)]
    [Arguments(1000, 0.99, 30000)]
    [Arguments(0, 0.0, 500)]
    [Arguments(0, 0.99, 1490)]
    public async Task Backoff_grows_exponentially_and_is_capped(int attempt, double random, double expectedMs)
    {
        var delay = ReconnectBackoff.Compute(attempt, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30), random);

        delay.TotalMilliseconds.Should().BeApproximately(expectedMs, 0.001);
        await Task.CompletedTask;
    }
}
