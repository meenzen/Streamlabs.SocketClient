[![GitHub](https://img.shields.io/github/license/meenzen/Streamlabs.SocketClient.svg)](https://github.com/meenzen/Streamlabs.SocketClient/blob/main/LICENSE)
[![codecov](https://codecov.io/gh/meenzen/Streamlabs.SocketClient/graph/badge.svg?token=OCF8O5TR2I)](https://codecov.io/gh/meenzen/Streamlabs.SocketClient)
[![NuGet](https://img.shields.io/nuget/v/Streamlabs.SocketClient.svg)](https://www.nuget.org/packages/Streamlabs.SocketClient)
[![NuGet](https://img.shields.io/nuget/dt/Streamlabs.SocketClient.svg)](https://www.nuget.org/packages/Streamlabs.SocketClient)
[![FOSSA Status](https://app.fossa.com/api/projects/git%2Bgithub.com%2Fmeenzen%2FStreamlabs.SocketClient.svg?type=shield)](https://app.fossa.com/projects/git%2Bgithub.com%2Fmeenzen%2FStreamlabs.SocketClient?ref=badge_shield)

# Streamlabs.SocketClient

Unofficial C# client library for the Streamlabs socket API. Allows you to receive events from Streamlabs in real-time.

## Installation

```bash
dotnet add package Streamlabs.SocketClient
```

If you use Dependency Injection, you can use the [Streamlabs.SocketClient.Extensions](https://www.nuget.org/packages/Streamlabs.SocketClient.Extensions) package for easier setup.

```bash
dotnet add package Streamlabs.SocketClient.Extensions
```

```csharp
// provide the token directly
builder.Services.AddStreamlabsClient(options => options.Token = "store your token somewhere safe");

// or use a configuration section
builder.Services.AddStreamlabsClient(configuration.GetSection("Streamlabs"));

// automatically connect and disconnect the client
builder.Services.AddHostedService<StreamlabsStartStopWorker>();

// get the client via DI and use it
var client = serviceProvider.GetRequiredService<IStreamlabsClient>();
client.OnDonation += (sender, message) => Console.WriteLine($"Donation Received: {message.FormattedAmount}");
```

## Usage

First, you'll need to grab your `Socket API Token` from the [Streamlabs Dashboard](https://streamlabs.com/dashboard/settings/api-settings).

Open the Dashboard, then navigate to `Avatar Menu` → `Account Settings` → `API Settings` → `API Tokens`.
You will find the token in the field `Your Socket API Token`.

Now you're ready to set up the client. These examples show how to set up the client and listen for events:

- [Basic Example](https://github.com/meenzen/Streamlabs.SocketClient/tree/main/src/Streamlabs.SocketClient.Example/Program.cs)
- [Advanced Example (Worker Service with DI)](https://github.com/meenzen/Streamlabs.SocketClient/tree/main/src/Streamlabs.SocketClient.AdvancedExample)

## Connection Handling

The client implements the Socket.IO protocol used by Streamlabs itself and has no third-party dependencies.
It is built for long-running services:

- Lost connections are re-established automatically, with exponential backoff (1s doubling up to 30s, with jitter).
  The client keeps retrying until you call `DisconnectAsync`.
- Heartbeats detect dead ("half-open") connections, which would otherwise never report an error.
- Connection attempts, handshakes and sends are bounded by `ConnectionTimeout`.
- Event handlers run on a dedicated queue: a slow or throwing handler won't block or break the connection.
  If handlers fall too far behind (`EventQueueCapacity` / `EventQueueMaxBytes`), events are dropped with a warning
  instead of growing memory without bounds.

`ConnectAsync` waits for the first connection attempt. If that attempt fails and reconnection is enabled, it does not
throw: the client keeps trying in the background. With `Reconnection = false` it throws a `StreamlabsConnectionException`.
Use `IsConnected` to check whether the client is connected right now, for example in a health check.

`DisconnectAsync` delivers events that were already received before it returns, waiting at most `DispatchDrainTimeout`.
It is safe to call from an event handler. `Dispose` stops immediately and discards undelivered events.

| Option                 | Default                          | Description                                          |
|------------------------|----------------------------------|------------------------------------------------------|
| `Token`                |                                  | Your Socket API token.                               |
| `Url`                  | `https://sockets.streamlabs.com` | The Streamlabs socket API URL.                       |
| `Reconnection`         | `true`                           | Reconnect automatically after failures.              |
| `ReconnectionDelay`    | `00:00:01`                       | Initial delay between attempts, doubles per failure. |
| `ReconnectionDelayMax` | `00:00:30`                       | Maximum delay between attempts.                      |
| `ConnectionTimeout`    | `00:00:20`                       | Timeout for connecting and sending.                  |
| `DispatchDrainTimeout` | `00:00:05`                       | How long `DisconnectAsync` waits for event handlers. |
| `EventQueueCapacity`   | `10000`                          | Max queued events; the oldest are dropped beyond it. |
| `EventQueueMaxBytes`   | `67108864` (64 MB)               | Max size of queued events; new ones are dropped.     |
| `MaxMessageSize`       | `16777216` (16 MB)               | Max size of a single message from the server.        |

## Contributing

Pull requests are welcome. Please use [Conventional Commits](https://www.conventionalcommits.org/) to keep
commit messages consistent.

When reporting bugs, please include the raw JSON payload of the event that caused the issue. You can find it attached to
the error message or by enabling debug logging and looking for `Streamlabs: Event received - [json]`.
Alternatively, you can use the [Event Capture](https://github.com/meenzen/Streamlabs.SocketClient/tree/main/src/Streamlabs.EventCapture)
tool to capture events and save them to a file.

## Acknowledgements

- [Streamlabs API Documentation](https://dev.streamlabs.com/docs/socket-api)
- [SocketIOClient](https://github.com/doghappy/socket.io-client-csharp) by [@doghappy](https://github.com/doghappy) was used by earlier versions of this library.
- [Streamlabs-Events-Receiver](https://github.com/ocgineer/Streamlabs-Events-Receiver) by [@ocgineer](https://github.com/ocgineer) is a similar project that served as inspiration for this one.

## License

Distributed under the [MIT License](https://choosealicense.com/licenses/mit/). See `LICENSE` for more information.


[![FOSSA Status](https://app.fossa.com/api/projects/git%2Bgithub.com%2Fmeenzen%2FStreamlabs.SocketClient.svg?type=large)](https://app.fossa.com/projects/git%2Bgithub.com%2Fmeenzen%2FStreamlabs.SocketClient?ref=badge_large)
