using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Streamlabs.SocketClient.Messages;

namespace Streamlabs.SocketClient.Tests.Transport;

public sealed class ReconnectTests : IAsyncDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private FakeSocketIoServer _server = null!;
    private StreamlabsClient _client = null!;
    private readonly Channel<string> _events = Channel.CreateUnbounded<string>();

    private static string FollowJson =>
        File.ReadAllText(Path.Combine("./MessageJson", "follow.json"), Encoding.UTF8).Trim();

    [Before(Test)]
    public async Task SetUp()
    {
        _server = await FakeSocketIoServer.StartAsync();
        _client = CreateClient();
    }

    public async ValueTask DisposeAsync()
    {
        await _client.DisconnectAsync();
        _client.Dispose();
        await _server.DisposeAsync();
    }

    private StreamlabsClient CreateClient(
        bool reconnection = true,
        Action<StreamlabsOptions>? configure = null,
        ILogger<StreamlabsClient>? logger = null
    )
    {
        var options = new StreamlabsOptions
        {
            Url = _server.Url,
            Token = "secret token/&=",
            Reconnection = reconnection,
            ReconnectionDelay = TimeSpan.FromMilliseconds(20),
            ReconnectionDelayMax = TimeSpan.FromMilliseconds(100),
            ConnectionTimeout = TimeSpan.FromSeconds(3),
        };
        configure?.Invoke(options);
        var client = new StreamlabsClient(logger ?? NullLogger<StreamlabsClient>.Instance, Options.Create(options));
        client.OnEventRaw += (_, json) => _events.Writer.TryWrite(json);
        return client;
    }

    private async Task<string> NextEventAsync()
    {
        using var cts = new CancellationTokenSource(Timeout);
        return await _events.Reader.ReadAsync(cts.Token);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > Timeout)
            {
                throw new TimeoutException("Condition was not met in time.");
            }

            await Task.Delay(10);
        }
    }

    private async Task AssertEventDeliveredAsync(FakeConnection connection)
    {
        await connection.SendEventAsync(FollowJson);
        var json = await NextEventAsync();
        json.Should().Contain("\"type\": \"follow\"");
    }

    [Test]
    public async Task Connects_with_expected_endpoint_and_dispatches_events()
    {
        FollowMessage? follow = null;
        _client.OnFollow += (_, message) => follow = message;

        await _client.ConnectAsync();
        var connection = await _server.NextConnectionAsync();

        _server
            .RequestPaths.Single()
            .Should()
            .Be("/socket.io/?token=secret%20token%2F%26%3D&EIO=3&transport=websocket");

        await connection.SendEventAsync(FollowJson);
        var raw = await NextEventAsync();

        raw.Should().StartWith("[").And.EndWith("]");
        raw.Should().Contain("\"event_id\": \"evt_abcdef1234567890abcdef1234567890\"");
        follow.Should().NotBeNull();
        follow!.Name.Should().Be("tester");
    }

    [Test]
    public async Task Sends_heartbeat_pings()
    {
        await _client.ConnectAsync();
        var connection = await _server.NextConnectionAsync();

        await WaitUntilAsync(() => connection.PingCount >= 3);

        _server.RequestCount.Should().Be(1, "a healthy connection must not be replaced");
        _client.IsConnected.Should().BeTrue();
    }

    [Test]
    public async Task Reconnects_after_server_closes_websocket()
    {
        await _client.ConnectAsync();
        var first = await _server.NextConnectionAsync();
        await first.CloseAsync();

        var second = await _server.NextConnectionAsync();
        await AssertEventDeliveredAsync(second);
    }

    [Test]
    public async Task Reconnects_after_connection_is_dropped()
    {
        await _client.ConnectAsync();
        var first = await _server.NextConnectionAsync();
        first.Abort();

        var second = await _server.NextConnectionAsync();
        await AssertEventDeliveredAsync(second);
    }

    [Test]
    [Arguments("41")]
    [Arguments("1")]
    [Arguments("44\"server error\"")]
    public async Task Reconnects_after_server_sends_disconnect_packet(string packet)
    {
        await _client.ConnectAsync();
        var first = await _server.NextConnectionAsync();
        await first.SendAsync(packet);

        var second = await _server.NextConnectionAsync();
        await AssertEventDeliveredAsync(second);
    }

    [Test]
    public async Task Reconnects_when_server_stops_answering_pings()
    {
        _server.Behavior = index => index == 0 ? ServerBehavior.Silent : ServerBehavior.Normal;
        _server.PingTimeout = TimeSpan.FromMilliseconds(300);

        await _client.ConnectAsync();
        var first = await _server.NextConnectionAsync();

        await first.Closed.WaitAsync(Timeout);
        var lifetime = first.Lifetime;
        var second = await _server.NextConnectionAsync();

        // The client gave up only after pingInterval (200ms) + pingTimeout (300ms) without a response,
        // so this is the heartbeat and not some other failure.
        first.PingCount.Should().BeGreaterThan(0);
        // Measured on the server, so a slow test thread can only make it longer, never shorter.
        lifetime.Should().BeGreaterThan(TimeSpan.FromMilliseconds(450));
        await AssertEventDeliveredAsync(second);
    }

    [Test]
    public async Task Retries_when_handshake_never_completes()
    {
        _server.Behavior = index => index == 0 ? ServerBehavior.NoHandshake : ServerBehavior.Normal;

        using var client = CreateClient(configure: o => o.ConnectionTimeout = TimeSpan.FromMilliseconds(500));
        await client.ConnectAsync();

        var stuck = await _server.NextConnectionAsync();
        await stuck.Closed.WaitAsync(Timeout);
        var second = await _server.NextConnectionAsync();
        await AssertEventDeliveredAsync(second);
        await client.DisconnectAsync();
    }

    [Test]
    public async Task Keeps_retrying_in_background_when_initial_connection_fails()
    {
        _server.Behavior = index => index < 5 ? ServerBehavior.RejectHttp : ServerBehavior.Normal;

        // Must not throw, reconnection is enabled.
        await _client.ConnectAsync();

        var connection = await _server.NextConnectionAsync();
        _server.RequestCount.Should().Be(6);
        await AssertEventDeliveredAsync(connection);
    }

    [Test]
    public async Task Retries_when_server_rejects_namespace()
    {
        _server.Behavior = index => index < 2 ? ServerBehavior.RejectNamespace : ServerBehavior.Normal;

        await _client.ConnectAsync();

        FakeConnection connection;
        do
        {
            connection = await _server.NextConnectionAsync();
        } while (connection.Behavior != ServerBehavior.Normal);

        connection.Index.Should().Be(2);

        await AssertEventDeliveredAsync(connection);
    }

    [Test]
    public async Task ConnectAsync_throws_when_reconnection_is_disabled()
    {
        _server.Behavior = _ => ServerBehavior.RejectHttp;
        using var client = CreateClient(reconnection: false);

        var act = client.ConnectAsync;

        await act.Should().ThrowAsync<StreamlabsConnectionException>();
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        _server.RequestCount.Should().Be(1);
    }

    [Test]
    public async Task ConnectAsync_can_be_retried_when_reconnection_is_disabled()
    {
        _server.Behavior = index => index == 0 ? ServerBehavior.RejectHttp : ServerBehavior.Normal;
        using var client = CreateClient(reconnection: false);

        await client.Invoking(c => c.ConnectAsync()).Should().ThrowAsync<StreamlabsConnectionException>();
        await client.ConnectAsync();

        var connection = await _server.NextConnectionAsync();
        await connection.SendEventAsync(FollowJson);
        (await NextEventAsync()).Should().Contain("follow");
        await client.DisconnectAsync();
    }

    [Test]
    public async Task Exception_in_event_handler_does_not_break_the_connection()
    {
        var calls = 0;
        var secondCall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _client.OnFollow += (_, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                throw new InvalidOperationException("handler bug");
            }

            secondCall.TrySetResult();
        };

        await _client.ConnectAsync();
        var connection = await _server.NextConnectionAsync();

        await AssertEventDeliveredAsync(connection);
        await AssertEventDeliveredAsync(connection);

        await secondCall.Task.WaitAsync(Timeout);
        Volatile.Read(ref calls).Should().Be(2);
        _server.RequestCount.Should().Be(1);
    }

    [Test]
    public async Task DisconnectAsync_closes_gracefully_and_stops_reconnecting()
    {
        await _client.ConnectAsync();
        var connection = await _server.NextConnectionAsync();

        await _client.DisconnectAsync();

        await connection.Closed.WaitAsync(Timeout);
        connection.Received.Should().Contain("41");
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        _server.RequestCount.Should().Be(1);
    }

    [Test]
    public async Task Can_connect_again_after_disconnect()
    {
        await _client.ConnectAsync();
        await _server.NextConnectionAsync();
        await _client.DisconnectAsync();

        await _client.ConnectAsync();
        var connection = await _server.NextConnectionAsync();
        await AssertEventDeliveredAsync(connection);
    }

    [Test]
    public async Task ConnectAsync_is_idempotent()
    {
        await _client.ConnectAsync();
        await _client.ConnectAsync();
        await _server.NextConnectionAsync();

        await Task.Delay(TimeSpan.FromMilliseconds(200));
        _server.RequestCount.Should().Be(1);
    }

    [Test]
    public async Task Survives_many_consecutive_disconnects()
    {
        await _client.ConnectAsync();
        for (var i = 0; i < 20; i++)
        {
            var connection = await _server.NextConnectionAsync();
            if (i % 2 == 0)
            {
                connection.Abort();
            }
            else
            {
                await connection.SendAsync("41");
            }
        }

        var last = await _server.NextConnectionAsync();
        await AssertEventDeliveredAsync(last);
    }

    [Test]
    public async Task Dispose_stops_reconnecting()
    {
        await _client.ConnectAsync();
        var connection = await _server.NextConnectionAsync();

        _client.Dispose();

        await connection.Closed.WaitAsync(Timeout);
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        _server.RequestCount.Should().Be(1);
        await _client.Invoking(c => c.ConnectAsync()).Should().ThrowAsync<ObjectDisposedException>();
    }

    [Test]
    public async Task IsConnected_reflects_the_connection_state()
    {
        _client.IsConnected.Should().BeFalse();

        await _client.ConnectAsync();
        _client.IsConnected.Should().BeTrue();

        var first = await _server.NextConnectionAsync();
        _server.Behavior = _ => ServerBehavior.RejectHttp;
        first.Abort();
        await WaitUntilAsync(() => !_client.IsConnected);

        _server.Behavior = _ => ServerBehavior.Normal;
        await WaitUntilAsync(() => _client.IsConnected);

        await _client.DisconnectAsync();
        _client.IsConnected.Should().BeFalse();
    }

    [Test]
    public async Task Dispose_during_pending_ConnectAsync_stops_the_session()
    {
        _server.Behavior = _ => ServerBehavior.NoHandshake;
        using var client = CreateClient(configure: o => o.ConnectionTimeout = TimeSpan.FromSeconds(2));

        var connect = client.ConnectAsync();
        var pending = await _server.NextConnectionAsync();
        client.Dispose();

        await client.Invoking(_ => connect).Should().ThrowAsync<ObjectDisposedException>();
        await pending.Closed.WaitAsync(Timeout);
        var requests = _server.RequestCount;
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        _server.RequestCount.Should().Be(requests, "a disposed client must not reconnect");
        client.IsConnected.Should().BeFalse();
    }

    [Test]
    public async Task Event_handler_can_disconnect_synchronously()
    {
        var handled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var once = 0;
        _client.OnFollow += (_, _) =>
        {
            if (Interlocked.Exchange(ref once, 1) == 0)
            {
                // Blocking on DisconnectAsync from a handler used to deadlock.
                _client.DisconnectAsync().GetAwaiter().GetResult();
                handled.TrySetResult();
            }
        };

        await _client.ConnectAsync();
        var connection = await _server.NextConnectionAsync();
        await connection.SendEventAsync(FollowJson);

        await handled.Task.WaitAsync(Timeout);
        await connection.Closed.WaitAsync(Timeout);
        _client.IsConnected.Should().BeFalse();

        // The client must still be usable.
        await _client.ConnectAsync().WaitAsync(Timeout);
        var second = await _server.NextConnectionAsync();
        await AssertEventDeliveredAsync(second);
    }

    [Test]
    public async Task DisconnectAsync_does_not_hang_on_a_blocking_handler()
    {
        using var gate = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = CreateClient(configure: o => o.DispatchDrainTimeout = TimeSpan.FromMilliseconds(200));
        client.OnFollow += (_, _) =>
        {
            entered.TrySetResult();
            gate.Wait(Timeout);
        };

        await client.ConnectAsync();
        var connection = await _server.NextConnectionAsync();
        await connection.SendEventAsync(FollowJson);
        await connection.SendEventAsync(FollowJson);
        await entered.Task.WaitAsync(Timeout);

        var stopwatch = Stopwatch.StartNew();
        await client.DisconnectAsync().WaitAsync(Timeout);
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
        gate.Set();
    }

    [Test]
    public async Task DisconnectAsync_during_backoff_stops_promptly()
    {
        _server.Behavior = _ => ServerBehavior.RejectHttp;
        using var client = CreateClient(configure: o =>
        {
            o.ReconnectionDelay = TimeSpan.FromSeconds(30);
            o.ReconnectionDelayMax = TimeSpan.FromSeconds(30);
        });

        await client.ConnectAsync();
        var stopwatch = Stopwatch.StartNew();
        await client.DisconnectAsync().WaitAsync(Timeout);

        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
        _server.RequestCount.Should().Be(1);
    }

    [Test]
    public async Task ConnectAsync_restarts_after_connection_loss_when_reconnection_is_disabled()
    {
        using var client = CreateClient(reconnection: false);
        await client.ConnectAsync();
        var first = await _server.NextConnectionAsync();

        first.Abort();
        await WaitUntilAsync(() => !client.IsConnected);
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        _server.RequestCount.Should().Be(1, "reconnection is disabled");

        await client.ConnectAsync();
        var second = await _server.NextConnectionAsync();
        await second.SendEventAsync(FollowJson);
        (await NextEventAsync()).Should().Contain("follow");
        await client.DisconnectAsync();
    }

    [Test]
    [Arguments(7)]
    [Arguments(4096)]
    public async Task Reassembles_fragmented_messages(int frameSize)
    {
        // Multibyte characters split across frames, and a message larger than the receive buffer.
        var payload = """[{"type":"custom","text":"tëst 😀 ü","padding":"PADDING"}]""".Replace(
            "PADDING",
            new string('x', 40_000)
        );

        await _client.ConnectAsync();
        var connection = await _server.NextConnectionAsync();
        await connection.SendFragmentedAsync($"42[\"event\",{payload[1..^1]}]", frameSize);

        (await NextEventAsync()).Should().Be(payload);
    }

    [Test]
    public async Task Acknowledges_events_that_request_an_ack()
    {
        await _client.ConnectAsync();
        var connection = await _server.NextConnectionAsync();

        await connection.SendEventAsync(FollowJson, ackId: 7);

        await NextEventAsync();
        await WaitUntilAsync(() => connection.Received.Contains("437[]"));
    }

    [Test]
    public async Task Survives_a_throwing_logger()
    {
        // Throws on every warning and error: connection loss, reconnect attempts and handler failures.
        using var client = CreateClient(logger: new ThrowingLogger<StreamlabsClient>(LogLevel.Warning));
        var calls = 0;
        client.OnFollow += (_, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                throw new InvalidOperationException("handler bug");
            }
        };

        await client.ConnectAsync();
        var first = await _server.NextConnectionAsync();
        await AssertEventDeliveredAsync(first);
        await first.SendAsync("41");

        var second = await _server.NextConnectionAsync();
        await AssertEventDeliveredAsync(second);
        await WaitUntilAsync(() => Volatile.Read(ref calls) == 2);
        await client.DisconnectAsync();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Backoff_resets_only_after_a_stable_connection(bool stable)
    {
        // Every connection is dropped right after the handshake. Without a reset, six attempts take at least
        // 0.5 * (100 + 200 + 400 + 800 + 1600 + 3200) ms = 3.15s. With a reset, at most 6 * 150ms = 0.9s.
        using var client = CreateClient(configure: o =>
        {
            o.ReconnectionDelay = TimeSpan.FromMilliseconds(100);
            o.ReconnectionDelayMax = TimeSpan.FromSeconds(10);
            o.StableConnectionThreshold = stable ? TimeSpan.Zero : TimeSpan.FromMinutes(1);
        });

        await client.ConnectAsync();
        var stopwatch = Stopwatch.StartNew();
        for (var i = 0; i < 6; i++)
        {
            var connection = await _server.NextConnectionAsync();
            await connection.CloseAsync();
        }

        await _server.NextConnectionAsync();
        var elapsed = stopwatch.Elapsed;
        await client.DisconnectAsync();

        if (stable)
        {
            elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2.5));
        }
        else
        {
            elapsed.Should().BeGreaterThan(TimeSpan.FromSeconds(2.5));
        }
    }

    [Test]
    [Arguments(nameof(StreamlabsOptions.ReconnectionDelayMax))]
    [Arguments(nameof(StreamlabsOptions.ConnectionTimeout))]
    [Arguments(nameof(StreamlabsOptions.DispatchDrainTimeout))]
    [Arguments(nameof(StreamlabsOptions.EventQueueCapacity))]
    [Arguments(nameof(StreamlabsOptions.EventQueueMaxBytes))]
    [Arguments(nameof(StreamlabsOptions.MaxMessageSize))]
    public async Task Rejects_out_of_range_options(string option)
    {
        using var client = CreateClient(configure: o =>
        {
            switch (option)
            {
                case nameof(StreamlabsOptions.ReconnectionDelayMax):
                    o.ReconnectionDelayMax = TimeSpan.FromDays(60);
                    break;
                case nameof(StreamlabsOptions.ConnectionTimeout):
                    o.ConnectionTimeout = TimeSpan.MaxValue;
                    break;
                case nameof(StreamlabsOptions.EventQueueCapacity):
                    o.EventQueueCapacity = 0;
                    break;
                case nameof(StreamlabsOptions.EventQueueMaxBytes):
                    o.EventQueueMaxBytes = -1;
                    break;
                case nameof(StreamlabsOptions.MaxMessageSize):
                    o.MaxMessageSize = 0;
                    break;
                default:
                    o.DispatchDrainTimeout = TimeSpan.Zero;
                    break;
            }
        });

        await client.Invoking(c => c.ConnectAsync()).Should().ThrowAsync<ArgumentException>();
        _server.RequestCount.Should().Be(0);
    }

    [Test]
    public async Task Survives_a_logger_that_throws_at_every_level()
    {
        // Debug logging happens on every ping, pong and event.
        using var client = CreateClient(logger: new ThrowingLogger<StreamlabsClient>(LogLevel.Trace));

        await client.ConnectAsync();
        var connection = await _server.NextConnectionAsync();
        await WaitUntilAsync(() => connection.PingCount >= 3);
        await AssertEventDeliveredAsync(connection);
        _server.RequestCount.Should().Be(1, "logging failures must not tear down the connection");

        await client.DisconnectAsync();
        await connection.Closed.WaitAsync(Timeout);
        connection.Received.Should().Contain("41");
    }

    [Test]
    public async Task DisconnectAsync_interrupts_a_pending_ConnectAsync()
    {
        _server.Behavior = _ => ServerBehavior.NoHandshake;
        using var client = CreateClient(configure: o => o.ConnectionTimeout = TimeSpan.FromSeconds(30));

        var connect = client.ConnectAsync();
        await _server.NextConnectionAsync();

        var stopwatch = Stopwatch.StartNew();
        await client.DisconnectAsync().WaitAsync(Timeout);
        await connect.WaitAsync(Timeout);

        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
        client.IsConnected.Should().BeFalse();
        var requests = _server.RequestCount;
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        _server.RequestCount.Should().Be(requests);
    }

    [Test]
    public async Task Dispose_during_backoff_stops_reconnecting()
    {
        _server.Behavior = _ => ServerBehavior.RejectHttp;
        using var client = CreateClient(configure: o =>
        {
            o.ReconnectionDelay = TimeSpan.FromMilliseconds(300);
            o.ReconnectionDelayMax = TimeSpan.FromMilliseconds(300);
        });

        await client.ConnectAsync();
        client.Dispose();

        await Task.Delay(TimeSpan.FromMilliseconds(800));
        _server.RequestCount.Should().Be(1);
    }

    [Test]
    public async Task DisconnectAsync_from_background_work_started_by_a_handler_still_delivers_queued_events()
    {
        var followCount = 0;
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var secondQueued = new ManualResetEventSlim();
        _client.OnFollow += (_, _) =>
        {
            if (Interlocked.Increment(ref followCount) != 1)
            {
                return;
            }

            // Background work inherits the handler's ExecutionContext. It is not re-entrant and must still drain.
            _ = Task.Run(async () =>
            {
                secondQueued.Wait(Timeout);
                await _client.DisconnectAsync();
                disconnected.TrySetResult();
            });

            // Keep the dispatcher busy until the second event is queued and the disconnect has started.
            secondQueued.Wait(Timeout);
            Thread.Sleep(200);
        };

        await _client.ConnectAsync();
        var connection = await _server.NextConnectionAsync();
        await connection.SendEventAsync(FollowJson);
        await NextEventAsync();
        await connection.SendEventAsync(FollowJson);
        await Task.Delay(100);
        secondQueued.Set();

        await disconnected.Task.WaitAsync(Timeout);
        Volatile.Read(ref followCount).Should().Be(2, "events received before DisconnectAsync must be delivered");
    }

    private static string NumberedEvent(int number, int padding = 0) =>
        $$"""[{"type":"custom","n":{{number}},"pad":"{{new string('x', padding)}}"}]""";

    /// <summary>
    /// Sends numbered events while the handler is blocked on the first one, then returns the numbers that were
    /// delivered once the handler is released. Waits for <paramref name="expectedCount"/> deliveries, then a bit
    /// longer to catch events that should have been dropped.
    /// </summary>
    private async Task<List<int>> DeliverWhileBlockedAsync(
        Action<StreamlabsOptions> configure,
        int count,
        int padding,
        int expectedCount
    )
    {
        using var gate = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivered = new List<int>();
        using var client = CreateClient(configure: configure);
        client.OnEventRaw += (_, json) =>
        {
            lock (delivered)
            {
                delivered.Add(System.Text.Json.JsonDocument.Parse(json).RootElement[0].GetProperty("n").GetInt32());
            }

            entered.TrySetResult();
            gate.Wait(Timeout);
        };

        await client.ConnectAsync();
        var connection = await _server.NextConnectionAsync();
        await connection.SendEventAsync(NumberedEvent(0, padding));
        await entered.Task.WaitAsync(Timeout);
        for (var i = 1; i < count; i++)
        {
            await connection.SendEventAsync(NumberedEvent(i, padding));
        }

        // Make sure everything arrived and was queued before releasing the handler.
        await connection.SendEventAsync(NumberedEvent(count, padding));
        await Task.Delay(300);
        gate.Set();
        await WaitUntilAsync(() =>
        {
            lock (delivered)
            {
                return delivered.Count >= expectedCount;
            }
        });
        await Task.Delay(300);
        await client.DisconnectAsync();

        lock (delivered)
        {
            return [.. delivered];
        }
    }

    [Test]
    public async Task Full_event_queue_drops_the_oldest_events()
    {
        var delivered = await DeliverWhileBlockedAsync(
            o => o.EventQueueCapacity = 2,
            count: 5,
            padding: 0,
            expectedCount: 3
        );

        // Event 0 was being handled; of 1..5 only the two newest fit into the queue.
        delivered.Should().Equal(0, 4, 5);
    }

    [Test]
    public async Task Event_queue_size_limit_drops_new_events()
    {
        // Each queued event is ~1000 chars (~2000 bytes), so only two fit into 4500 bytes.
        var delivered = await DeliverWhileBlockedAsync(
            o => o.EventQueueMaxBytes = 4500,
            count: 4,
            padding: 1000,
            expectedCount: 3
        );

        delivered.Should().Equal(0, 1, 2);
    }

    [Test]
    public async Task Oversized_message_reconnects()
    {
        using var client = CreateClient(configure: o => o.MaxMessageSize = 1000);
        await client.ConnectAsync();
        var first = await _server.NextConnectionAsync();

        await first.SendEventAsync(NumberedEvent(1, padding: 2000));

        await first.Closed.WaitAsync(Timeout);
        var second = await _server.NextConnectionAsync();
        await AssertEventDeliveredAsync(second);
        await client.DisconnectAsync();
    }
}
