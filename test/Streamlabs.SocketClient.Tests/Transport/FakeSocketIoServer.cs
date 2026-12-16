using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Streamlabs.SocketClient.Tests.Transport;

/// <summary>
/// A minimal Engine.IO v3 / Socket.IO v2 server, used to simulate the Streamlabs socket API and its failure modes.
/// </summary>
public sealed class FakeSocketIoServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly Channel<FakeConnection> _connections = Channel.CreateUnbounded<FakeConnection>();
    private int _requestCount;

    private FakeSocketIoServer(WebApplication app)
    {
        _app = app;
    }

    public string Url { get; private set; } = string.Empty;

    public int RequestCount => Volatile.Read(ref _requestCount);

    public ConcurrentQueue<string> RequestPaths { get; } = new();

    /// <summary>
    /// Decides how to handle a request, based on its zero based index.
    /// </summary>
    public Func<int, ServerBehavior> Behavior { get; set; } = _ => ServerBehavior.Normal;

    public TimeSpan PingInterval { get; set; } = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Generous by default, so a loaded machine doesn't cause unintended reconnects. Heartbeat tests lower it.
    /// </summary>
    public TimeSpan PingTimeout { get; set; } = TimeSpan.FromSeconds(5);

    public static async Task<FakeSocketIoServer> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        var server = new FakeSocketIoServer(app);

        app.UseWebSockets();
        app.Run(server.HandleAsync);
        await app.StartAsync();

        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
        server.Url = address.First();
        return server;
    }

    public async Task<FakeConnection> NextConnectionAsync(TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));
        return await _connections.Reader.ReadAsync(cts.Token);
    }

    public bool TryGetConnection(out FakeConnection? connection) => _connections.Reader.TryRead(out connection);

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    private async Task HandleAsync(HttpContext context)
    {
        var index = Interlocked.Increment(ref _requestCount) - 1;
        RequestPaths.Enqueue(context.Request.Path + context.Request.QueryString);
        var behavior = Behavior(index);

        if (behavior == ServerBehavior.RejectHttp || !context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        var connection = new FakeConnection(socket, behavior, index);

        if (behavior != ServerBehavior.NoHandshake)
        {
            var handshake =
                $$"""0{"sid":"sid-{{index}}","upgrades":[],"pingInterval":{{(int)PingInterval.TotalMilliseconds}},"pingTimeout":{{(int)PingTimeout.TotalMilliseconds}}}""";
            await connection.SendAsync(handshake);
            await connection.SendAsync(behavior == ServerBehavior.RejectNamespace ? "44\"Unauthorized\"" : "40");
        }

        _connections.Writer.TryWrite(connection);
        await connection.RunAsync(context.RequestAborted);
    }
}

public enum ServerBehavior
{
    Normal,
    RejectHttp,
    NoHandshake,
    RejectNamespace,

    /// <summary>
    /// Accepts the connection but never answers pings, simulating a half-open connection.
    /// </summary>
    Silent,
}

public sealed class FakeConnection(WebSocket socket, ServerBehavior behavior, int index)
{
    public ServerBehavior Behavior => behavior;

    public int Index => index;

    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _abort = new();
    private readonly System.Diagnostics.Stopwatch _age = System.Diagnostics.Stopwatch.StartNew();
    private int _pingCount;

    /// <summary>
    /// How long the connection was open, measured on the server from accepting the WebSocket.
    /// </summary>
    public TimeSpan? Lifetime { get; private set; }

    public int PingCount => Volatile.Read(ref _pingCount);

    public ConcurrentQueue<string> Received { get; } = new();

    public Task Closed => _closed.Task;

    public async Task SendAsync(string text)
    {
        await _sendLock.WaitAsync();
        try
        {
            await socket.SendAsync(
                Encoding.UTF8.GetBytes(text),
                WebSocketMessageType.Text,
                true,
                CancellationToken.None
            );
        }
        catch (Exception e) when (e is WebSocketException or ObjectDisposedException && _closed.Task.IsCompleted)
        {
            // The client can receive the message, react to it and close the connection before this send completes,
            // for example when an event handler disconnects. The message was delivered, so this is not a failure.
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public Task SendEventAsync(string argsJson, int? ackId = null) =>
        SendAsync($"42{ackId}[\"event\",{argsJson.Trim()[1..^1]}]");

    /// <summary>
    /// Sends a text message split into WebSocket frames of the given size, possibly splitting multibyte characters.
    /// </summary>
    public async Task SendFragmentedAsync(string text, int frameSize)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        await _sendLock.WaitAsync();
        try
        {
            for (var offset = 0; offset < bytes.Length; offset += frameSize)
            {
                var count = Math.Min(frameSize, bytes.Length - offset);
                var last = offset + count >= bytes.Length;
                await socket.SendAsync(
                    bytes.AsMemory(offset, count),
                    WebSocketMessageType.Text,
                    last,
                    CancellationToken.None
                );
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async Task CloseAsync()
    {
        await _sendLock.WaitAsync();
        try
        {
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>
    /// Drops the TCP connection without a close handshake.
    /// </summary>
    public void Abort() => _abort.Cancel();

    internal async Task RunAsync(CancellationToken requestAborted)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, _abort.Token);
        var buffer = new byte[64 * 1024];
        try
        {
            while (true)
            {
                var result = await socket.ReceiveAsync(buffer, linked.Token);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                var text = Encoding.UTF8.GetString(buffer, 0, result.Count);
                Received.Enqueue(text);

                if (text == "2")
                {
                    Interlocked.Increment(ref _pingCount);
                    if (behavior != ServerBehavior.Silent)
                    {
                        await SendAsync("3");
                    }
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException)
        {
            socket.Abort();
        }
        finally
        {
            Lifetime = _age.Elapsed;
            _closed.TrySetResult();
        }
    }
}
