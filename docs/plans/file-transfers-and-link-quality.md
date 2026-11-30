# Plan: Bluetooth file transfers, then link quality

Status: proposed, 2026-11-28. File transfers come first - they're broken on Apple hosts today. Link quality (signal
strength and latency) follows.

## Part 1 - Bluetooth file transfers and media channels

### Where things stand

Found on hardware (Mac ↔ iPhone 15 Pro, Shiny 7.2.0):

1. **Fixed, unreleased (Shiny repo, uncommitted):** `BleHostingManager.OpenL2Cap` on Apple handed every incoming L2CAP
   channel to every published server. The hubs publish two (files on PSM 192, media on PSM 193), so each read the
   other's bytes: a media channel's open frame was eaten by the file server, a file request by the media server. Each
   server now takes only channels for its own PSM, and `PublishL2Cap` is serialized (its callback can't tell two
   publishes apart). Tested on hardware through a local `7.2.1-local.1` package: the file request now reaches the file
   server.
2. **Still broken - a sent file reaches 100% and then fails.** iPhone → Mac: the Mac's `ReceiveBody` stalled part way
   ("No L2CAP data received within 00:00:30"); the phone's own error was lost with its log.
3. **Still broken - the media (call) channel won't open.** The connecting side's `OpenL2CapChannel` fails with
   CoreBluetooth's `Unknown error`, while the host sees a channel arrive and times out waiting for its open frame.
   Happens in both directions.
4. **Slow link.** The Mac's GATT link reports ATT MTU 23 (asked for 517), so hub frames are 20 bytes.

### 1.1 Confirm why a file stops at 100%

Hypothesis: the sender counts a byte as sent when CoreBluetooth has *queued* it (`SendBody` reports after
`channel.Write`, which on Apple returns once the `NSOutputStream` accepts the bytes - its own comment says it "only
promises the bytes are queued"). It then waits for the receiver's `Ack` under the same `IdleTimeout` (30 s). If the
queue takes longer than that to drain over the air, the sender gives up and closes, and the receiver is left mid-body.

- Repro on hardware with the sender's log intact: the **Mac** joins the iPhone's chat over Bluetooth and sends a photo.
  The Mac's Debug log now has timestamps (`samples/Sample.MacOS/MauiProgram.cs`), so it shows when 100% was reached,
  when the send failed, and with what.
- Reproduce it without hardware in `shiny/tests/Shiny.BluetoothLE.Common.Tests/L2CapFileTransferTests.cs`: a fake
  channel whose `Write` completes at once but delivers to the peer slowly (a queue drained on a timer). A body that
  takes longer than `IdleTimeout` to drain must still succeed. Today it should fail the same way the devices do.

If the hypothesis is wrong, the repro shows where the bytes go missing instead; the plan below changes accordingly.

### 1.2 Fix the file protocol (Shiny.BluetoothLE.Common)

Make the sender's progress and timeout follow what the receiver has *received*, not what was queued:

- The receiver sends a progress frame back every N bytes / every `ProgressInterval` during the body (a new
  `L2CapOpCode`, e.g. `Received(bytes)`). The sender's `IdleTimeout` then means "nothing acknowledged for 30 s", and
  its progress reports acknowledged bytes - so 100% means *arrived*.
- Compatibility: an older receiver never sends it. Negotiate it (a flag in the request / reply) and keep today's
  behaviour with an old peer, or bump the L2CAP file protocol version if it has one.
- Cheaper interim if needed: wait for the final `Ack` with a timeout that allows for what's still queued (estimated
  from the measured throughput) instead of a flat `IdleTimeout`.
- Tests: the slow-drain test from 1.1, a stall mid-body (fails within `IdleTimeout` of the last acknowledgement), and
  an old-peer case.

### 1.3 The media channel's `Unknown error`

- Repro in both directions on hardware with the PSM fix in place; capture the `NSError` code and domain, not only
  `LocalizedDescription` (log it in `Peripheral_L2Cap.cs` on Apple and macOS).
- Suspects to rule out, in order:
  - Opening the media channel straight after the GATT handshake while the file channel is also opening: the client
    opens the media channel the moment the chat page appears, and Shiny serializes opens per peripheral but not
    against the link coming up. Try a short delay / retry in `FrameClientTransport.OpenMediaChannel`.
  - The host seeing the channel while the client's CoreBluetooth reports failure suggests the client's open callback
    is matched to the wrong attempt - check the `x.Channel == null || x.Channel.Psm == psm` filter in
    `Peripheral_L2Cap.cs`: an error callback carries no channel, so any open's error completes the current one.
  - Compare with nRF Connect (AGENTS.md "Verifying on hardware") to separate "the OS can't" from "the library doesn't".
- Fix where it lands (Shiny or `FrameClientTransport`), with a test where the code allows.

### 1.4 The ATT MTU of 23

- Check when Shiny's macOS `Peripheral` reads the MTU (`maximumWriteValueLength`) - before the exchange completes it
  reports the minimum. Re-read after connect / on the first write. Hub frames are sized from it, so this directly
  limits chat speed over Bluetooth.

### 1.5 Ship it

**Done (2026-11-29):** Shiny 7.2.1 shipped with the L2CAP fixes (PSM routing, publish serialization, `Received`
progress frames - non-blocking, channel release on dispose); the hubs use it (`ShinyVersion` 7.2.1).

1. Shiny: commit the L2CAP fixes, release 7.2.1.
2. Hubs: bump `ShinyVersion` to 7.2.1, run both suites, re-test on hardware (photo both ways, call both ways, Solo
   Bluetooth on the Transports page).
3. Release note on the hubs side only if a hubs change was needed (the Shiny fix is Shiny's note).

Until then, test builds use the local packages without touching the repo:
`-p:ShinyVersion=7.2.1-local.1 -p:RestoreAdditionalProjectSources=$HOME/.nuget/local-feeds/shiny`
(build, then pack: `dotnet build <project> -c Release -p:Version=7.2.1-local.N` and `dotnet pack <project> -c Release --no-build
-p:Version=7.2.1-local.N -o ~/.nuget/local-feeds/shiny` - **`dotnet pack` alone packed stale platform builds**, so check the
package's iOS DLL has the change before testing with it - for the seven
packages the samples use: Core, BluetoothLE.Common, BluetoothLE, BluetoothLE.Hosting, Geofencing, Notifications,
Hosting.Maui).

## Part 2 - Link quality: signal strength and latency

**Status: 2.1, 2.2 and 2.4 built (3.1.0); 2.3 (host-side latency) not started.** One change from below:
`ReadSignalStrength` lives on the connection (`IHubConnectionTransport`, `IHubConnection`), not on `IHubClientTransport`.
A transport serves many connections, so only the connection knows which link to read.

### What each transport can report

| Transport | Signal strength | Latency |
|---|---|---|
| Bluetooth LE | Yes - discovery (`BleHubEndpoint.Rssi`) and connected (`IPeripheral.ReadRssi`) | Yes |
| HTTP (Wi-Fi) | No - nothing to the peer; the device's own link to the router needs an iOS entitlement + location and says little about the connection | Yes |
| Multipeer | No - not exposed by Apple | Yes |
| Nearby | No - not exposed by Google | Yes |

Signal strength is a Bluetooth number; latency works everywhere and is what games need.

### 2.1 Signal strength (client)

- `HubEndpoint.SignalStrength` (`int?`, dBm, null by default); `BleHubEndpoint` returns `Rssi`. Gives
  `host.SignalStrength` at discovery the same way on every transport.
- `IHubClientTransport.ReadSignalStrength(CancellationToken)` as a default interface method returning `null`, so
  existing third-party transports compile and report "unknown". `BleClientTransport` implements it with `ReadRssi` on
  the connected peripheral.
- `IUniversalHubClient.ReadSignalStrength()` forwards to the transport carrying the connection (null when none).
- On demand only - a connected RSSI read costs radio time; the app polls when it shows it.

### 2.2 Latency (client, core)

- Wire: a ping / pong on each wire, all additive:
  - BLE: new `FrameKind` values (never renumber existing ones).
  - Peer links (HTTP, Multipeer, Nearby): new `PeerMessageKind` values.
- Compatibility: today an older BLE host answers an unknown kind with an `Error` frame, and an older peer-link host
  ignores it. So the host announces support in its handshake reply - an optional field on `HandshakeAck` /
  `PeerHandshakeReply` (additive, no version bump per AGENTS.md) - and a client never pings a host that didn't.
- Answered by the transport-free cores (`HubRuntime` / `PeerHostSession`'s dispatch) with no hub code involved.
- API: `client.Latency` (`TimeSpan?`, latest round trip), `LatencyChanged`, `MeasureLatency(CancellationToken)` on
  demand, and an opt-in interval at registration, `o.MeasureLatency(TimeSpan.FromSeconds(2))` - off by default
  (pinging a 20-byte-frame Bluetooth link isn't free). Pings stop while `Reconnecting`.
- Ordering: pongs travel with other messages, so latency includes queueing behind pushes - that is the latency a game
  sees, and the docs should say so.

### 2.3 Host side (later, if wanted)

The host pinging each client, with `HubConnection.Latency`, so a game host sees who lags. Same wire messages in the
other direction; deferred until the client side is in.

### 2.4 Tests, docs, sample

- Tests (`tests/Shiny.UniversalHubs.Tests`, `tests/Shiny.UniversalHubs.BluetoothLE.Tests`): ping round trip on every
  transport fake; a host that doesn't announce support is never pinged; periodic measuring stops on disconnect and
  pauses while reconnecting; `SignalStrength` / `ReadSignalStrength` null on transports without it and the BLE value
  with it.
- README, skill (`SKILL.md` trigger keywords + `reference/api-reference.md`), docs site (client page, how-it-works
  wire tables, custom-transports page for the new default method), release note under the next `### x.y.z - TBD`.
- Sample: the chat screen shows the link, e.g. "🔵 −62 dBm · 48 ms" / "📶 12 ms".

## Part 3 - Automated tests for every transport

**Built (2026-11-28, uncommitted):** the scenarios (`tests/Shiny.UniversalHubs.Scenarios`, 19 scenarios), `ScenarioTests`
running them against the HTTP, Multipeer and Nearby fakes in CI (55 cases, green), the device-test app (iOS, Android,
AppKit macOS - all three build) and the runner (preflight, build, install, launch, mDNS agent lookup, matrix, JUnit) -
see `tests/Shiny.UniversalHubs.DeviceTests/readme.md`. Verified so far: the macOS head starts and reports all four
transports through DevFlow; the full-matrix preflight fails (exit 2) naming the missing devices and blocked cells. Not
yet run end to end - that needs the iPhone connected (3.3), then Android.

Still to do in Part 3:

- A Bluetooth fake that carries a whole connection (GATT link + L2CAP) so `ScenarioTests` covers Bluetooth in CI too -
  today's `FakeBleManager` peripheral can't connect.
- The fakes' platform behaviour from Part 1 (a channel whose writes return before the bytes arrive).
- HTTP over real loopback sockets in CI.
- Resume after a dropped link as a scenario (needs a way to drop a real link on demand).

Today each transport is tested against an in-memory fake (`FakeHostingManager`, `Shiny.Net.HttpServer.Testing`,
`FakeMultipeerNetwork`, `FakeNearbyNetwork`). That proves the hub logic but nothing about radios, the OS or Shiny's
platform code - none of the bugs in Part 1 could have shown up there. Part 3 adds tests on real devices, driven by MAUI
DevFlow, across iPhone, Android and Mac, that **fail when a device they need isn't there**.

### 3.1 Write the scenarios once

One transport-agnostic scenario library - "connect", "upload 5 MB", "open a media channel and send 100 packets each
way" - with a host side and a client side, written against `IUniversalHubHost` / `IUniversalHubClient<T>` only. It runs
in two places:

- **CI, every push:** against each transport's fake, in `tests/Shiny.UniversalHubs.Tests`. Every transport gets the
  same coverage instead of whatever its own test file has. The fakes gain the platform behaviour found in Part 1, e.g.
  a channel whose writes return before the bytes arrive (the 100% failure).
- **Devices:** the same scenarios inside the device-test app (3.2), over real radios.

HTTP can also run in CI over real loopback sockets and a real WebSocket client, not only the in-memory transport.

### 3.2 The device-test app and runner

Modelled on Shiny's `tests/Shiny.DeviceTests` (a MAUI app + a console runner + shared contracts, controlled through the
DevFlow agent), but built for two-sided tests:

- `tests/Shiny.UniversalHubs.DeviceTests` - one MAUI app, three heads: `-ios`, `-android`, and `-macos` on the
  maui-labs AppKit backend (DevFlow supports it - maui-labs has `DevFlow.Sample.MacOS`). **Decided: AppKit, no Mac
  Catalyst head.** Nearby has no Catalyst build, `samples/Sample.MacOS` is AppKit too, and a second Mac head on the same
  Mac would add nothing over Bluetooth (one radio - a device can't reach its own advertisement). Like
  `samples/Sample.MacOS`, the AppKit head avoids MAUI's static Essentials and registers Shiny's macOS BLE stacks itself. It references the libraries
  by project (and the generator as an analyzer), registers a hub with every transport, and exposes a DevFlow extension:
  `host` (start these hubs on this transport), `client` (run this scenario against that host), `status`, `results`,
  `reset`.
- `tests/Shiny.UniversalHubs.DeviceTests.Runner` - a console app that builds, installs and launches the heads,
  orchestrates both sides of every case (unlike Shiny's runner, where the device under test calls a peer, this one
  drives host and client directly so it can assert on both - e.g. the host's `FileTransferred` and progress events),
  and writes JUnit.
- `Microsoft.Maui.DevFlow.Agent` at `$(MauiLabsVersion)` (already pinned for the macOS backend). Agent ports apart from
  Shiny's 9301-9303 so both suites can run: iOS 9311, macOS 9312, Android 9313 (`adb forward`).
- Not in `Build.slnf`, like the samples; built and run by the runner.

### 3.3 First milestone: the macOS head, Wi-Fi and Multipeer

Start with the AppKit head and the iPhone, over the two transports that don't wait on Part 1's Bluetooth fixes:

| Pair | HTTP | Multipeer |
|---|---|---|
| iPhone ↔ Mac | ✓ | ✓ |

- Both directions, every scenario in 3.5 - files and media channels included, since HTTP and Multipeer carry them
  in-band over the peer link, not over L2CAP.
- This proves the harness end to end (preflight, DevFlow control of both heads, two-sided assertions, JUnit) before
  Bluetooth, Nearby and Android join.
- A no-phone smoke run for HTTP: two instances of the AppKit head on the one Mac (mDNS and loopback work between
  processes). Whether Multipeer finds a peer in another process on the same Mac is unverified - try it here; if it
  works, it joins the smoke run.

Bluetooth and Nearby cells follow once Part 1's fixes ship; Android after that.

### 3.4 The device matrix - and failing when a device is missing

Every pair runs every transport they share, in **both directions** (each side hosts once):

| Pair | Bluetooth LE | HTTP | Multipeer | Nearby |
|---|---|---|---|---|
| iPhone ↔ Mac | ✓ | ✓ | ✓ | ✓ |
| Android ↔ Mac | ✓ | ✓ | - | ✓ |
| iPhone ↔ Android | ✓ | ✓ | - | ✓ |

- **Preflight, before building anything:** the runner checks every device the requested matrix needs - the iPhone
  (`xcrun devicectl list devices`: connected, developer mode on), the Android phone (`adb devices`: state `device`,
  Google Play services present), the Mac (Bluetooth on) - and, after launch, that each DevFlow agent answers and that
  HTTP's two devices share a network. Anything missing is a **failure**, with a message naming the device and the
  matrix cells it blocks. Never a skip.
- **Narrowing is explicit:** `--pairs iphone-mac --transports ble` runs part of the matrix on purpose; the JUnit output
  records which matrix ran, so a narrowed run can't pass for a full one.
- **Permissions:** pre-grant what the OS allows (`adb shell pm grant` for Bluetooth scan / connect / advertise, nearby
  Wi-Fi devices, location). What it doesn't (iOS Bluetooth, local network) is checked through the agent; a missing
  grant fails preflight with "grant Bluetooth to the test app on <device>" instead of hanging on a prompt. Alerts that
  do appear are dismissed through DevFlow, as Shiny's runner does.
- **Device identities** live outside the repo: environment variables or a git-ignored `tests/devices.local.json`
  (iPhone UDID, Android serial).

### 3.5 Scenarios per pair, transport and direction

- **Discovery:** the client finds the host with the right `HostId`; neither side lists itself.
- **Hub calls:** handshake, invoke, pushes arrive in order, stream, cancel, rename.
- **Files:** upload and download at 10 KB, 1 MB and 5 MB; progress reaches 100% only once the bytes have arrived; the
  host raises progress and `FileTransferred`; a refused transfer fails with the host's reason.
- **Media channels:** open, 100 packets each way, close - alongside a file transfer on the same host (the two-server
  case from Part 1).
- **Disconnects:** client leaves, host disconnects, resume after a dropped link (forced by disabling the transport).
- **Link quality** once Part 2 lands: latency is measured on every transport; Bluetooth reports signal strength.
- **Throughput** recorded per cell (not asserted), so a regression shows in the JUnit history.

Generous per-transport timeouts and `WaitFor` polling, never fixed sleeps (AGENTS.md).

### 3.6 Android

- A **physical** phone: AGENTS.md already rules out emulators for Bluetooth, and Nearby needs real radios and Google
  Play services. Emulators are not in the matrix.
- `adb` on the PATH (`~/Library/Android/sdk/platform-tools` - not on it on this Mac today).
- Android 12+ runtime permissions (`BLUETOOTH_SCAN`, `BLUETOOTH_CONNECT`, `BLUETOOTH_ADVERTISE`,
  `NEARBY_WIFI_DEVICES`) granted by the runner.

### 3.7 Where it runs

- Locally: `tests/device-tests.sh` (all of the matrix by default) on a Mac with the phones plugged in. AGENTS.md's
  "Verifying on hardware" section points at it.
- CI: GitHub's hosted macOS runners have no Bluetooth and no phones, so device tests need a **self-hosted runner** (a
  Mac with an iPhone and an Android phone attached) if they are to run automatically - e.g. on release tags.

### 3.8 Shiny's side

Shiny's own `tests/Shiny.DeviceTests` BLE suite gets the regression for its part of Part 1: two L2CAP servers on one
Apple host, each receiving only its own channels.

### Decisions to make

- ~~Release-blocking~~ - **decided: a release needs a full-matrix run** (all three devices); everyday runs narrow with
  flags as usual.
- Self-hosted CI runner now, or local runs before releases first?

## Part 4 - Bluetooth: one L2CAP link per device, carrying the peer-link protocol

**Status: built (3.1.0).** As designed below, with one change: the client doesn't handshake over GATT first. Each hub
service has a readable link record (`BleLinkProtocol.CharacteristicUuid`: version, PSM, secure), so the handshake, like
everything else, goes over the link, and GATT carries only discovery and that read. The link's channels reuse
`WebSocketPeerConnection` (moved into the core) as their message pipe. The two-direction case is decided: two devices
hosting each other keep two links, one per role pair, which can't collide because each is its own L2CAP channel. Covered
by `BleLinkTests`, `BleLinkMuxTests` and every shared scenario over Bluetooth in `ScenarioTests`. Device matrix: pending.

### Why

A central has **one** LE link to a device, and the OS APIs are stingier than the spec about L2CAP channels over it:
CoreBluetooth refuses a second channel to a PSM that is still connected ("L2CAP PSM already connected"), and an Apple
peripheral manager only accepts connections on the first PSM it publishes (Shiny 7.2.2 works around that with a manager
per server). Today each hub client on a device opens its own channels: the file channel is now shared per device
(BleConnectionTracker, `TwoHubs.FilesOnOneDevice`), but **media channels are still one per hub connection** - two hub
clients on one host each opening media will collide. And every hub call still crosses GATT in ATT-sized frames (20 to
512 bytes), which is what limits Bluetooth for games.

HTTP, Multipeer and Nearby don't have this problem: one link per peer carries the peer-link session (`PeerHostSession`,
`PeerProtocol`) with calls, files and media multiplexed per hub connection. Bluetooth should do the same.

### Design

- **GATT finds and bootstraps; L2CAP carries.** Discovery and the handshake stay on GATT (as today, so older peers and
  devices without L2CAP keep working). The handshake reply offers a **link PSM**; a client that supports it opens one
  L2CAP channel per device and runs the **peer-link protocol** over it - the session the other three transports already
  use, through an `IPeerConnection` over an L2CAP stream (like `WebSocketPeerConnection`: messages framed, files in-band).
- **One per device, for every hub.** The link is shared by every hub client in the app on that device (a refcount, as
  BleConnectionTracker does for the GATT connection and file channel); each hub connection is a session on it. Calls,
  pushes, streams, files and media all multiplex by hub connection - media for any number of hubs, one PSM.
- **Negotiated, never assumed.** An additive field in the BLE handshake reply (`LinkPsm`) and a flag in the client's
  handshake - no `FrameCodec.ProtocolVersion` bump: a peer that doesn't know it keeps using GATT frames and the separate
  file / media PSMs. Fallback to GATT when the channel won't open (Android before API 29, a refusal, a drop mid-session).
- **Resume.** The GATT link and the L2CAP channel can drop separately: a dropped channel falls back to GATT frames and
  reopens; a dropped GATT link resumes the way it does today, then reopens the channel.
- **Both directions.** Two devices that each host and visit each other end up with two LE links (one per role pair);
  decide whether to fold them into one session (as Nearby does - `TwoDevicesHostingEachOtherShareOneConnection`) or keep
  two and make sure their channels don't collide.

### Wins

- Multiple hubs' media on one device works; one PSM per device; no reliance on the per-manager workaround.
- Hub calls at L2CAP throughput and latency instead of GATT frames - the large win for games, and where Part 2's
  latency ping belongs (the ping rides the same link).
- Bluetooth runs the same tested session code as the peer links instead of its own frame session.

### Work

1. `L2CapPeerConnection : IPeerConnection` (framing, in-band files - mirror `WebSocketPeerConnection`), with tests over
   `FakeL2CapLink`.
2. Host: publish the link PSM, accept channels into `PeerHostSession`; handshake field.
3. Client: open / share the link per device, sessions per hub client, fallback to GATT frames.
4. Resume across GATT / L2CAP drops; the two-direction decision.
5. Scenarios: two hubs' media on one device, calls over the link vs over GATT (latency metric), fallback when the link
   PSM is refused. Device matrix: every Bluetooth cell.
6. Docs: wire tables (handshake field), how-it-works, release note.

## Order of work

1. 1.1 - confirm the 100% failure (hardware repro + Shiny test).
2. 3.1 - the shared scenarios against the fakes, with the slow-delivery channel: the file fix then lands with a
   failing test turned green.
3. 3.2 / 3.3 - the device-test app (AppKit head first) and runner; iPhone ↔ Mac over HTTP and Multipeer.
4. 1.2 - fix the file protocol in Shiny.
5. 1.3 / 1.4 - media channel and MTU; Bluetooth and Nearby cells join the matrix.
6. 3.6 - Android joins the matrix.
7. 1.5 - Shiny 7.2.1, hubs bump, full device-matrix run.
8. 2.1 and 2.2 - signal strength and latency, client side, with their scenarios added to 3.5.
9. 2.3 - host-side latency, if wanted.
10. Part 4 - the Bluetooth L2CAP peer link, with the latency ping (2.2) riding it.
