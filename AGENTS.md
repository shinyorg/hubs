# Shiny.UniversalHubs — Working Notes

**SignalR-style hubs over transports.** A hub is written once and served over the transports it picks - Bluetooth LE,
HTTP (a WebSocket per hub connection, mDNS, tunnels), Apple's MultipeerConnectivity, Google's Nearby Connections, or a
transport someone writes. Every client shares the hub's groups and pushes, whichever way it connected.

Shiny.BluetoothLE.Hubs (the BLE-only product, once a separate repo - its history is in `~/Desktop/dev/blehubs`) no longer
exists on its own: its hubs, generator, files and media are the core here, and BLE is one transport package.

- **Related repos:** httpserver (`~/Desktop/dev/httpserver`), consumed from NuGet. Versions are in
  `Directory.Packages.props`.
- **Docs:** `README.md` is every package's NuGet readme. The design detail lives on the docs site
  (https://shinylib.net/universalhubs/).

## Layout

- `src/Shiny.UniversalHubs` (net11.0, no platform code): the core.
  - `Core/`: `HubDevice` (the device a connection comes from, `Context.Device`; transports answer `GetFeature(typeof(HubDevice))`),
    arguments, serializer (`IHubSerializer`, `JsonHubSerializer`), exceptions, `HubDisconnect`, protocol
    options, file types, `Protocol/` (BLE frame codec, chunking, handshake records).
  - `Host/`: `HubRuntime` (the transport-free hub core), `HubContext`, `IHubEndpoint` / `IHubPeerChannel`, dispatchers.
  - `Client/`: `HubProxy` (base of the generated proxies), `HubClientProtocol`, `IHubConnectionTransport`.
  - `Universal/Host/`: `UniversalHubHost`, `IHubTransport`, `AddUniversalServer` builders, `UniversalHub<T>`,
    `HubConnection`, dynamic hubs, `PeerHostSession` (the peer-link session HTTP, Multipeer and Nearby share),
    `HubAccept.cs` (the acceptor: `IHubAcceptor`, `HubAcceptContext`, `HubAcceptResult`, and `HubAcceptance`, which
    runs it for the transports with its timeout).
  - `Universal/Client/`: `UniversalHubClient`, `IHubClientTransport`, priority / prefer / allow, runtime enable/disable,
    dynamic hub clients, `PeerHubTransport`.
  - Root: `PeerProtocol`, `PeerLink` (`IPeerConnection`), `UniversalHubProtocol`, `WebSocketPeerConnection` (the peer
    link over any message pipe: a WebSocket, or a channel of the Bluetooth L2CAP link).
  - `Lanes/`: files (`HubFile`), media (`HubMedia`, rooms in `HubMediaRooms.cs`) and client streams (`HubStreamLane`) beside
    the calls. `HubLanes` is a connection's lanes, `HubLane` one of them: credit, resume, and calls that outlive the link
    (`HubLaneMessageKind.Call` / `Reply`). All of it is transport-free: a transport passes `HubLaneMessage`s on
    (`Lanes` / `SendLane` / `LaneReceived`), peer links as `PeerMessageKind` 0x71-0x77, GATT as `FrameKind.Lane`.
    The API before it (`EnableFileTransfers`, `UploadFile`, `EnableMediaChannels`, `OpenMediaChannel`) is gone in v4; its
    wire values stay reserved: `PeerMessageKind` 0x50-0x52 and 0x60-0x63, `WebSocketPeerConnection` kinds 2-5,
    `NearbyFrameKind` 0x20, the Nearby bridge's event 8.
  - `HubDiagnostics.cs`: the ActivitySource, the trace a call carries (`Outgoing` / `Incoming` / `ReadTrace`), and
    `HubMetrics`, every instrument on one Meter - the container's `IMeterFactory`'s (registered in `AddHubCore`), or
    `HubMetrics.Shared`. Hosts, clients, links and lanes take theirs from their services; a new instrument goes there, and
    never on two Meters (tags: hub, method, transport, outcome, reason - never a connection or user).
    `Host/CallGate.cs`: each client's place in line for calls and streams; a transport that runs calls in the background
    takes the slot in arrival order first (`HubRuntime.QueueCall`).
  - `PeerSendQueue.cs`: what a link sends next (lanes for control, state, reliable messages and files) and `FlightWindow`,
    how much it lets out before the other side has read it. `Core/HubDelivery.cs` is the attribute that picks a lane.
  - Packs the generator into `analyzers/dotnet/cs`.
- `src/Shiny.UniversalHubs.MessagePack` (net11.0): `MessagePackHubSerializer`, on MessagePack's `DefaultAot` options only.
- `src/Shiny.UniversalHubs.SourceGenerators` (netstandard2.0, not packed on its own): proxies, dispatchers, pushes.
- `src/Shiny.UniversalHubs.BluetoothLE` (`PlatformTargetFrameworks`): `BleHostTransport` (a GATT service per service
  UUID, advertising, the L2CAP link), `FrameHostSession`,
  `BleClientTransport` / `FrameClientTransport` (scanning, GATT link), `Link/BleLink.cs` (the L2CAP link: one L2CAP channel
  per device, a logical channel per hub connection, each a `WebSocketPeerConnection` carrying the peer-link session),
  `BleUuid` / `BleAdvertisement` (short UUIDs, the 31-byte budget), the platform `#if` registrations.
- `src/Shiny.UniversalHubs.Http` (`PlatformTargetFrameworks`): `HttpHostTransport` / `HttpClientTransport` (a WebSocket
  per hub connection) and `HttpSseHostTransport` / `HttpSseClientTransport` (no WebSockets: Server-Sent Events down,
  POSTs up), all over the core's `WebSocketPeerConnection`. `HttpHubServer` is what the two host transports share (the
  HttpServer's routes and lifetime, one mDNS advertisement per service type), `HttpHubDialer` what the clients share.
  With `HttpTransportOptions.ExternalServer` the app owns the server: no HttpServer, routes or mDNS are registered, and
  the app hands requests to the public `HttpHostTransport.AcceptAsync` (its properties become `HostProperties`), and,
  for hubs served without WebSockets too, to `HttpSseHostTransport.OpenAsync` / `PostAsync` / `HangUpAsync`. The
  client must stay browser-safe (Blazor WebAssembly): no mDNS, keep-alive setting or custom invoker in a browser.
  The WebSocket client falls back to SSE with `FallbackToServerSentEvents`. With `Http2` it asks for WebSockets over
  HTTP/2 (RFC 8441) through one `SocketsHttpHandler` every hub client shares (`HttpHubSockets`), so a host's connections
  are streams on one TCP connection; a host that refuses (Shiny.Net.HttpServer only upgrades HTTP/1.1) is remembered and
  reached over HTTP/1.1. ASP.NET Core's route answers `CONNECT` for it. This replaces the HttpServer Switchboard.
- `src/Shiny.UniversalHubs.AspNetCore` (net11.0, `Microsoft.AspNetCore.App`): hubs as ASP.NET Core endpoints.
  `AspNetCoreHostTransport` (WebSockets) and `AspNetCoreSseHostTransport` (SSE + POSTs) speak the HTTP transports' wire, so
  `HttpClientTransport` / `HttpSseClientTransport` connect unchanged; their `DisplayName`s are the wire's (`HTTP`,
  `HTTP (SSE)`), their types their own. `app.MapUniversalHubs()` routes them with RequestDelegates (no binding by
  reflection) and returns the group for `.RequireAuthorization()`. `AspNetCoreHubServer` is what both share (origins, the
  acceptor with ASP.NET Core's `HttpContext` as evidence, the size limit); the request's `User` is the session's
  ClaimsPrincipal. `AspNetCoreHubLifetime` starts the hubs with the app and stops them in `StoppingAsync`, before Kestrel
  waits on open requests. No mDNS, no tunnels. The origin rule and the SSE POST body reader are the core's
  (`Universal/Host/HubWebOrigins.cs`), shared with `.Http`.
- `src/Shiny.UniversalHubs.Multipeer`: Multipeer, host and client. Everything but `Platforms/Apple/AppleMultipeerLink.cs`
  is plain .NET behind `IMultipeerLink`.
- `src/Shiny.UniversalHubs.Nearby`: Nearby. `NearbyLink` (channels, framing) is plain .NET behind `INearbyRadio`;
  the radios are `Platforms/Android` (Google Play services) and `Platforms/Apple` (`[LibraryImport]` into the bridge).
- `src/Shiny.UniversalHubs.Mesh` (net11.0, no platform code): the mesh on top of the hubs. `server.Mesh<TContract, TNode>(name, ...)`
  adds the link hub (`MeshLinkHub` over the internal `IMeshLink` contract, its own binary `MeshHubSerializer`) and registers
  `MeshRuntime` (`IMesh`); it leaves `HostId` to the app (a dialer learns the node id, proven, at Hello). Transports are added
  through the core's `ITwoWayTransportBuilder`. Each link is an ordinary hub connection, dialed through
  `IUniversalHubClientFactory<IMeshLink>` (`OutboundMeshLink`) or taken by the hub (`InboundMeshLink`); Hello / Join prove
  both keys. `MeshContract.cs`, `MeshNode.cs` and `MeshProxy.cs` are what apps and generated code see. `MeshRuntime.cs` is links
  and the receive pipeline, `.Delivery` acks / retries / keys, `.Calls` requests and running the app's node. `MeshChannel.cs` is
  one call's lanes (the core's `HubLanes`, `LosesPackets`) over the mesh. `MeshState.cs` has the dedup cache, catch-up store,
  ordering and routes, `MeshSeal.cs` the encryption. Every envelope is signed (`MeshIdentity`, ECDSA P-256; node id = start of the
  key's SHA-256); relays change only Ttl, Hops and Attempt. What is for one node is sealed (a new message kind must be too):
  check the signature, open it, and only then mark it handled and ack it.
- `src/Shiny.UniversalHubs.Games` (net11.0, no platform code): games. `server.AddGame<TGame>` registers `GameHost<TGame>` as the
  hub's `IHubInstances` (`Host/HubInstances.cs`, the core's seam for hubs that outlive a call). A `Match` is one `HubGame`, its
  `GameLoop` (a synchronization context: ticks, calls and lifecycle in one queue) and its `HubScope` (whom `Clients` and
  `Groups` reach). A match is picked by the handshake property `$match` and its code read with the internal call `$match`, so
  there is no wire change. `client.Clock` (`Core/HubClock.cs`) is in the core; `Core/DeviceClock.cs` is the raw clock it reads.
- `native/ShinyNearbyBridge`: Google's NearbyConnections Swift package behind `@_cdecl` C functions. `build.sh` makes
  `build/ios` and `build/macos` xcframeworks; run it before building the Nearby package or a sample for iOS / macOS.
  Its folder must not be named `nearby` (SwiftPM takes it for Google's package and reports a cycle).
- `tests/Shiny.UniversalHubs.BluetoothLE.Tests`: the hub core and the BLE transport - the generated proxy against a real
  `HubRuntime` through an in-memory frame link, the real `BleHostTransport` against `FakeHostingManager`, per-hub
  services and advertising, codecs and generator diagnostics.
- `tests/Shiny.UniversalHubs.Tests`: the real host and client over `Shiny.Net.HttpServer.Testing`'s in-memory transport
  (HTTP / WebSocket), over `FakeMultipeerNetwork` and `FakeNearbyNetwork`, custom transports, priority, serializers,
  dynamic hubs, the client factory, the mesh (`MeshTests` over `FakeMeshAir`: many Multipeer devices in one process,
  with the test deciding who is in range of whom), and `ScenarioTests` (every shared scenario against each transport's fake, and ASP.NET Core on Kestrel over loopback - Bluetooth too, through the
  BLE tests' `FakeHostingManager` and `FakeBlePeripheral`, linked in).
  `HostileInputTests` and `HostileMeshTests` are the attacks: every decoder against damaged input, and recorded conversations
  replayed corrupted against a live host and a live client. `HOSTILE_ROUNDS=800 HOSTILE_SEED=5` on the test exe runs more; do
  that after touching a decoder or a receive path. The fake radios keep what escapes a callback in `Escaped`.
- `tests/Shiny.UniversalHubs.Browser` (Blazor WebAssembly) and `.Browser.Host`: the browser check, HTTP only. The app
  connects by URL with `HttpClientTransport` and is published trimmed (trim warnings and CA1416 are errors); the host
  builds its own HttpServer, serves the app and mounts the hub with `HttpHostTransport.AcceptAsync`
  (`HttpTransportOptions.ExternalServer`), then runs the page in a headless Chromium browser. `tests/browser-test.sh`
  runs it all. Not in `Build.slnf` (it needs a browser); run it after changing the HTTP client or the core client.
- `tests/Shiny.UniversalHubs.AotTests`: a plain exe published with Native AOT and run by `tests/aot-test.sh` - every
  scenario over every transport (HTTP, SSE and ASP.NET Core on a real loopback socket, the rest on the fakes), a mesh and a game. Not in
  `Build.slnf`; CI and releases run the script.
- `tests/Shiny.UniversalHubs.Benchmarks`: the game benchmark (`tests/benchmark.sh`, about 45 seconds): 8 players over
  loopback WebSockets through `NetworkLink`, a TCP relay that counts bytes and can delay, narrow or stall. `classic` runs the
  contract without delivery modes, `game` runs it as a `HubGame`, `allocations` lists what is allocated. Not in
  `Build.slnf` or CI; run it before and after changing the send or dispatch path.
- `tests/Shiny.UniversalHubs.Scenarios`: the transport-agnostic scenarios - `ScenarioHub` and the client checks in
  `ScenarioCatalog` - run in CI against the fakes and on devices by the device tests.
- `tests/Shiny.UniversalHubs.DeviceTests` (iOS, Android), `.MacOS` (AppKit), `.Runner`, `.Shared`: the device-test app
  and its runner, driven through MAUI DevFlow - the scenario matrix over real radios
  (`tests/Shiny.UniversalHubs.DeviceTests/readme.md`). Not in `Build.slnf`.
- `skills/shiny-universal-hubs`: the published Claude Code skill. `skills/shiny-ble-hubs` is a short migration pointer
  for people with old Shiny.BluetoothLE.Hubs code.
- `samples/Sample`: MAUI, iOS and Android - a game, a chat, calls (`samples/Sample/Calls`, app code over media
  channels), and the **Transports** page (`Services/TransportDriver.cs`): host and client switches per transport and
  Solo, so each transport can be tested on its own. The members' club (`Services/ClubSetup.cs`, `ClubHost.cs`,
  `Hub/ClubHub.cs`) has pairing, a demo sign-in, `[HubRequires]`, a filter, call limits, a client stream, compression and
  metrics; `ClubSetup` is its registration on phones and the Mac.
- `samples/Sample.MacOS`: the same app on macOS (maui-labs AppKit). It links all of `samples/Sample`, so code there must
  compile for macOS too: no MAUI `MainThread` (inject Shiny's `IPlatform`). Only `MauiProgram` and the app delegate are
  Mac-only, and it registers Shiny's macOS BLE stacks itself. Build it with `--no-incremental` after editing
  `samples/Sample`: incremental builds can skip the linked files.
- `samples/Sample.Game`: MAUI, iOS and Android - a real-time arena over HTTP. `Services/ArenaGame.cs` is the match,
  `Services/ArenaApp.cs` the client.
- `samples/Sample.Mesh`: MAUI, iOS and Android - the mesh on its own. `Services/ChatNode.cs` is the contract
  and the node, `Services/MeshApp.cs` the state and the calls; pages are the room, the nodes and a node.

## Rules

- **Hub logic lives in the core; transports carry it.** A transport reaches a hub only through the seams
  (`IHubBinding.Endpoint` / `IHubEndpoint`, `IHubPeerChannel` on the host; `HubClientContext.Connect` /
  `IHubConnectionTransport` on the client). A feature that needs hub behavior goes into the core, with its tests.
- **A transport's type is its identity.** Hubs pick transports by type, the host starts and stops them by type, clients
  order and filter them by type. No transport registry, no names-as-keys. Transports a platform lacks report
  `IsSupported = false` and are skipped quietly, so one registration works in a cross-platform app. First-party
  transports use the core's internals through `InternalsVisibleTo`; anything a third-party transport needs must be public.
- **A hub's name is its key on every transport** (HTTP path, mDNS / Multipeer / Nearby lists, peer handshake). BLE keys
  by characteristic. Dynamic hubs are keyed by name too.
- **100% AOT, no reflection.** Attributes are instructions to the source generator, never read at runtime. In `src`, AOT
  and trim warnings and the reflection APIs in `src/BannedSymbols.txt` fail the build; never suppress them. Every new
  feature gets a check in `tests/Shiny.UniversalHubs.AotTests`. Dispatch, proxies and pushes come from the generator; arguments are serialized one
  by one with their static type through `IHubSerializer`. New public generics that DI constructs need
  `[DynamicallyAccessedMembers]`.
- **Targets.** The core is `net11.0`. `.BluetoothLE` and `.Http` multi-target `PlatformTargetFrameworks` (`net11.0`,
  `-android`, `-ios`, `-maccatalyst`); BLE keeps platform code to its `#if` registration blocks. Multipeer targets
  `net11.0`, `-ios`, `-maccatalyst`, `-macos` (CI installs the `macos` workload); its only platform code is the Apple
  link. Nearby targets `net11.0`, `-android`, `-ios`, `-macos`; its iOS / macOS builds are binding projects (an empty
  `ApiDefinition.cs`) so the SDK packs the xcframework; Android references Shiny.Core and lifts
  `Xamarin.AndroidX.Fragment.Ktx` to 1.9 (Google Play services' `androidx.fragment` 1.9 absorbed it).
- **Registration is one call per side.** `AddUniversalServer(server => ...)` once, `AddUniversalHubClient<T>("name", ...)`
  per contract. New settings go on the builders or options. Registration mistakes throw at registration.
- **BLE advertisement budget.** Hubs may have their own service UUIDs, but every `advertise: true` service must fit one
  31-byte advertisement (3 bytes of flags, a field per UUID size). Registration throws when it doesn't; never let it
  silently truncate.
- **Hubs are foreground only.** No background BLE: no auto-connect, no state restoration.
- **Five versioned wires.** A breaking change bumps the version and the handshake refuses mismatches; additive optional
  fields don't bump. Hub methods and events travel by name, so renaming one breaks deployed clients.
  - BLE: `FrameCodec.ProtocolVersion` and the `FrameKind` values. Never renumber a `FrameKind`.
  - Pairing, over both: `SecureLink`'s messages and labels.
  - Lanes, over both: `HubLaneMessageKind` values (never renumber), their payloads, and `HubLaneHandle`, the JSON in the
    argument's place.
  - Peer links (HTTP, Multipeer, Nearby, the Bluetooth L2CAP link): `PeerProtocol.Version` - the message layout,
    `PeerMessageKind` values (never renumber), the control records, Multipeer's advertisement keys and invitation context
    (`MultipeerProtocol.EncodeInvitation`: the hub name, then the app's bytes - additive: older hosts ignore it, older
    clients send none), Nearby's endpoint
    info and frames (`NearbyFrameKind`, never renumber), and `WebSocketPeerConnection`'s frame kinds. Method and event
    names travel as numbers once the handshake reply has listed them (`PeerHandshakeReply.Names`). The L2CAP link's
    own framing (`BleLinkFrameKind`, never renumber) and its GATT record (`BleLinkProtocol.CharacteristicUuid`) carry
    `BleLinkProtocol.Version`: a client only uses a link record of its version, and the host refuses an `Open` of
    another with `Close`.
  - Traces: `PeerMessageKind.Traced` (0x1A: the call's own kind and 25 bytes of trace after the name) and
    `FrameKind.TracedInvoke` / `TracedStreamInvoke` (0x1A / 0x1B: the trace first in the payload), announced by
    `PeerHandshakeReply.Traces` / `HandshakeAck.Traces`.
  - Additive handshake flags (`HandshakeAck.Ping`, `HandshakeAck.Lanes`, `HandshakeAck.Traces`, `PeerHandshakeReply.Ping`, `PeerHandshakeReply.Traces`) say what an older host can't do; a client
    never sends what the host didn't announce. The other way round, `HandshakeInfo.ClientCalls` / `HubHandshake.ClientCalls`
    say the client answers client calls; the host never calls a client that didn't.
  - HTTP: `UniversalHubProtocol.Version` - the WebSocket and SSE routes and the mDNS TXT keys (`sse` lists the SSE hubs).
  - Resumes are signed (`HubResumeProof.cs`): the handshake's `ResumeKey`, then `ResumeChallenge` / `ResumeProof`. The core
    refuses a keyed connection without its proof, whatever the transport did. Browsers send no key. A refused resume's
    reason text is read by clients (`HubResumeRefusal`): `HubRuntime.EndedByHost` and the sign-in refusals can't change.
  - Compression (`HubCompression`, `hub.Compress<T>`): offered in the handshake (`Compression`), agreed by `CompressFrom` in the
    reply, marked by the high bit of the kind on both wires - so kinds stay below 0x80. The size limit is on the unpacked data.
    Deflate only: .NET has no Brotli in a browser.
  - Serializers: names travel in the handshake (`Serializers`, best first; `Serializer` is the first, for older hosts) and
    the host names its pick in the reply. `HubSerializers` holds the order (transport, hub, app, JSON). A connection's
    format never changes, resumes included: read and write with `HostPeer.Serializer` / the proxy `Connection`'s, never the
    hub's. `HubArgumentWriter` holds values and encodes at send, before anything awaits.
  - Mesh: `MeshProtocol.Version` - the link hub's contract (`IMeshLink`, methods by name), `MeshEnvelopeCodec`'s layout, what
    is signed and sealed (`MeshProtocol.SignedBytes`, `SealContext`, `ProofBytes`, the `shiny-mesh-*` labels in `MeshSeal`),
    `MeshRequest`'s layout and `MeshKind` values (never renumber). Checked at Hello / Join, with the serializer's name. App
    methods are names: renaming one breaks older nodes. `BleUuid.FromName` can't change either: deployed nodes find each other by it.
- **Transport-free cores.** `HubRuntime` (host) and `HubClientProtocol` / `HubProxy.ConnectExternal` (client) don't know
  about any transport. Keep logic in the cores, testable without hardware.
- **Who gets in is decided before a session exists, by one acceptor** (`server.Accept(...)` / `IHubAcceptor`). Every
  transport asks it (through `UniversalHubHost.Acceptance`) at the earliest point it can still say no, with what it can
  vouch for as typed evidence (`HttpContext` - Shiny.Net.HttpServer's, or ASP.NET Core's on `.AspNetCore` -, `MultipeerAcceptEvidence`, `NearbyAcceptEvidence`, `BleAcceptEvidence`,
  read with `context.HttpContext()` / `.Multipeer()` / `.Nearby()` / `.BluetoothLE()`): HTTP and SSE on the request
  before the upgrade (also for `AcceptAsync`, whose own properties win on a clash), Multipeer before answering the
  invitation (or in MCSession's certificate check with `VerifyCertificates`), Nearby per device before accepting its
  connection (Apple: at the bridge's verification step, where the code is known) and again once its sessions here have
  closed, BLE at each hub handshake (GATT and the L2CAP link). A resume asks again. Accepted `HostProperties` reach the
  handshake (`HandshakeInfo.HostProperties`); `ValidateClient` still runs after. Without an acceptor nothing may change -
  keep the no-acceptor path synchronous where it was. Report only what a platform really knows (BLE `Bonded` is
  Android-only, `Encrypted` only for a secure Android L2CAP link; the rest is null). A new transport asks the acceptor
  too. `Host/BleSecurity.cs` is the one BLE platform `#if` outside the registration blocks (Android bond state).
- **Signing in** (`Host/HubRuntime.SignIn.cs`, `Core/HubAccessToken.cs`): after the acceptor, before ValidateClient. A client
  transport gets the token from `HandshakeInfo.Tokens.Get(isEncrypted)`, which refuses an open link; a link says so with
  `IPeerConnection.IsEncrypted`. Renewal is the client call `$token`, so it needs nothing of a transport. Records holding a token
  override `ToString`: never log one.
- **Filters and permissions** (`Host/HubFilter.cs`, `Host/HubPermissions.cs`): around the method in `HubRuntime.Run` / `RunStream`,
  inside the call's scope. `HubRuntime.Filters` is null without any, and that path must stay as it was. A filter never makes a
  call succeed that its method didn't. `[HubRequires]` is read by the generator into `IHubDispatcher.Requires`; the check is the
  first filter. A `[HubRequires]` that would be ignored has to be SUH016. Library hubs (the mesh's link hub) are `IsInternal`:
  the app's filters don't see them.
- **Games run on one loop.** Whatever touches a `HubGame` goes through its `Match`, never straight from a transport's thread. What a
  tick sends is held (`IHoldsSends`) and must be released on every path out of the tick. A game's calls go through `Match.Run`,
  hundreds a second: check allocations with `tests/benchmark.sh game`.
- **Pairing** (`Pairing/`): `NoiseHandshake` is Noise XX over .NET's P-256, AES-GCM and SHA-256; `SecureLink` runs it, compares
  the code and is then the pipe under a second `WebSocketPeerConnection`, all in `PeerMessageKind.Secure` messages on any
  `IPeerConnection` (`FramePipe` is one over GATT, in `FrameKind.Peer` frames). The host's `PeerHostSession` switches its
  `connection` to the inside one; nothing outside is taken after that. The core refuses `RequirePairing` and a resume from another
  device by `HubRuntime.DeviceOf(channel)`. Never hand-write a primitive, never fall back to an open link, never ask a person on a
  resume. Any change to the messages or what goes into the code changes the `shiny-hub-*-1` labels, and needs a review.
- **Only a `HubException`'s message reaches a client.** Everything else goes through `Relayable`: logged under an id, and the
  client gets the id. Any new place that answers a peer with an exception uses it.
- **What another device sends is never trusted.** A decoder refuses with `HubProtocolException` (or `JsonException`), nothing else.
  No length, count or line is believed before its data is there, and everything held for a peer has a limit. Nothing may be thrown
  out of a receive callback (`IPeerConnectionHandler.Received`, `OnFrame`): under it is native code, so it would end the app.
  A new message kind, transport or record joins `HostileInputTests`.
- **Disconnect is cooperative** (iOS peripherals can't drop a central). Host-side disconnects send a `Disconnect` frame
  over BLE and a `Disconnect` message over the peer link (HTTP, Multipeer, Nearby).
- **Ordering:** whole messages per peer under a lock; client pushes raised one at a time in order; a client is
  registered and `OnConnectedAsync` has run before the handshake reply; `Context.Abort()` takes effect after the reply;
  a client call goes out under the peer's send lock, after the pushes made before it, and is never replayed on resume.
- **Code style:** no `continue` (filter with `Where`, or nest), no `goto`, no object construction inside an `if`
  condition.

### Source generator

- Incremental, with equatable models (`EquatableArray`, records only, no symbols in models).
- Projects inside this repo that declare hubs or contracts (tests, samples) reference it with
  `OutputItemType="Analyzer" ReferenceOutputAssembly="false"`: project references don't carry analyzers the way the
  package does.
- It looks for `[UniversalHubContract]` and `UniversalHub<T>`, and skips referenced contracts whose assembly already has
  its proxy.
- New user-facing mistakes get an `SUH0xx` diagnostic plus a `GeneratorTests` case, documented in the
  `shiny-universal-hubs` skill and the docs site's contracts page.

## Required updates for EVERY fix & feature

A change is not "done" until these are in sync:

1. **Readme**: `README.md` is every package's NuGet readme.
2. **Tests**: every behavior change gets a test in `tests/Shiny.UniversalHubs.BluetoothLE.Tests` (core, BLE) or
   `tests/Shiny.UniversalHubs.Tests` (HTTP, peer links, transports, client).
3. **Skills** (`skills/shiny-universal-hubs/SKILL.md` + `reference/api-reference.md`): update the trigger keywords when
   a new public API is introduced. Skills sync to `shinyorg/skills` (plugin `shiny`) through
   `.github/workflows/sync-skills.yml` when a release ships. The docs site lists them in
   `src/content/docs/foundation/ai-skills.mdx` and `src/components/AiSkill.astro`.
4. **Docs site** (`~/Desktop/dev/documentation`, Astro / Starlight):
   - **Universal Hubs** (https://shinylib.net/universalhubs/): `src/content/docs/universalhubs/*.mdx`.
   - **Release notes**: `universalhubs/release-notes.mdx`, with `<RN type="feature|enhancement|fix|chore">`
     (optional `breaking`, `platform`), grouped `## v<major>` → `### <version> - <date>`. Use `### <version> - TBD` for
     unreleased work.
   - **Menu**: the **Universal Hubs** node in `src/sidebar-topics.mjs`; the homepage entry in
     `src/data/libraryCatalog.ts` (its `label` must match the sidebar).
   - The old `/blehubs/` pages redirect to Universal Hubs in `astro.config.mjs`; moving or renaming a page needs a
     redirect there too.
   - Run `npm run build` in the docs repo after changes, because MDX errors only surface at build time.

**Never write a release note for a sample-app fix.** Release notes describe the shipped libraries. Changes confined to
`samples/` get no note.

## Tests

Both must stay green, and run without hardware or a network:

```
dotnet test --project tests/Shiny.UniversalHubs.BluetoothLE.Tests
dotnet test --project tests/Shiny.UniversalHubs.Tests
```

xunit v3 4.x runs on Microsoft.Testing.Platform: `global.json` opts `dotnet test` into it, so a project is named with
`--project` (a bare path is refused), and options go straight after it (`-c Release --no-build`).

The AOT check (`tests/aot-test.sh`) publishes and runs the AOT test app: any AOT or trim warning fails it. CI runs it.

The browser check (`tests/browser-test.sh`) needs Chrome, Edge or Chromium; it isn't part of CI.

Run timing-sensitive tests a few times before calling them done (`--no-build` loop). Use `WaitFor` polling, never
fixed sleeps.

A check every transport should pass goes in `ScenarioCatalog` (`tests/Shiny.UniversalHubs.Scenarios`): it then runs
against every fake in CI and on every cell of the device matrix.

## Verifying on hardware

Unit tests prove nothing about radios or real networks. BLE needs **two physical devices**: the iOS simulator has no
Bluetooth and Android emulators are unreliable.

- **The device matrix** (`tests/device-tests.sh`, see `tests/Shiny.UniversalHubs.DeviceTests/readme.md`): every shared
  scenario over every transport, iPhone ↔ Android ↔ Mac, both directions. It fails when a device it needs isn't
  attached; narrow it on purpose with `--devices` / `--pairs` / `--transports` / `--filter`. **A release needs a
  full-matrix run.**
- **By hand:** run the sample on two devices and use its Transports page to Solo each transport in turn, in both
  directions.

When BLE misbehaves, compare against a generic tool (nRF Connect) to separate "the OS can't" from "the library
doesn't".

## Build & release

- **Branches and versions**: `main` is the released line and `v4` is where 4.0 is built (`v1` is left as it is). 3.3.0 is
  skipped: don't tag a release from `main` until v4 is merged - the mesh API on it gets replaced. Versions come from git tags,
  not the repo: there is no `version.json` / Nerdbank.GitVersioning. Untagged builds are `0.0.0-dev`
  (`Directory.Build.props`); every package shares every version. **A version never carries the git commit hash**: no
  `-g<hash>` package suffix and no `+<hash>` metadata (`IncludeSourceRevisionInInformationalVersion=false`). Keep it
  that way.
- **Releasing**: push a `vX.Y.Z` (or `vX.Y.Z-beta.1`) tag on a `main` commit, or run the **Release** workflow by hand
  with a version (it creates the tag). `release.yml` builds the Nearby bridge, builds `Build.slnf` with
  `-p:Version=<tag>`, runs both test suites, pushes every package to NuGet (trusted publishing through OIDC) and creates
  a GitHub release with generated notes. A `-suffix` makes it a prerelease. nuget.org's trusted-publishing policy must
  list this repo for every package, including the new `Shiny.UniversalHubs.BluetoothLE` and `Shiny.UniversalHubs.Http`.
  When you tag a stable version, promote the `### <version> - TBD` heading in the release notes to the release date.
  Betas never appear in the release notes: a beta tag leaves the heading at `### X.Y.Z - TBD`.
- **Retired packages**: `Shiny.BluetoothLE.Hubs`, `.Host`, `.Client` and `Shiny.UniversalHubs.Host`, `.Client` are no
  longer built. Deprecate them on nuget.org, pointing at `Shiny.UniversalHubs` (a manual step).
- **CI**: `ci.yml` builds and tests every push / PR to `main` the way a release does (macOS runner, Nearby bridge
  cached on its sources, `Build.slnf` in Release packing to `artifacts/`, both test suites) and publishes nothing. Its
  runner and toolchain pins (.NET SDK, Xcode) match `release.yml`: bump them together. **The samples are not built in
  CI**, so build them locally after API changes (`-f net11.0-ios`, `-f net11.0-android`, `Sample.MacOS`, and `Sample.Mesh` and `Sample.Game` for iOS and Android). Every
  package the libraries and tests use must be on nuget.org, or restore fails.
- **Package icon**: `nuget.png` packs as `icon.png` for every package.
- **Skill sync**: `skills/` syncs to `shinyorg/skills` only as the last job of a release (`release.yml` calls
  `sync-skills.yml`), so the published skills always match a shipped version. It opens a PR on branch
  `update-skills-hubs` and needs the `SKILLS_REPO_TOKEN` secret. Run **Sync Skills** by hand to re-sync without
  releasing.

## Blog posts (only when explicitly requested)

Do **not** write blog posts automatically as part of a fix or feature. Write them **only when the user asks**:
1. A docs-site post first (`~/Desktop/dev/documentation`, no hero image), with `<NugetBadge name="..." />` for the
   package it is about.
2. Then a personal-blog adaptation (`~/Desktop/dev/blog`): first-person, and a hero SVG is required
   (`src/assets/<slug>-hero.svg`).
