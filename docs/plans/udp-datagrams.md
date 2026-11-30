# Plan: UDP datagrams for media channels and unreliable messages

Status: proposed, 2026-11-30. One phase: the UDP datagram path, used both by media channels and by hub methods and
events marked `[Unreliable]`.

## Goal

Live media and high-rate game state (positions, inputs, aim) are hurt by TCP: one lost packet on Wi-Fi holds back
everything queued behind it until the retransmit arrives - the 100-300 ms freeze, then everyone jumps. Over UDP the
lost packet is skipped and the next one replaces it.

UDP is **a choice, never a requirement**. Not every client or platform has it (a browser / WASM client, a client
reached through a tunnel, a network that blocks it, BLE, Nearby). Every feature here works without it, over the
reliable link it already uses; UDP only improves the worst case where both sides and the network allow it.

## What it is not

- **Not a new transport.** No `UdpHostTransport`, nothing changes in how hubs pick transports or clients order them.
  The hub connection itself - handshake, calls with results, streams, pushes, groups, files, disconnect - stays on the
  WebSocket. Only media packets and `[Unreliable]` messages move to UDP.
- **Not reliable UDP.** No retransmits, no congestion control. Anything that must arrive stays on the reliable link.
- **Not broadcast / multicast.** One datagram per client, unicast. Multicast needs Apple's multicast entitlement and an
  Android multicast lock, and doesn't fit a connection per client.

## Where it applies

| Transport | UDP datagrams | `[Unreliable]` / `preferUnreliable` |
| --- | --- | --- |
| HTTP | Yes, when both sides enable it and the probe succeeds | Sent as datagrams; reliable otherwise |
| Multipeer | Not in this plan (MCSession's unreliable send mode is a natural follow-up) | Reliable |
| Nearby | No | Reliable |
| BLE | No | Reliable |

Reliable delivery satisfies everything `[Unreliable]` promises, so it is always a valid fallback.

## Design

### Negotiation - the same pattern as `PeerHandshakeReply.Ping`

Additive optional fields; no `PeerProtocol.Version` bump. An old peer on either side never sees UDP.

- `HubHandshake` gains `bool Datagrams = false`: the client can use a datagram path. Set by `PeerHubTransport` only
  when the client transport says so (`HttpClientTransport`, UDP enabled, a usable cipher, not through a tunnel).
- `PeerHandshakeReply` gains an init-only `PeerDatagrams? Datagrams`: `{ int Port, string Token, byte[] Key, int
  MaxPayload }`, present only when the client asked and the host transport offers it. Older hosts leave it out.
- The client then probes (below). Until the probe succeeds, and whenever the path is down, everything goes over the
  WebSocket.

The datagram path belongs to the **connection**, not to a channel: one socket, one token, one key, one probe. Media
channels and `[Unreliable]` messages share it.

### Host side

- `HttpTransportOptions.Datagrams` (off by default): `Enabled`, `Port` (0 = any; the port goes in the reply, not the
  mDNS TXT), `MaxPayload` (default 1100 bytes after headers, safe under a 1280 IPv6 / typical Wi-Fi MTU).
- `HttpHostTransport` binds one `UdpClient` (IPv4 + IPv6 dual mode) when started, shared by every hub it serves. A
  failed bind logs a warning and leaves datagrams off: the host still serves everything, it just never offers UDP.
- Incoming datagrams are routed by token to the `PeerHostSession` that issued it. The session learns the client's
  endpoint from the first authenticated datagram and updates it when it changes (Wi-Fi roaming, NAT rebinding). A
  datagram that doesn't authenticate is dropped without a reply.
- `PeerHostSession` gets an `IPeerDatagramPath?` beside its `IPeerConnection` - null on Multipeer, Nearby and HTTP
  without UDP.

### Client side

- `HttpClientTransport` option `UseDatagrams` (default on: it only takes effect against a host that offers it).
- After the handshake reply: open a `UdpClient` to the server's address (the WebSocket's host, the reply's port) and
  send probes every 100 ms for up to 1 s. A probe the host echoes back means the path is up. No echo: stay on the
  WebSocket and don't retry for this connection's life (a later resume probes again).
- Keepalive: a probe every 2 s while idle keeps NAT mappings open. No authenticated datagram from the host for 6 s
  (while the hub connection is still up) marks the path down: sends move back to the WebSocket with no gap, probing
  restarts with backoff. Both sides track the state; the host only sends datagrams to a client it has heard from
  recently.
- A resumed connection (`PeerResume`) gets a fresh token and key in the new reply and probes again.

### The datagram wire

```
[u8 version = 1][u32 token id][u64 nonce counter][ciphertext][16-byte tag]

plaintext:
[u8 kind][...]
  1  Probe        [u32 probe id]                       echoed back by the host as-is
  2  MediaPacket  [bytes]                              one media packet
  3  Unreliable   [u32 sequence][u16 name length][name][payload]   one [Unreliable] call or event
```

- **Encrypted and authenticated, always.** The WebSocket may be TLS; a plaintext side channel would undo that and let
  anyone on the Wi-Fi inject game moves. The key comes in the handshake reply (over the WebSocket). AES-GCM, or
  ChaCha20-Poly1305 where AES-GCM isn't supported; each direction uses its own nonce space (a direction bit in the
  nonce). A side with neither cipher (`IsSupported` false) never offers or asks for datagrams - one more case of "UDP
  is a choice".
- Replay: the receiver keeps a sliding window (64 nonces) and drops repeats and anything older than the window.
- Kinds are versioned with the datagram format's own version byte, and never renumbered (a new wire, listed in
  AGENTS.md beside the others).

### Media channels

- `OpenMediaChannel(bool preferUnreliable = false, CancellationToken ...)` on `IHubProxy` / `UniversalHubClient` and the
  host's equivalent. `MediaOpen` carries an optional payload `PeerMediaOpen(bool Unreliable)`; the host's
  `MediaOpened` reply carries whether it agreed. An old host ignores the payload and replies empty: reliable.
- `IHubMediaChannel` gains `bool IsReliable { get; }` and an `IsReliableChanged` event (or `IObservable<bool>`), since a
  channel moves back to the WebSocket when the path goes down, and up again when it recovers. Signalling that must
  arrive belongs on hub calls, not on an unreliable media channel - documented.
- `PeerMediaChannel`'s `send` delegate picks the path per packet: datagram path up and the channel agreed → datagram;
  otherwise `MediaPacket` over the WebSocket. Receiving takes both: packets from either path go into the same inbox.
- Packet size: a media channel that may go over UDP is limited to `min(MediaMaxPacketSize, MaxPayload)`. The channel's
  `MaxPacketSize` reports that, fixed for its life, so the app doesn't see it change on fallback.
- `MediaClose` always goes over the WebSocket.

### `[Unreliable]` hub methods and events

```csharp
[UniversalHubContract]
public interface IArenaHub
{
    Task<JoinResult> Join(string name);             // reliable, as today

    [Unreliable]
    Task UpdatePosition(Vector2 pos, float rot);     // client → host, may be dropped

    [Unreliable]
    event Action<string, Vector2, float> PlayerMoved;  // host → clients, may be dropped
}
```

- `UnreliableAttribute` in `Core/` (`AttributeTargets.Method | AttributeTargets.Event`).
- Semantics, documented in the attribute's XML doc, the readme and the skill:
  - **May be lost.** Never duplicated (replay window).
  - **Latest wins.** Each method / event carries a per-connection, per-name sequence; the receiver drops anything not
    newer than the last one it raised for that name. Out-of-order arrivals are dropped, not reordered.
  - **Outside the push ordering.** `[Unreliable]` pushes are not ordered against reliable pushes - the one exception to
    "client pushes raised one at a time in order" (AGENTS.md ordering rule updated). They are still raised one at a
    time, never concurrently with another push.
  - **The client-side call completes when the message is handed off** - there's no result and no host exception comes
    back. An exception thrown by the hub method is logged on the host and dropped.
  - **Size:** the serialized arguments plus the name must fit `MaxPayload`. Over that, it goes over the reliable link
    (counted in a metric / logged at Debug), so a large one isn't lost silently and isn't an error either.
- Without a datagram path the same message goes as an ordinary `Invoke` / `Push` over the reliable link, still
  fire-and-forget, still under latest-wins on the receiver (so behaviour doesn't change shape between paths).
- Wire: on the reliable link, `[Unreliable]` calls use the existing `Invoke` with `id = 0` (no completion expected) and
  pushes use `Push` - nothing new on the peer link. The host must accept `Invoke` with `id = 0` as fire-and-forget
  (today's hosts would answer id 0's completion, which the client ignores - check and test against an older host).
- BLE: the same `id = 0` fire-and-forget over frames, so `[Unreliable]` costs one less round trip there too.

### Source generator

- Model: a `bool Unreliable` on method and event models (records, equatable).
- Proxy: an `[Unreliable]` method is emitted as a fire-and-forget send (`HubProxy.SendUnreliable(name, args)`), the
  arguments serialized with their static types as today.
- Push senders: `Clients.All.PlayerMoved(...)` / `Clients.Group("arena").PlayerMoved(...)` emit
  `PushUnreliable(name, args)`; the host fans it out per client, datagram or reliable per client's path.
- Dispatcher: an `[Unreliable]` method is dispatched like a `Task` method with no completion sent.
- Diagnostics (each with a `GeneratorTests` case, the skill and the docs contracts page):
  - **SUH010** `[Unreliable]` method must return `Task` (not `Task<T>`, `IAsyncEnumerable<T>`, `ValueTask<T>`).
  - **SUH011** `[Unreliable]` method can't take a `CancellationToken` that flows to the host, or file / stream
    parameters (whatever the generator otherwise allows that can't fit one datagram).
  - No diagnostic for a contract served only by transports without datagrams: reliable is a valid outcome there.

## Public API summary

- Host: `HttpTransportOptions.Datagrams { Enabled, Port, MaxPayload }`.
- Client: `HttpClientTransport` `UseDatagrams`; `UniversalHubClient.DatagramsActive` (bool + change notification) for
  diagnostics and UI.
- Media: `OpenMediaChannel(preferUnreliable: true)`, `IHubMediaChannel.IsReliable` + change notification.
- Contracts: `[Unreliable]` on methods and events.
- Dynamic hubs: `hub.Clients.All.SendUnreliable("Name", args)` and the client's equivalent, same rules.

## Tests

No hardware, no network (both suites):

- **Fake datagram path** beside the in-memory WebSocket in `Shiny.UniversalHubs.Tests`: a pair of in-memory endpoints
  with knobs to drop a fraction, drop everything (blocked), reorder, duplicate, and go down / up mid-session.
- Negotiation: both sides on → datagrams used; host off, client off, old host (no field), old client (no field), no
  cipher on one side, through a tunnel → reliable, and everything still works.
- Probe: blocked path → falls back within the probe window; path going down mid-session → sends move to the
  WebSocket with nothing reported lost beyond what was in flight; recovery → back to datagrams.
- Security: a datagram with a wrong token, a bad tag, a replayed nonce, or from a stale session is dropped; another
  client's token can't inject into this one.
- Media: `preferUnreliable` channel over datagrams, its `IsReliable` changing on fallback, packet size limit, close
  always arriving.
- `[Unreliable]`: latest-wins drops older sequences; duplicates never raised twice; a reliable push and an unreliable
  push - reliable ones stay ordered among themselves; oversize message falls back to reliable; a throwing hub method
  doesn't affect the client; group fan-out with a mix of datagram and reliable clients.
- Resume: a resumed connection gets a new token and probes again; the old token stops working.
- BLE suite: `[Unreliable]` over frames is fire-and-forget (no completion frame), dispatcher and proxy generation.
- `GeneratorTests`: SUH010 and SUH011.
- **ScenarioCatalog**: "unreliable updates arrive and latest wins" and "unreliable media channel carries packets"
  - written so they pass on every transport (reliable is a valid outcome), plus an HTTP-only check that datagrams were
  actually used where the fake allows it. Then they run on the device matrix too, which is the real test: UDP between
  an iPhone, an Android device and a Mac on real Wi-Fi.

Run the probe / fallback tests in a `--no-build` loop a few times before calling them done; use `WaitFor`, no sleeps.

## Platform notes

- **iOS / macOS:** local network permission is already requested for HTTP and covers unicast UDP. No multicast
  entitlement needed. Check `AesGcm.IsSupported` / `ChaCha20Poly1305.IsSupported` on each head early - the plan relies
  on at least one being there; if not, those heads simply don't offer datagrams.
- **Android:** UDP on Wi-Fi needs nothing beyond the `INTERNET` permission the HTTP transport already has.
- **Tunnels:** quick tunnels carry HTTP only. A client connected through a tunnel never asks for datagrams (and if it
  did, the probe would fail and it would fall back).
- **Firewalls:** a Mac host with the application firewall on prompts once for incoming connections, as for HTTP.

## Docs and release

- `README.md`: a short section - "UDP for live media and game state (optional)" - with the contract example and the
  fallback rule in one sentence.
- Skill (`SKILL.md` + `reference/api-reference.md`): `[Unreliable]`, `preferUnreliable`, `IsReliable`, `Datagrams`
  options, SUH010 and SUH011; trigger keywords: UDP, unreliable, datagram, latency, real-time game.
- Docs site: a new page `universalhubs/udp.mdx` (sidebar under Universal Hubs), updates to the media channels and
  contracts pages, diagnostics list.
- AGENTS.md: the datagram wire added to the versioned wires; the ordering rule's `[Unreliable]` exception.
- Release notes: `<RN type="feature">` under `### <version> - TBD`.
- Sample: the game is turn-based, so add a small real-time demo (e.g. shared cursors / "touch the dot") on the
  Transports page that shows whether datagrams are active and the measured update rate. No release note for it.

## Order of work

1. Datagram wire, crypto, replay window, unit tests for the codec.
2. Host socket and token routing in `HttpHostTransport`; client socket, probe, keepalive, fallback state in
   `HttpClientTransport`; the fake datagram path.
3. Handshake fields and `IPeerDatagramPath` through `PeerHostSession` / `PeerHubTransport`; negotiation tests.
4. Media channels over the path; `IsReliable`.
5. `UnreliableAttribute`, generator (proxy, dispatcher, push senders, diagnostics), fire-and-forget `Invoke id 0`,
   latest-wins on both sides; BLE frames.
6. Scenarios, samples (iOS, Android, macOS builds), docs, skill, readme.
7. Device matrix run over HTTP on real Wi-Fi, including a network that blocks UDP (a phone hotspot with client isolation
   or a firewall rule on the Mac) to see the fallback on hardware.

## Decisions to make

- `preferUnreliable` per channel (as written) or a client-wide default as well.
- Whether latest-wins is always on for `[Unreliable]`, or a second mode (`[Unreliable(Ordering.None)]`) that raises every
  arrival - useful for inputs where each one matters but late ones don't.
- Whether an oversize `[Unreliable]` message falls back to reliable (as written) or throws, so the developer notices.
- Datagrams on by default on the host once it's proven on the device matrix, or always opt-in.
