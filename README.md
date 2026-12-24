# Shiny.UniversalHubs

**SignalR-style hubs between nearby devices, over any transport.** Write a hub once and serve it over Bluetooth LE,
HTTP (Wi-Fi, LAN or the internet through a tunnel), Apple's MultipeerConnectivity and Google's Nearby Connections at the
same time - or over a transport of your own. Every client shares the same hub, groups and pushes, whichever way it
connected: players on a plane connect over BLE or Nearby, at home over Wi-Fi.

- A contract interface, a source-generated client proxy, typed host-to-client pushes, groups, streaming.
- Client calls: the host asks one client and awaits its answer (`bool ok = await Clients.Caller.Confirm("Resign?")`).
- Users: reach every connection of a signed-in user (`Clients.User(id)`), on every transport.
- HTTP over WebSockets, or without them (Server-Sent Events down, POSTs up) for proxies that block upgrades - with
  automatic fallback.
- Each hub picks its transports, its own serializer, and (over BLE) its own GATT service.
- Clients find hosts over every transport in one list and connect over the first that works, in an order you choose.
- Resume after a dropped link, and files and live audio/video (`HubFile`, `HubMedia`) beside the calls on every transport.
- Hubs defined while the app runs (dynamic hubs).
- A mesh: every device hosts and joins at once, and signed messages hop device to device - broadcasts that catch up after
  a split, and encrypted calls to one device with answers, files and media.
- Real-time games: a hub that is a match, with ticks, players, join codes, the host's clock on every client, and no locks.
- The contract exported as one self-contained file for clients that can't share an assembly.
- AOT and trim safe - no reflection.

## Packages

Every package targets .NET 11 (`net11.0`), with platform builds where they need one.

| Package | NuGet | Platforms | What it is |
|---|---|---|---|
| `Shiny.UniversalHubs` | [![NuGet](https://img.shields.io/nuget/v/Shiny.UniversalHubs.svg)](https://www.nuget.org/packages/Shiny.UniversalHubs) | .NET | Hubs, the host (`AddUniversalServer`, `IUniversalHubHost`, `IHubContext<THub>`), the client (`AddUniversalHubClient`, `IUniversalHubClient<T>`), the transport seams (`IHubTransport`, `IHubClientTransport`), the wire protocols and the source generator. |
| `Shiny.UniversalHubs.BluetoothLE` | [![NuGet](https://img.shields.io/nuget/v/Shiny.UniversalHubs.BluetoothLE.svg)](https://www.nuget.org/packages/Shiny.UniversalHubs.BluetoothLE) | .NET, Android, iOS, Mac Catalyst | Hubs as GATT characteristics, files and media channels over L2CAP: `UseBluetoothLE(...)`. Registers the platform BLE stacks. |
| `Shiny.UniversalHubs.Http` | [![NuGet](https://img.shields.io/nuget/v/Shiny.UniversalHubs.Http.svg)](https://www.nuget.org/packages/Shiny.UniversalHubs.Http) | .NET, Android, iOS, Mac Catalyst | Hubs on [Shiny.Net.HttpServer](https://github.com/shinyorg/httpserver), found over mDNS, reachable through tunnels: a WebSocket per connection (`UseHttp(...)`), or Server-Sent Events + POSTs where WebSockets are blocked (`UseHttpSse(...)`). Replaces the HttpServer Switchboard. |
| `Shiny.UniversalHubs.AspNetCore` | [![NuGet](https://img.shields.io/nuget/v/Shiny.UniversalHubs.AspNetCore.svg)](https://www.nuget.org/packages/Shiny.UniversalHubs.AspNetCore) | .NET (ASP.NET Core) | Hubs as ASP.NET Core endpoints (`UseAspNetCore()`, `app.MapUniversalHubs()`), behind its authentication, authorization and middleware. The same wire as `Shiny.UniversalHubs.Http`, so its clients connect unchanged. |
| `Shiny.UniversalHubs.Multipeer` | [![NuGet](https://img.shields.io/nuget/v/Shiny.UniversalHubs.Multipeer.svg)](https://www.nuget.org/packages/Shiny.UniversalHubs.Multipeer) | iOS, Mac Catalyst, macOS | Apple devices with no shared network, over MultipeerConnectivity: `UseMultipeer(...)`. |
| `Shiny.UniversalHubs.Nearby` | [![NuGet](https://img.shields.io/nuget/v/Shiny.UniversalHubs.Nearby.svg)](https://www.nuget.org/packages/Shiny.UniversalHubs.Nearby) | Android, iOS, macOS | Android, iPhones and Macs with no shared network, over Google's Nearby Connections: `UseNearby(...)`. |
| `Shiny.UniversalHubs.MessagePack` | [![NuGet](https://img.shields.io/nuget/v/Shiny.UniversalHubs.MessagePack.svg)](https://www.nuget.org/packages/Shiny.UniversalHubs.MessagePack) | .NET | `MessagePackHubSerializer`: smaller messages than JSON, for one transport, one hub or the whole app. |
| `Shiny.UniversalHubs.Mesh` | [![NuGet](https://img.shields.io/nuget/v/Shiny.UniversalHubs.Mesh.svg)](https://www.nuget.org/packages/Shiny.UniversalHubs.Mesh) | .NET | A multi-hop mesh over whichever transports you give it: `server.Mesh<IChat, ChatNode>(...)`, `IMesh`. |
| `Shiny.UniversalHubs.Games` | [![NuGet](https://img.shields.io/nuget/v/Shiny.UniversalHubs.Games.svg)](https://www.nuget.org/packages/Shiny.UniversalHubs.Games) | .NET | Real-time games: `HubGame<TContract, TPlayer>`, `server.AddGame<ArenaGame>(...)`, matches with codes, `Interpolator<T>`. |

Add the core and the transports you use. The transport packages also build for plain .NET, where a transport the
platform doesn't have reports itself unsupported and is skipped, so one registration works in a cross-platform app.

> Coming from `Shiny.BluetoothLE.Hubs`? It is replaced by `Shiny.UniversalHubs` + `Shiny.UniversalHubs.BluetoothLE`.
> See [Upgrading from Shiny.BluetoothLE.Hubs](#upgrading-from-shinybluetoothlehubs).

## A hub

```csharp
// the contract - shared by host and client
[UniversalHubContract]
public interface IGameHub
{
    Task<bool> Move(int cell);
    IAsyncEnumerable<Score> Scores(CancellationToken cancellationToken);
    Task JoinTeam(string team);

    event Action<GameState> StateChanged;      // pushed by the host
    Func<string, Task<bool>> Confirm { get; set; }   // called by the host, answered by the client
}

// the host's implementation - a new instance, in its own DI scope, for every call
public class GameHub(IGameStore store) : UniversalHub<IGameHub>
{
    public async Task<bool> Move(int cell)
    {
        var state = await store.Apply(this.Context.ConnectionId, cell);
        await this.Clients.All.StateChanged(state);          // a generated, typed push
        return true;
    }

    public async IAsyncEnumerable<Score> Scores([EnumeratorCancellation] CancellationToken cancellationToken) { ... }

    public Task JoinTeam(string team) => this.Groups.AddToGroupAsync(this.Context.ConnectionId, team);

    public override Task OnConnectedAsync(HubConnection connection) => ...;   // which transport: connection.Transport
    public override Task OnDisconnectedAsync(HubConnection connection, HubDisconnect disconnect) => ...;
}
```

Push from outside a hub with `IHubContext<GameHub>`: `context.Clients.Group("red").StateChanged(state)`,
`context.Clients.User("allan")...`, `ConnectedClients`, `Disconnect(id)`, `DisconnectUser(id)`,
`Start()` / `Stop()`.

### One-way calls and state

A method that returns `void` is one-way: the client sends it and doesn't wait, and nothing comes back. `[HubDelivery]` says
what may happen to a message on a link that can't keep up:

```csharp
[UniversalHubContract]
public interface IArenaHub
{
    void Fire(int tick);                                                    // one-way, always arrives, in order

    [HubDelivery(HubDelivery.Latest)]
    void Steer(float x, float y);                                           // only the newest matters

    [HubDelivery(HubDelivery.Latest, Key = 0)]
    event Action<int, Position> Moved;                                      // the newest for each player (argument 0)
}
```

- **`Reliable`** (the default) arrives, in order. A client with more than `UniversalServerOptions.MaxQueuedBytes` (8 MB)
  waiting is disconnected with `HubDisconnectReason.TooSlow`.
- **`Latest`**: a message still waiting to be sent is replaced by a newer one with the same name and key, so a slow client
  gets the current state instead of a backlog. State isn't held for a client that dropped. `Unreliable` does the same today,
  and may use a lossy path on a transport that has one.
- **A one-way call that fails** is only logged on the host. On the hub it can be `void` or a `Task`. `Latest` calls made
  while there's no link are dropped; other one-way calls throw `HubDisconnectedException`.
- State is replaced over HTTP and the Bluetooth L2CAP link. Multipeer and Nearby queue in the platform, and Bluetooth GATT
  sends everything in turn, so more of it arrives there.

### Files, media and streams

A hub method can take or return them like any other value, on every transport, with nothing to configure:

```csharp
Task<string> Upload(HubFile photo, string album);
Task<HubFile> Download(string photoId);
Task<HubMedia> JoinCall(string callId);
Task<int> Track(IAsyncEnumerable<GpsPoint> points);
```

```csharp
// client
var photo = HubFile.FromPath(path, "image/jpeg");
photo.Progress += (_, p) => Show(p.Fraction);
var id = await client.Hub.Upload(photo, "Holidays");

// host
public async Task<string> Upload(HubFile photo, string album) { await photo.SaveTo(PathOf(...)); ... }
public Task<HubMedia> JoinCall(string callId) => Task.FromResult(rooms.Get(callId).Join(this.Context.ConnectionId));
```

- **`HubFile`**: nothing is sent until the other side reads it, and a slow reader slows the sender. After a dropped link the
  file goes on from where it was, and its call completes. 100 MB at most from a client unless `hub.Files(maxSize)` says
  otherwise.
- **`HubMedia`**: packets both ways for live audio and video. `Live` drops the oldest when the link is behind, `Reliable`
  keeps them all. `IHubMediaRooms` is a group call: everyone hears everyone else.
- **`IAsyncEnumerable<T>`** as an argument streams from the client as the host reads it.

### Client calls

A get/set property of a delegate type returning `Task` or `Task<T>` (with an optional trailing `CancellationToken`) is a
call the other way: the host calls it, the client answers.

```csharp
client.Hub.Confirm = async question => await ShowDialog(question);   // client

bool ok = await this.Clients.Caller.Confirm("Resign?");              // host - or Client(id), or a user with one connection
```

- **Exactly one client:** a call that resolves to none or several throws `InvalidOperationException`.
- **In order:** the call reaches the client after the pushes made before it.
- **Failures:** a handler that throws (or isn't set) fails the host's call with `HubRemoteException`; the host gives up
  after `UniversalServerOptions.ClientCallTimeout` (30 seconds, `TimeoutException`); a link that drops fails it with
  `HubDisconnectedException` (calls are never replayed on resume). When the host cancels or times out, the handler's
  token is cancelled.
- A client on a library older than client calls is never called: the host throws `HubException` instead.
- Dynamic hubs call by name: `DynamicHubPush.Call(name, args)`, answered by `IDynamicHubCalls.CallHandler`.

### Users

Users sign in with the access token your app already has, on every transport:

```csharp
// client - asked for at each connect, on a resume, and before the last one expires
services.AddUniversalHubClient<IChatHub>("chat", o => o.AccessToken(ct => auth.GetToken(ct)).UseHttp("_chat._tcp"));

// host - a ClaimsPrincipal, or null to refuse; hub.RequireUser() refuses clients without one
server.Authenticate(async (token, ct) => await tokens.Validate(token, ct));
```

The hub reads `Context.User`, and `Context.UserId` is its name identifier or `sub` claim. A token only goes over an encrypted
link (https, Multipeer, Nearby, a secure Bluetooth link, or this same device) unless the client says
`AllowUnencryptedToken()`. One that expires without a new one, or with one for someone else, ends the connection with
`SignInExpired`. A user with no name identifier, `sub` or name can't be told from another one, so it can't renew or resume.

Two devices with no server between them can pair instead: both people compare a six-digit code once, and everything between the
devices is encrypted from then on, on every transport, Bluetooth and plain HTTP included.

```csharp
services.AddSingleton<IHubKeyStore>(new HubKeyFiles(folder));   // over SecureStorage on a phone
server.Pairing(p => p.Confirm((device, code, ct) => ui.Ask($"Does {device} show {code}?", ct)));   // the client's o.Pairing(...) is the same
server.AddHub<ChatHub>("chat", hub => hub.RequirePairing() /* ... */);
```

A client that pairs never falls back to an open link. The paired device is `Context.User` when nobody signed in, and
`IHubPairings` lists devices and forgets them. Not in browsers.

`UniversalServerOptions.GetUserId` names the user a connection belongs to, once, when it connects:

```csharp
server.Configure(o => o.GetUserId = c => c.HttpContext()?.User.FindFirst("sub")?.Value
                                      ?? Verify(c.Client.Properties.GetValueOrDefault("token")));

await this.Clients.User("allan").StateChanged(state);     // every connection of that user, on every transport
await this.Clients.Users("allan", "kim").StateChanged(state);
await hubContext.DisconnectUser("allan", "Signed out");
```

- The default is the authenticated name of the connection's `ClaimsPrincipal` - the HTTP request's user on both HTTP
  transports - and no user on BLE, Multipeer and Nearby. Over those, derive it from the client's handshake properties
  (`new HubConnectOptions("Allan", Properties: ...)`).
- `HubConnectedClient.UserId`, `Context.UserId` and `HubConnection.UserId` have it. User ids are case-sensitive. A
  `GetUserId` that throws refuses the client.

### Who may call what

```csharp
[HubRequires("chat.kick")]          // a permission: your app decides
public Task Kick(string userId) { ... }

[HubRequires(Role = "admin")]       // a role of Context.User
public Task Close() { ... }

server.Authorize((call, permission, ct) => roles.Has(call.Client.UserId, permission));   // a ValueTask<bool>
```

On the hub or its methods, never on the contract. A hub that asks for permissions doesn't register without an authorizer, and a
refused call fails with `HubRemoteException.NotAllowed`. Dynamic hubs use `definition.Requires("Kick", "chat.kick")`.

To log, measure or refuse calls in general, add an `IHubFilter`. It runs around every call and stream:

```csharp
server.Filter<AuditFilter>();       // every hub; hub.Filter<T>() for one

public async ValueTask Invoke(HubFilterContext context, HubFilterDelegate next)
{
    logger.LogInformation("{Method} by {User}", context.Method, context.Client.UserId);
    await next(context);            // throw instead to refuse the call
}
```

### Sharing a contract without a shared assembly

Mark the contract `[ExportHubContract]` and set `UniversalHubsContractsOutputPath` in its project: each build writes
`{Namespace}.{Contract}.Contract.g.cs` there - the interface, every record, class, struct and enum of that project it
mentions, and a `{Name}ContractJsonContext`. The client compiles that file as it is and gets its proxy from the
generator.

```csharp
[UniversalHubContract, ExportHubContract(Namespace = "MyGame.Contracts")]
public interface IGameHub { ... }
```

```xml
<UniversalHubsContractsOutputPath>$(MSBuildThisFileDirectory)../MyGame.Client/Contracts</UniversalHubsContractsOutputPath>
```

Types from other assemblies (the BCL, packages) are referenced, not copied. A type it can't copy - generic, nested,
abstract, or with a base class - is reported (`SUH011`) and left for the client to declare.

## Host

```csharp
services.AddUniversalServer(server => server
    .Configure(o =>
    {
        o.LocalName = "Allan's iPad";                              // advertised by every transport that advertises
    })
    .Multipeer("mygame-mc")                       // transport-wide settings, where a transport has them
    .Nearby("com.mycompany.mygame")
    .AddHub<GameHub>("game", hub => hub
        .MaxClients(6)                            // counted across every transport
        .ValidateClient(info => info.Name == null ? "A name is required" : null)
        .UseHttp("_mygame._tcp")
        .UseMultipeer()
        .UseNearby()
        .UseBluetoothLE(serviceUuid: "180D", characteristicUuid: "6e400002-b5a3-f393-e0a9-e50e24dcca9e"))
    .AddHub<ChatHub>("chat", hub => hub.UseHttp("_mychat._tcp", allowTunnel: true)));

var host = services.GetRequiredService<IUniversalHubHost>();
await host.Start();                                 // every hub on every transport it picked
await host.Stop<BleHostTransport>();                // one transport off; the others keep their clients
await host.StartHub<GameHub, NearbyHostTransport>();
```

- **A hub's name** is how clients ask for it on every transport: 1-64 letters, digits, `.`, `_`, `-`.
- **Registration mistakes throw at registration:** a hub with no transport, a duplicate name, the same transport twice,
  a transport set up that no hub uses, BLE services that don't fit in the advertisement.
- **A transport that can't start** (Bluetooth off, no network, not this platform) is skipped as long as another starts;
  `Start` returns the transports that did. `RunningTransports`, `GetRunningTransports<THub>()` and `RunningChanged` say
  what is running.
- **In a hub,** `connection.Transport is BleHostTransport` says how a client is connected, and transport details come
  from extensions: `connection.Peripheral()` (BLE), `connection.HttpContext()` (the WebSocket's request: user, headers),
  `connection.MultipeerPeer()`, `connection.NearbyPeer()`.
- **One device, several hubs:** `Context.Device` is the device a connection comes from, and `host.ConnectionsOf(device)`
  lists every hub it has open here. Pairing makes it known on every transport; over Bluetooth and Nearby the radio knows it
  too (one link carries all of a device's hubs). HTTP and Multipeer can't tell devices apart: `Device` is null there.

### Limits, errors and metrics

```csharp
.AddHub<GameHub>("game", hub => hub
    .MaxConcurrentCalls(16)        // the default, for each client: the next 64 wait their turn, then calls are refused
    .MaxConcurrentStreams(16)      // counted on their own
    .Compress<HttpHostTransport>() // off by default: calls, results and pushes from 1 KB, both ways, over this transport
    .MaxMessagesPerSecond(100)     // none by default: calls and one-way calls past it are refused or dropped
    .CallsInOrder()                // instead: one call at a time for each client, in the order it made them
    .AllowAnyone()                 // it is meant to be open: no warning about it
    .DetailedErrors())             // development only
```

- **Only a `HubException`'s message reaches the client.** Any other exception becomes "The call failed" with an id that is
  in the host's log, and `RemoteErrorType` `HubCallFailed`. Throw `HubException` for anything the client should read, in
  `OnConnectedAsync`, `OnRenamedAsync` and `GetUserId` too. `DetailedErrors()` sends everything.
- **A peer that connects and never hand-shakes** is dropped after `UniversalServerOptions.HandshakeTimeout` (10 seconds), and
  at most `MaxPendingHandshakes` (32) may be waiting: one more drops the oldest.
- **Malformed messages** are refused or end the connection. Argument values are yours to check: a client can send anything the
  type allows, `null` included.
- **Metrics and traces** are published by a `Meter` and an `ActivitySource` named `Shiny.UniversalHubs`
  (`HubDiagnostics.Name`). On the host: connections and how long they lasted, handshakes, the acceptor, resumes, calls and
  their duration, slow and refused calls, client calls, pushes, bytes and queued bytes. On the client: calls, connects,
  disconnects, reconnects, pushes and the round trip. Tags name the hub, method, transport and outcome, never a
  connection or user. The Meter comes from the app's `IMeterFactory` when it has one.
- **One trace across both devices:** each call is a span on the client and on the host, and the client sends its span
  with the call, so the host's span hangs under it, on every first-party transport.
- **Slow calls:** `o.SlowCallThreshold` on the server, or `hub.SlowCalls(TimeSpan.FromSeconds(2))`, logs a warning for
  each call that runs longer (method, transport, time) and counts it in `shiny.hubs.call.slow`.

### Bluetooth LE

```csharp
hub.UseBluetoothLE(serviceUuid, characteristicUuid, advertise: true);
server.BluetoothLE(o => { o.SecureL2CapLink = true; o.ClientSweepInterval = TimeSpan.FromSeconds(10); });
```

- **Each hub is a characteristic in a GATT service of its choosing.** Hubs may share a service or have their own.
- **The advertisement holds 31 bytes.** The advertised services of every hub, running or not, must fit, or registration
  throws: one 128-bit UUID fits beside a short name; two don't. Use 16-bit or 32-bit UUIDs (`"180D"`, `"ABCD1234"`,
  expanded onto the Bluetooth base UUID, 2 or 4 bytes on air), share a service, or set `advertise: false`. Short UUIDs the
  Bluetooth SIG hasn't assigned to you work, but aren't compliant.
- **A running hub's service is advertised;** a stopped hub's service leaves the advertisement unless another running hub
  shares it.
- **A hub that isn't advertised** is found by scanning for another service the host does advertise (the client's
  `scanFor`), or over another transport. The host logs this once per hub.
- **The L2CAP link.** Discovery stays on the advertisement, but a client that can open L2CAP channels carries every hub
  connection to a device over **one L2CAP channel**: calls, pushes, streams, files and media, multiplexed per hub
  connection, at L2CAP speed rather than in GATT-sized frames. It is the same session HTTP, Multipeer and Nearby run. The
  host serves it by default, and its PSM is read from a characteristic in each hub service. GATT frames are the fallback,
  used when the host is older or has it off (`o.L2CapLink = false`), when the device can't open L2CAP channels, or when
  the client opts out (`UseBluetoothLE(service, characteristic, o => o.L2CapLink = false)`). Over GATT frames, files and
  media travel in the frames too, at GATT speed.
- On plain .NET (and the macOS AppKit head) register `IBleManager` / `IBleHostingManager` yourself.

### HTTP

```csharp
hub.UseHttp(mdnsServiceType: "_mygame._tcp", allowTunnel: false);
server.Http(o => { o.BasePath = "/hubs"; o.Advertise = true; o.ManageHttpServer = true; });
server.HttpServer(http => http.AddQuickTunnel());   // the HttpServer itself: port, TLS, middleware, tunnels
```

- **Each hub connection is a WebSocket** at `{BasePath}/{hub name}`, carrying the same hub session as Multipeer and Nearby:
  calls, streams, pushes, resume, files and media, all in-band.
- **mDNS** advertises each service type once, listing the hubs under it. A TXT record fits about six hub names.
- **Tunnels:** through a tunnel (the public internet), a hub that doesn't allow it answers 404. Put authentication in front
  of anything you share - `connection.HttpContext()` has the request's user.
- Clients connect to an address you have with `HttpHubHost.FromUrl(new Uri("https://abc.a.pinggy.link"))`.
- **`connection.HttpContext()`** is the request the client connected with (its `User`, headers), on both HTTP transports.

- **Web pages:** a browser lets any page connect to any address, so a page may only use a hub its own server serves. Allow
  others with `server.Http(o => o.AllowedOrigins("https://app.example.com"))`, or `AllowAnyOrigin()`. Anything else gets 403.
  Native apps send no `Origin` and are unaffected.

#### On your own HttpServer

An app that already runs a Shiny.Net.HttpServer - its own port, TLS, rebuilt when settings change, its own client
authentication and Origin checks - mounts hubs on it at paths it chooses. The transport then creates, routes, starts
and advertises nothing; the app hands each upgrade request to `HttpHostTransport.AcceptAsync` after its own checks:

```csharp
// registration: HTTP only, no HttpServer of the transport's own (no mDNS, no routes, no server lifetime)
services.AddUniversalServer(server => server
    .Configure(o => o.GetUserId = c => c.HostProperties.GetValueOrDefault("device"))
    .Http(o => o.ExternalServer = true)
    .AddHub<DeckHub>("teleprompter", hub => hub
        .ValidateClient(info => info.HostProperties?.ContainsKey("device") == true ? null : "Unknown device")
        .UseHttp()));

// the app's own server - built, torn down and rebuilt whenever the app likes; several endpoints are fine
var hubs = services.GetRequiredService<HttpHostTransport>();
app.MapRoute(HttpMethods.Get, "/api/p/{id}", async ctx =>
{
    if (!SameOrigin(ctx) || Authenticate(ctx) is not { } deviceId)
    {
        ctx.Response.StatusCode = 401;
        return;
    }
    await hubs.AcceptAsync(ctx, ctx.Request.RouteValues["id"]!.ToString()!, new Dictionary<string, string> { ["device"] = deviceId });
}, new DisableRequestTimeoutAttribute());   // the request lasts as long as the WebSocket

// revoking a device: refuse it in your checks, then close what it has open (held connections too)
await hubContext.Disconnect(c => c.HostProperties.GetValueOrDefault("device") == deviceId, "Revoked");
```

- `AcceptAsync(context, hubName, properties, cancellationToken)` answers 404 for a hub not served over HTTP, then asks
  the app's acceptor if there is one ([Who gets in](#who-gets-in)) - 403 / 401 when it refuses - then 400 for a request
  that isn't a WebSocket upgrade, and lets the handshake refuse a hub that isn't running. Its task lasts as long as the
  WebSocket. It works on the transport's own server too.
- With an acceptor, `properties` go over what it attached: a key in both takes the value passed to `AcceptAsync`.
- **`properties` are trusted**: they become `HubConnectedClient.HostProperties` (and `HubConnection.HostProperties`),
  seen by `ValidateClient` (`HandshakeInfo.HostProperties`), `GetUserId` and `OnConnectedAsync` before the client is told
  it is in. They never go over the wire and a client can't set them; what the client sends stays in `Properties`.
- **Credentials from a browser**: a browser's WebSocket can't set headers. Put the token in the handshake -
  `new HubConnectOptions("Phone", Properties: new() { ["token"] = token })` - and check it in `ValidateClient`
  (`info.Properties`), or authenticate the request yourself and pass the identity in `properties`.
- `IHubContext<THub>.Disconnect(predicate)` closes every connection it picks and returns how many;
  `IHubContext<THub>.Stop()` stops one hub while the others run.
- **Without WebSockets too**: give the hub `UseHttp(serverSentEvents: true)` and route its event stream and line to
  `HttpSseHostTransport` after the same checks - `OpenAsync(ctx, hubName, properties)` for `GET {hub path}/sse` (its
  task lasts as long as the stream), `PostAsync(ctx, hubName, line)` and `HangUpAsync(ctx, hubName, line)` for `POST`
  and `DELETE {hub path}/sse/{line}`. A client with `FallbackToServerSentEvents` uses it when the WebSocket won't open: a
  proxy that strips upgrades, or a browser that accepted the host's certificate for the page but not for a WebSocket
  (Safari on iOS, with a self-signed certificate that isn't installed). The POSTs carry no credentials of their own: the
  line id is what names them, so check what you can (the Origin) and pass nothing new.
- `server.HttpServer(...)` with `ExternalServer` throws at registration: configure the app's own server.

#### In the browser (Blazor WebAssembly)

`HttpClientTransport` runs in Blazor WebAssembly, connecting by address only - a browser has no UDP, so it never browses
mDNS - over the browser's own WebSocket:

```csharp
builder.Services.AddUniversalHubClient<IDeckHub>("teleprompter", o => o.UseHttp());
await client.Connect(HttpHubHost.FromUrl(new Uri(baseAddress), "/api/p"), new HubConnectOptions("Phone", Properties: new() { ["token"] = token }));
```

It is trim-safe: `tests/browser-test.sh` publishes a trimmed Blazor WebAssembly app (trim warnings as errors, about
3 MB brotli in all) and runs it in a headless browser against a hub mounted with `AcceptAsync`.

#### Without WebSockets

Some proxies, firewalls and tunnels won't pass a WebSocket upgrade. The SSE transport carries the same session over plain
HTTP: Server-Sent Events from the host, POSTs from the client - so every call also goes through the server's middleware
and authentication.

```csharp
hub.UseHttp("_mygame._tcp", serverSentEvents: true);   // host: a WebSocket and SSE (or hub.UseHttpSse(...) alone)
o.UseHttp("_mygame._tcp", h => h.FallbackToServerSentEvents = true);   // client: SSE when the WebSocket can't connect
```

- `GET {BasePath}/{hub}/sse` opens the event stream; its first event names the line, and the client POSTs its frames to
  `{BasePath}/{hub}/sse/{line}`. A POST from a different signed-in user than the stream's is refused (403).
- Both HTTP transports share one HttpServer and one mDNS advertisement (SSE hubs are listed under its `sse` TXT key).
  `HttpSseHostTransport` / `HttpSseClientTransport` are transports of their own, so they can be ordered, preferred and
  disabled like any other.

### ASP.NET Core

`Shiny.UniversalHubs.AspNetCore` serves hubs as ASP.NET Core endpoints, on Kestrel, behind the app's own middleware,
authentication and authorization. The wire is the HTTP transport's, so `HttpClientTransport` and `HttpSseClientTransport`
clients - phones, desktops, browsers - connect to it as they do to `UseHttp`, with no change.

```csharp
var builder = WebApplication.CreateSlimBuilder(args);
builder.Services.AddAuthentication().AddJwtBearer();
builder.Services.AddAuthorization();
builder.Services.AddUniversalServer(server => server
    .AspNetCore(o => o.AllowedOrigins("https://app.example.com"))   // optional
    .AddHub<ChatHub>("chat", h => h.UseAspNetCore(serverSentEvents: true)));

var app = builder.Build();
app.UseWebSockets();
app.UseAuthentication();
app.UseAuthorization();
app.MapUniversalHubs().RequireAuthorization();   // GET /hubs/{hub}, and /hubs/{hub}/sse for SSE hubs
app.Run();
```

```csharp
// client - as for any HTTP hub
o.UseHttp();
await client.Connect(HttpHubHost.FromUrl(new Uri("https://api.example.com")), new HubConnectOptions("Alice"));
```

- `MapUniversalHubs(basePath = "/hubs")` returns the route group, so ASP.NET Core's conventions apply:
  `.RequireAuthorization(...)`, `.RequireRateLimiting(...)`, `.RequireHost(...)`. It throws when no hub is served on ASP.NET Core.
- The request's user is the hub's: `Context.User`, and by default the connection's user id is its name. The acceptor gets
  the request before the upgrade: `ctx.AspNetCoreContext()`; a hub reads it with `Connection.AspNetCoreContext()`.
- `UseAspNetCore(serverSentEvents: true)` serves SSE beside the WebSocket; `UseAspNetCoreSse()` serves SSE alone. A POST
  from a different signed-in user than the stream's is refused (403).
- On a route of your own: `AspNetCoreHostTransport.AcceptAsync(ctx, hubName, properties)` for a WebSocket, and
  `AspNetCoreSseHostTransport.OpenAsync` / `PostAsync` / `HangUpAsync` for SSE. `properties` become `HostProperties`.
- The hubs start with the app and stop as it begins stopping, before Kestrel waits on their connections
  (`o.StartWithApp = false` to start them yourself). `server.AspNetCore()` sets it up for dynamic hubs.
- A browser's page may connect only from this server's own origin unless `AllowedOrigins` / `AllowAnyOrigin` says
  otherwise: ASP.NET Core's CORS doesn't cover WebSockets.
- **WebSockets over HTTP/2** (RFC 8441): with `o.UseHttp(h => h.Http2 = true)` on the client, every hub connection to a
  host is a stream on one shared TCP connection instead of a connection each. Over https it is negotiated; over plain http
  Kestrel needs an endpoint with only HTTP/2 on it. A host that doesn't take it (Shiny.Net.HttpServer's, for one) is
  reached over HTTP/1.1, and remembered. The route answers `CONNECT` beside `GET` for it.
- There's no mDNS or tunnel here: clients are given the address. `AspNetCoreHostTransport` is a transport of its own
  type beside `HttpHostTransport`, so a host can serve a hub on both; its `DisplayName` is the wire's, `HTTP` /
  `HTTP (SSE)`.

### Multipeer (Apple devices, no network)

```csharp
server.Multipeer("mygame-mc");   hub.UseMultipeer();              // host
o.UseMultipeer("mygame-mc");                                      // client
```

MultipeerConnectivity picks the radio: the Wi-Fi network, peer-to-peer Wi-Fi (AWDL) or Bluetooth. Two iPhones on a plane
get Wi-Fi bandwidth. One session per hub connection, so its 8-peer limit never applies. The service type is 1-15
lowercase letters, digits and hyphens, and must not be the name in a hub's mDNS type. Info.plist needs
`_mygame-mc._tcp` and `_mygame-mc._udp` in `NSBonjourServices`, and `NSLocalNetworkUsageDescription`. Elsewhere it
reports itself unsupported.

### Nearby (Android, iOS and macOS, no network)

```csharp
server.Nearby("com.mycompany.mygame");   hub.UseNearby();         // host
o.UseNearby("com.mycompany.mygame");                              // client
```

Nearby Connections picks the medium: Bluetooth, BLE, Wi-Fi LAN, Wi-Fi Direct, a hotspot. One service id per app (one
advertisement and one discovery per app), one connection per pair of devices with every hub session a channel inside it.
Android needs Google Play services; on iOS / macOS the package carries Google's NearbyConnections as a native framework.
Info.plist needs `NearbyProtocol.BonjourServices(serviceId)` in `NSBonjourServices`, `NSLocalNetworkUsageDescription`
and `NSBluetoothAlwaysUsageDescription`. Building from source: run `native/ShinyNearbyBridge/build.sh` first.

### Who gets in

One acceptor decides who gets in on every transport, at the earliest point each one can still say no - **before a hub
session exists** - from what that transport can vouch for. It accepts with the identity the app decided on (which
becomes `HostProperties`) or refuses:

```csharp
services.AddUniversalServer(server => server
    .Configure(o => o.GetUserId = c => c.HostProperties.GetValueOrDefault("device"))
    .Accept(async (ctx, ct) =>
    {
        if (ctx.HttpContext() is { } http)            // HTTP / SSE: the request, before its upgrade (AspNetCoreContext() on ASP.NET Core)
            return devices.Authenticate(http.Request.Headers.Authorization) is { } id
                ? HubAcceptResult.Accept(new Dictionary<string, string> { ["device"] = id })
                : HubAcceptResult.Unauthenticated("Sign in first");   // 401 (Reject is 403)

        if (ctx.Nearby() is { } nearby)               // Nearby: before the connection is accepted
            return await pairing.Confirm(nearby.EndpointName, nearby.AuthenticationDigits, ct)   // show the digits, wait for a tap
                ? HubAcceptResult.Accept(new Dictionary<string, string> { ["device"] = nearby.EndpointName })
                : HubAcceptResult.Reject("Declined");

        if (ctx.Multipeer() is { } mc)                // Multipeer: before the invitation is answered
            return devices.Verify(mc.Context) is { } id ? HubAcceptResult.Accept(new Dictionary<string, string> { ["device"] = id }) : HubAcceptResult.Reject("Unpaired");

        if (ctx.BluetoothLE() is { Bonded: false })   // BLE: at the handshake, before the hub hears of it
            return HubAcceptResult.Reject("Pair first");

        return HubAcceptResult.Accept();
    })
    .AddHub<DeckHub>("deck", hub => hub.UseHttp().UseNearby().UseMultipeer().UseBluetoothLE(ServiceUuid, CharUuid)));
```

`server.Accept<TAcceptor>()` takes an `IHubAcceptor` the container creates (so it can take your services); one acceptor
per server. `HubAcceptContext` has the `Transport` (its type is its identity), the `Hub` asked for (null when the
transport accepts a device before it knows which hub - Nearby), a `RemoteId` / `RemoteName`, the client's handshake
`Properties` where the transport has them by then (BLE), and the transport's `Evidence`:

| Transport | Decided | Evidence | Limits |
|---|---|---|---|
| HTTP, SSE | on the request, before the upgrade (403 / 401 with the reason) | `ctx.HttpContext()`: headers, `Connection.ClientCertificate` (with client-certificate TLS), remote address, `User` | a browser's WebSocket sends no custom headers - use a cookie, the URL, or the handshake token in `ValidateClient` |
| Multipeer | on the invitation, before it is answered (refused, there is never a session) | `ctx.Multipeer()`: `DisplayName`, the client's invitation bytes (`MultipeerClientOptions.InvitationContext`); with `MultipeerHostOptions.VerifyCertificates`, the peer's `CertificateChain` (DER) - decided in MCSession's certificate check instead | the display name and context are the client's word and travel before encryption; a certificate is only as good as your check of it (`MultipeerClientOptions.SecurityIdentity`) |
| Nearby | per device, before its connection is accepted - or when it first opens a hub session over a connection this device made, and again once all its sessions have closed | `ctx.Nearby()`: `EndpointId`, `EndpointName`, `AuthenticationDigits` (both devices show them - have the person compare), `RawAuthenticationToken` (Android), `Incoming` | no hub yet (`ctx.Hub` is null); the client's connect timeout must outlast a person deciding |
| Bluetooth LE | at each hub handshake (GATT frames and the L2CAP link), before the hub hears of the client | `ctx.BluetoothLE()`: `CentralId`, `Central`, `L2CapLink`, `Bonded` (Android; null on iOS / macOS, which never say), `Encrypted` (true only for an Android L2CAP link with `SecureL2CapLink`; null otherwise - no platform reports a GATT link's encryption) | a central connects and subscribes without asking; refusing ends its hub session, not its Bluetooth connection |

- The acceptor may wait (for a person, a server) up to `UniversalServerOptions.AcceptTimeout` (30 s); after that, or if
  it throws, the peer is refused - "Not accepted in time" / "Not accepted" (an exception's message isn't passed on).
- `ValidateClient` still runs afterwards, at the handshake, seeing `HostProperties` - for apps that check a handshake
  token instead.
- A resume asks again (a refused peer can't come back), and keeps the `HostProperties` it was first accepted with.
- **Revoking**: refuse the identity in the acceptor (or `ValidateClient`) first, then close what it has open, held
  connections too: `await hubContext.Disconnect(c => c.HostProperties.GetValueOrDefault("device") == id, "Revoked")` -
  the same on every transport.
- Without an acceptor nothing changes: every transport accepts as it did.

### A transport of your own

A transport is a class, and its type is its identity:

```csharp
public sealed class LoraHostTransport : IHubTransport
{
    public string DisplayName => "LoRa";
    public bool IsSupported => true;
    public bool IsRunning(IHubBinding hub) => ...;
    public Task Start(IReadOnlyList<IHubBinding> hubs, CancellationToken ct) => ...;   // hub.GetSettings<LoraSettings>()
    public Task Stop(IReadOnlyList<IHubBinding> hubs, HubDisconnect disconnect) => ...;
}

server.AddHub<GameHub>("game", hub => hub.UseTransport<LoraHostTransport>(new LoraSettings(channel: 7)));
```

It reaches each hub through `IHubBinding.Endpoint` (`IHubEndpoint`: `Connect`, `Invoke`, `StartStream`,
`Disconnected`, `Resume`), handing it an `IHubPeerChannel` per client. Before it sets up a session it asks the app's
acceptor with `IUniversalHubHost.Accept(new HubAcceptContext(this, remoteId) { Hub = hub, Evidence = ... })`, and puts what
was accepted on the handshake (`HandshakeInfo.HostProperties`). The client side is an `IHubClientTransport`
(`Discover`, `Connect` through `HubClientContext.Connect`), added with `o.UseTransport(sp => new LoraClientTransport(...))`.

### Serializers

Every hub uses the app's `IHubSerializer` (`JsonHubSerializer` unless you register another). A hub can have its own, and so
can a transport - a compact format over Bluetooth, JSON everywhere else:

```csharp
hub.Serializer<BleHostTransport>(new MessagePackHubSerializer());     // host, one transport
o.Serializer<BleClientTransport>(new MessagePackHubSerializer());     // client, one transport

hub.Serializer(new MessagePackHubSerializer());                       // every transport of this hub
```

**The two sides agree when they connect.** The client offers what it has, best first - the transport's, its own, the app's,
then JSON - and the host picks the first it has too. An app without the new format still connects, in JSON. A push to several
clients is encoded once for each format they use.

- `MessagePackHubSerializer` (`Shiny.UniversalHubs.MessagePack`) uses source-generated formatters only. Mark contract types
  `[MessagePackObject]`, and declare a type that is only ever a whole argument or result:
  `[MessagePackSerializable<List<Player>>] partial class Roots;`
- For another format, implement `IHubSerializer`; its `Name` is what the two sides compare.
- A client that offered several formats learns which one it got after `OnConnectedAsync`, so a client call made there throws.
  Pushes are fine.
- Dynamic hubs are JSON.

### Dynamic hubs

Hubs defined while the app runs - by a downloaded web app, say:

```csharp
server.AllowDynamicHubs(o => o.MaxHubs = 6)
      .Http(o => o.DynamicServiceTypes.Add("_mygame._tcp"));

var hub = dynamicHubs.Add(
    new DynamicHubDefinition("trivia") { MaxClients = 8 }
        .UseHttp("_mygame._tcp")
        .UseBluetoothLE("6e400010-b5a3-f393-e0a9-e50e24dcca9e"),
    handler                                              // IDynamicHubHandler: methods by name, values as JSON
);
await hub.Start();
await hub.Clients.All.Send("Question", [json]);
```

Each transport decides whether it serves one (`IDynamicHubTransport`): BLE only when given a characteristic, HTTP with
its defaults either way, Multipeer and Nearby always. Clients without a compiled contract use
`services.AddDynamicHubClients(o => o.UseHttp())` and `dynamicClients.Create("trivia", o => o.UseHttp("_mygame._tcp"))`.

## Client

```csharp
services.AddUniversalHubClient<IGameHub>("game", o => o
    .UseHttp("_mygame._tcp", h => h.ConnectTimeout = TimeSpan.FromSeconds(4))
    .UseMultipeer("mygame-mc")
    .UseNearby("com.mycompany.mygame")
    .UseBluetoothLE("180D", "6e400002-b5a3-f393-e0a9-e50e24dcca9e")
    .Priority<NearbyClientTransport, HttpClientTransport>());   // optional - the Use… order otherwise

var client = services.GetRequiredService<IUniversalHubClient<IGameHub>>();
using var scan = client.DiscoverAll().Subscribe(host => ...);   // one list, merged across transports
await client.Connect(host, new HubConnectOptions("Allan"));
await client.Hub.Move(4);
client.Hub.StateChanged += state => ...;
```

- **Discovery:** a host seen several ways is one `HubHostInfo`. `host.Transports` lists the client transport types it is
  seen on, in priority order; `host.Endpoint<BleHubEndpoint>()` and friends have each transport's details, and
  `host.SignalStrength` the strongest signal seen (dBm, Bluetooth only). A host
  with no transports left has gone. An app that also hosts doesn't list its own server: sightings carrying its
  `UniversalServerOptions.HostId` are left out (by id, never by name).
- **Connecting** tries the transports the host is seen on, in priority order, falling back to the next when one fails.
  A refusal (full, `ValidateClient`, serializer mismatch) is not retried. Per connect:
  `new HubConnectOptions("Allan").Prefer<BleClientTransport>()`, `.Allow<HttpClientTransport>()`, `.Only<NearbyClientTransport>()`.
- **While the app runs:** `client.Disable<BleClientTransport>()`, `Enable<T>()`, `Solo<T>()`, `IsEnabled<T>()` and
  `EnabledChanged`. A disabled transport leaves running discoveries and is never connected over; disabling the one a
  connection is on disconnects it. `client.Transport` is the transport carrying the connection.
- **Link quality:** `await client.MeasureLatency()` pings the host and returns the round trip (also `Latency` and
  `LatencyChanged`). Set `o.LatencyInterval = TimeSpan.FromSeconds(2)` at registration to measure continuously; it's
  off by default. Pings travel with everything else on the link, so a busy link shows up in them, and older hosts that
  don't answer pings report `CanMeasureLatency = false`. `await client.ReadSignalStrength()` reads the Bluetooth link's
  RSSI in dBm, and is null on transports with no such number.
- **Client calls** are answered by assigning the contract's delegate properties: `client.Hub.Confirm = q => ...`.
- **Everything else** - the proxy, events, `Status`, `Disconnected`, `Rename`, files and media - works the same on every transport.
- **Several connections to one hub contract** (one per host): `services.AddUniversalHubClientFactory<IGameHub>("game", o => ...)`
  registers `IUniversalHubClientFactory<IGameHub>`, whose `Create()` makes a new client - its own transports and
  connection - each time.

## Dropped links and resume

A client whose link drops comes back as the same connection on every transport: same connection id, groups and
`Properties`, with the pushes it missed replayed. The host holds a dropped client for `UniversalServerOptions.ResumeWindow`
(30 seconds; it comes back with a signature, not just a token, except in a browser) and keeps up to `ResumeBufferSize` (128) pushes for it; the client reconnects by itself and its status is
`Reconnecting` until it is back. `OnDisconnectedAsync` runs (`ClientTimeout`) only if the window runs out. Calls in flight
fail (`HubDisconnectedException`), and `HubMedia` and client streams close; a `HubFile` and its call carry on. A client resumes on the transport it
dropped from. A client the host disconnected while it was away is told so when it comes back: its `Disconnected` says
`ServerDisconnect` (or `SignInExpired`), not `ClientTimeout`.

Over HTTP (WebSocket or event stream, in a browser too) anything the host sends shows it is there. After
`KeepAliveInterval` (15 seconds) of quiet the client asks the host to answer, and gives the link up when nothing comes
within `KeepAliveTimeout` (20 seconds). So a host that lost power, or a network gone without closing anything, shows as
`Reconnecting` in about half a minute instead of looking connected until TCP gives up, and a busy link is never given
up for an answer stuck behind its data. Set them with `o.UseHttp(type, h => h.KeepAliveTimeout = ...)`;
`Timeout.InfiniteTimeSpan` turns the check off.

When a resume can't happen - the host restarted, the window ran out, the host stopped - the client is `Disconnected`.
To get back without app code, set `o.KeepConnected = true` at registration: the client connects to the same host
again, as a new connection, waiting a second and doubling up to 30 seconds between tries, through refusals too (a hub
stopped for now, or full). It stops when the app calls `Disconnect` or `Connect`s to another host, or when the host turns its sign-in
or pairing down, and never follows a host that disconnected it (`ServerDisconnect`) or an expired sign-in. Turning off
the transport in use (`Disable<T>()`) goes on over the others. A new connection has no groups or
state: rejoin and re-subscribe in `Connected`.

```csharp
services.AddUniversalHubClient<IScoreHub>("scores", o =>
{
    o.KeepConnected = true;
    o.UseHttp();
});
client.Connected += async (_, _) => await client.Hub.WatchBoards(boards);
```

`Connect` can be called from anywhere, as often as you like:

- **The same host joins.** Connected to the host (same `HubHostInfo.Key`) or on the way there - another `Connect`, a
  resume, KeepConnected's tries - `Connect` waits for that and returns once connected, rather than connecting twice.
- **Another host replaces.** A `Connect` to another host stops one still under way, which throws
  `OperationCanceledException`. A connection already made to another host is never dropped for it
  (`InvalidOperationException`: disconnect first).
- **`Disconnect` wins.** Once it is called, no `Connect` from before it succeeds, even one that had just connected.
- **`KeepTrying`** (`new HubConnectOptions("Board") { KeepTrying = true }`) keeps a first connect going until the host
  answers, with KeepConnected's waits, instead of throwing - for a screen on a wall, or an app opened before its host.
  Pairing or a sign-in turned down still throws; the token, `Disconnect` or a `Connect` to another host stop it.
- **`WaitForConnected(ct)`** returns once the client is connected, waiting through a connect, a resume or
  KeepConnected's tries, and throws `HubDisconnectedException` when nothing is trying.

```csharp
// every page of a browser app, on every visit: one connection, made once the host is up, kept after that
await client.Connect(HttpHubHost.FromUrl(baseAddress), new HubConnectOptions("Board") { KeepTrying = true });
```

## Disconnect reasons

Every disconnect carries a `HubDisconnect`: a `HubDisconnectReason` (`ClientDisconnect`, `ClientTimeout`,
`ServerDisconnect`, `ServerShutdown`, `ConnectionFailed`, `TooSlow`, `SignInExpired`) and an optional message, the same on every transport and on both
sides. The host sees it in `OnDisconnectedAsync` and `IHubContext.ClientDisconnected`; the client in `Disconnected`,
`StatusChanged` and `HubDisconnectedException.Disconnect`.

## Games

`Shiny.UniversalHubs.Games` adds a hub that is a match: one object from its first client to its last, with its state in
ordinary fields. Ticks, calls and events run one at a time, so there are no locks.

```csharp
public class ArenaGame : HubGame<IArena, Player>               // Player: a class of yours that never leaves the host
{
    readonly World world = new();

    public Task<Welcome> Join(string name)
    {
        this.Player = this.world.Spawn(name);                  // connecting makes nobody a player, this does
        return Task.FromResult(new Welcome(this.Player.Id, this.TickRate));
    }

    public void Steer(Steering input) => this.Player.Input = input;     // ignored from somebody who hasn't joined

    protected override void OnTick(GameTick tick)
    {
        this.world.Step(tick.Delta);
        this.Clients.All.World(this.world.Snapshot(tick.Time));         // goes out when the tick returns, all together
    }

    protected override void OnPlayerDropped(Player player) => player.Input = default;   // may be back
    protected override void OnPlayerLeft(Player player) => this.world.Remove(player);
}

server.AddGame<ArenaGame>("arena", game => game
    .TickRate(30)
    .MaxClients(8)                                             // for each match
    .HoldDroppedPlayers(TimeSpan.FromSeconds(15))
    .Matches(50)                                               // optional: many at once, joined by code
    .UseHttp("_arena._tcp"));

var code = await client.CreateMatch(host);                     // "KXPT"; without Matches it is client.Connect(host)
await friend.JoinMatch(host, "kxpt");

// states come 30 times a second, the screen draws 60: this fills the gaps, on the host's clock
var view = new Interpolator<Snapshot>(client.Clock, Snapshot.Lerp, x => x.Time);
client.Hub.World += view.Add;
renderer.Draw(view.Now);
```

- **After an await** the code is back on the match's loop, but others ran meanwhile. Never block, and leave out
  `ConfigureAwait(false)`.
- **A tick that is late** isn't made up for: move the game by `tick.Delta`.
- **From the rest of the app:** `IGameMatches<ArenaGame>` lists matches, runs code on a match's loop and ends one.
- **`client.Clock`** works with any hub: the host's time (`Now`), `RoundTrip` and `Jitter`.
- **Use HTTP** for anything real-time, and mark state and input `[HubDelivery(HubDelivery.Latest)]`. WebSockets run over TCP,
  so fast shooters on poor networks are out of reach.

## Mesh

`Shiny.UniversalHubs.Mesh` turns the star into a mesh. Every device is a node: it hosts the mesh's link hub and connects
to a few neighbours' (each link an ordinary hub connection over BLE, Multipeer, Nearby or HTTP), and messages hop from
neighbour to neighbour - so two devices out of each other's range still talk, through the ones between them.

```csharp
[MeshContract]
public interface IChat
{
    Task Post(string text);                                        // everyone, or one node
    [MeshDirect] Task Note(string text);                           // one node only
    [MeshBroadcast(MaxHops = 2, CatchUp = false)] Task Typing();   // goes 2 links, and isn't kept for late comers
    Task<Pong> Ping();                                             // one node: it answers,
    Task Photo(HubFile photo);                                     // or takes a file
    Task Call(HubMedia media);                                     // or media
}

public class ChatNode(ChatStore store) : MeshNode<IChat>           // what this device does; a new one per message, like a hub
{
    public Task Post(string text) => store.AddPost(this.Context.NodeId, text, this.Context.Hops);
    public Task Note(string text) => this.Sender.Note("Got it");   // also this.All, this.Node(id), this.Mesh
    ...
}

services.AddUniversalServer(server => server
    .Mesh<IChat, ChatNode>("fieldnet", mesh => mesh                // each transport once: it hosts and connects
        .UseHttp().UseMultipeer().UseNearby().UseBluetoothLE()));

await mesh.Start();                                                // IMesh
await mesh.All<IChat>().Post("Anyone at camp 2?");
var bob = mesh.Node<IChat>(bobsNodeId);
await bob.Note("On my way");                                       // done once Bob's device has it
var pong = await bob.Ping();
await bob.Photo(HubFile.FromPath(path));
```

- **One contract, no sides.** Every node can call it on any other. What returns a value or carries a file or media goes to
  one node; broadcasting it doesn't compile. Bad contracts are build errors (`SUH014`, `SUH015`).
- **Names** come from the mesh's: `_fieldnet._tcp` (mDNS), `fieldnet-mc` (Multipeer), UUIDs made from it (Bluetooth) and the
  app's id (Nearby). Each `UseX` takes your own instead. iOS lists `_fieldnet._tcp`, `_fieldnet-mc._tcp` and
  `_fieldnet-mc._udp` in `NSBonjourServices`. Keep the name to 12 characters.
- **Identity.** A node is its key pair (`MeshIdentity`, ECDSA P-256), made the first time and kept in your `IHubKeyStore`, or a
  file. Its id is the start of the public key's SHA-256. Every message is signed by its author: a relay can drop one, never
  forge or change it. A link proves both ends' keys before it opens. Who may be a neighbour is the server's acceptor; whose
  messages to believe is `mesh.Trust(...)` (`IMeshTrust`).
- **Calls to one node are encrypted for it**: the nodes in between see who talks to whom, not what. Broadcasts aren't.
- **Broadcasts** reach every node within `DefaultTtl` (8) links, or the method's `MaxHops`. Nodes keep them (`StoreCapacity`,
  `StoreLifetime`), so neighbours that link up later - after a split, say - catch up on what they missed.
- **In order per author.** Broadcasts, and calls to one node, start in the order their author made them; one that came early
  waits up to `OrderingWindow` for the gap to fill.
- **Calls to one node** are acked and retried until `DeliveryTimeout`, then `MeshDeliveryException`. They follow the route
  learned from the node's traffic; a retry floods, so a broken route doesn't stop them. A method runs once however often it is
  asked; one that throws fails the call with `MeshRequestException`. Files are acked piece by piece, live media is best effort.
- **Links.** A node keeps `MaxNeighbors` links. Two nodes that dial each other at once keep one link. A full node still
  takes a node that has no links at all, dropping a neighbour that has others, so nobody is stranded.
- **One serializer for the whole mesh** (`mesh.Serializer(...)`, the app's own unless set): nodes with different ones don't link.
- **Its own wire**, `MeshProtocol.Version`, checked when a link opens. Methods are names: renaming one breaks older nodes.
- The link hub is an ordinary hub named after the mesh, so the server's other hubs, transports and acceptor are shared.

## Platform setup

| | Host | Client |
|---|---|---|
| iOS / macOS | `NSBluetoothAlwaysUsageDescription`, `NSLocalNetworkUsageDescription`, `NSBonjourServices` = your hubs' mDNS service types, `_{type}._tcp` / `_{type}._udp` for Multipeer, `NearbyProtocol.BonjourServices(serviceId)` for Nearby | the same, plus `NSAppTransportSecurity` / `NSAllowsLocalNetworking` (plain HTTP on the LAN) |
| Android | BLE permissions, `INTERNET`, `ACCESS_NETWORK_STATE`, `ACCESS_WIFI_STATE`, `CHANGE_WIFI_MULTICAST_STATE`; Nearby adds its own | the same, plus `android:usesCleartextTraffic="true"` |

**Android 17's local network permission.** `ACCESS_LOCAL_NETWORK` is a runtime permission from Android 17: without it
mDNS neither publishes nor browses and LAN connections are refused. `Shiny.UniversalHubs.Http` declares it and asks for
it before hosting, discovering or connecting, through Shiny's `AndroidPlatform` - so call `UseShiny()`. If it is refused,
or can't be asked, hosting and joining over HTTP fail with that reason instead of finding nothing.

## Things to know

- **Plane, hotel and public Wi-Fi usually isolate clients from each other** - mDNS and device-to-device traffic are
  blocked. BLE, Multipeer and Nearby work there.
- Hubs are foreground only: no background BLE, no state restoration.
- Versioned wires: BLE frames (`FrameCodec.ProtocolVersion`), the peer-link session over HTTP, Multipeer and Nearby
  (`PeerProtocol.Version`), the HTTP routes and mDNS TXT keys (`UniversalHubProtocol.Version`), and the mesh
  (`MeshProtocol.Version`). The handshake refuses a mismatch.

## Upgrading from Shiny.BluetoothLE.Hubs

| Before | Now |
|---|---|
| `Shiny.BluetoothLE.Hubs`, `.Host`, `.Client`, `Shiny.UniversalHubs.Host`, `.Client` | `Shiny.UniversalHubs` + `Shiny.UniversalHubs.BluetoothLE` (+ `.Http`, `.Multipeer`, `.Nearby`) |
| `namespace Shiny.BluetoothLE.Hubs` | `namespace Shiny.UniversalHubs` |
| `[BleHubClient]`, `BleHub<T>` | `[UniversalHubContract]`, `UniversalHub<T>` (`OnConnectedAsync(HubConnection)`) |
| `AddBleHubServer`, `AddHub<THub>(characteristic, mdnsType, o => ...)` | `AddUniversalServer(s => s.AddHub<THub>("name", h => h.UseBluetoothLE(service, characteristic).UseHttp(type)))` |
| `AddBleHubClient<T>`, `AddUniversalHubClient<T>(characteristic, mdnsType, ...)` | `AddUniversalHubClient<T>("name", o => o.UseBluetoothLE(service, characteristic).UseHttp(type))` |
| `IBleHubClient<T>`, `IBleHubConnection`, `IBleHubSerializer`, `BleHubException`, `BleHubRemoteException`, `IBleHubMediaChannel` | `IUniversalHubClient<T>`, `IHubConnection`, `IHubSerializer`, `HubException`, `HubRemoteException`, `HubMedia` (returned by a hub method) |
| `HubTransports` flags | transport types: `host.Start<BleHostTransport>()`, `HubConnectOptions.Prefer<HttpClientTransport>()` |
| `HubHostInfo.Ble` / `.Http` / `.Multipeer` / `.Nearby` | `host.Endpoint<BleHubEndpoint>()`, `host.IsSeenOver<HttpClientTransport>()` |
| `connection.Ble` / `.Http` / `.Multipeer` / `.Nearby` | `connection.Peripheral()`, `connection.HttpContext()`, `connection.MultipeerPeer()`, `connection.NearbyPeer()` |
| one BLE service for every hub | a service per hub, `advertise:` flag, 16/32-bit UUIDs |
| HTTP over a Switchboard (SSE + POST, file and media routes) | a WebSocket per hub connection (`UseHttp`), or SSE + POST (`UseHttpSse`), everything in-band |
| `SBH0xx` diagnostics | `SUH0xx` |

## Sample

`samples/Sample` (MAUI: Android, iOS) and `samples/Sample.MacOS` (AppKit) are a tic-tac-toe game and an always-on chat
with calls, hosting and joining over every transport. The **Transports** page turns each transport on and off for hosting
and connecting, and **Solo** runs one alone both ways, so each can be tested on its own. The **Members' club** is a hub for
paired devices only, with a button for each guard and limit: signing in as a guest, member or admin, permissions, a call
limit, a client stream, compression, a log written by a filter, and forgetting a paired device.

```
dotnet build samples/Sample -f net11.0-android -t:Run
dotnet build samples/Sample -f net11.0-ios -t:Run
dotnet build samples/Sample.MacOS -t:Run
```

`samples/Sample.Mesh` (MAUI: Android, iOS) is the mesh: a room every phone running it posts to, the nodes it has heard
from and how far away they are, and, per node, a private note, a ping that comes back with an answer, a file and a
best-effort stream - each crossing whatever phones lie between. Run it on three phones in a line to see a relay.

```
dotnet build samples/Sample.Mesh -f net11.0-android -t:Run
dotnet build samples/Sample.Mesh -f net11.0-ios -t:Run
```

`samples/Sample.Game` (MAUI: Android, iOS) is a small arena over Wi-Fi: one phone hosts, the others join, and everyone
collects gems. It shows the round trip and how old the state on screen is.

```
dotnet build samples/Sample.Game -f net11.0-android -t:Run
dotnet build samples/Sample.Game -f net11.0-ios -t:Run
```

## Commercial Support

Shipping this to production? [ShinySoft Technologies](https://shinysoft.biz), the company that builds and maintains the Shiny libraries, offers priority issue response, support agreements, architecture reviews and private office hours. See [Commercial Support](https://shinylib.net/foundation/support/?utm_source=github&utm_medium=readme#commercial-support) or [get in touch](https://shinysoft.biz/contact?utm_source=github&utm_medium=readme). Community support through GitHub issues and discussions stays free.
