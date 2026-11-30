# Device tests

The shared scenarios (`tests/Shiny.UniversalHubs.Scenarios`) over real radios, on an iPhone, an Android phone and a
Mac. In CI the same scenarios run against each transport's fake (`ScenarioTests` in `tests/Shiny.UniversalHubs.Tests`);
these prove the radios, the operating systems and Shiny's platform code, which no fake can.

| Project | What it is |
|---|---|
| `tests/Shiny.UniversalHubs.Scenarios` | The scenario hub (`ScenarioHub`) and the client-side checks. Plain `net11.0`. |
| `tests/Shiny.UniversalHubs.DeviceTests` | The app's iOS and Android heads. `App/` is shared with the macOS head. |
| `tests/Shiny.UniversalHubs.DeviceTests.MacOS` | The app's macOS head (maui-labs AppKit). |
| `tests/Shiny.UniversalHubs.DeviceTests.Runner` | Console app: preflight, build, install, launch, run every cell, JUnit. |
| `tests/Shiny.UniversalHubs.DeviceTests.Shared` | The runner ↔ app wire contracts, linked into both. |

None of the device-test projects are in `Build.slnf`, so CI doesn't build them.

## How it works

Every copy of the app hosts the scenario hub over every transport it has, all the time, and can run scenarios as a
client against another copy. The runner drives both through the MAUI DevFlow agent (extension
`org.shiny.universalhubs.devicetests`; agent ports iOS 9311, macOS 9312, Android 9313):

```
 Runner (Mac)                                 app on device A (host)        app on device B (client)
 GET  /info   ─────────────────────────────▶  HostId, name, transports
 POST /run {transport, A's HostId / name} ─────────────────────────────────▶ runs the scenarios against A
 GET  /status (poll, print, JUnit)        ◀───────────────────────────────── results, logs, metrics
```

**Watching a run.** The runner shows the scenario in progress, its elapsed time and its step ("connecting",
"uploading 37% (1.8 of 5.0 MB, 30 KB/s)") on one line rewritten in place, or as a line every 15 seconds when its output
is redirected. Each app's screen shows the same: a **Hosting** panel (the clients connected and the last thing the host
saw - a connection, a transfer's percent) and a **Client** panel (the run, the current scenario with a ticking timer and
its step). A status poll that fails doesn't end a cell: the runner gives up only when a device stays silent for 2
minutes, and then cancels that device's run.

**Logs.** Each app's log for the run lands in `artifacts/device-tests/logs/<platform>.log` (`--logs` to move it).
Android's is logcat and the Mac's is its stdout, streamed as they run. The iPhone's console can't be streamed (attached
to devicectl's console the app isn't seen over Bluetooth), so the app keeps its own log in memory (the newest 50,000
lines) and the runner fetches it through the agent (`GET /log?since=n`) once the app is reached, after every cell and
at the end.

A scenario checks both sides over the hub itself - `DescribeFile` returns the host's size and SHA-256 of an upload,
`WaitForTransfer` whether the host raised `FileTransferred`, `LastDisconnect` how the host saw a client leave.

## The matrix

The default run is the **full matrix**: every pair of iPhone, Android and Mac, every transport the pair shares, in both
directions (each side hosts once) - 20 cells.

| Pair | Bluetooth LE | HTTP (WebSocket) | HTTP (SSE) | Multipeer |
|---|---|---|---|---|
| iPhone ↔ Mac | ✓ | ✓ | ✓ | ✓ |
| Android ↔ Mac | ✓ | ✓ | ✓ | - |
| iPhone ↔ Android | ✓ | ✓ | ✓ | - |

`HttpSse` is HTTP without WebSockets (Server-Sent Events + POSTs) - the same server and mDNS advertisement as `Http`.

Nearby is Android only (on Apple platforms its advertisement leaves no room for the Bluetooth hub's, and Multipeer, HTTP
and Bluetooth cover what it offers), so its cells need two Android phones.

**A device the matrix needs that isn't there fails the run** (exit 2, before anything is built) - it is never skipped.
A device that is there but can't use a transport (Bluetooth off, a permission refused) fails those cells with the
reason, and the rest run. Narrowing the matrix is explicit, and the JUnit output records the matrix that ran
(`full`, or `narrowed: ...`), so a partial run can't pass for a full one.

A release needs a full-matrix run.

## Running

```bash
# the full matrix - iPhone, Android phone and this Mac must all be attached
tests/device-tests.sh --junit artifacts/device-tests.xml

# narrowed on purpose
tests/device-tests.sh --devices ios,macos --transports Http,Multipeer
tests/device-tests.sh --pairs android-macos --filter Files

# what would run
tests/device-tests.sh --list

# extra MSBuild properties for every build (repeat --build-arg)
tests/device-tests.sh --build-arg -p:SomeProperty=value
```

`--filter` is a comma-separated, case-insensitive prefix of `Area` or `Area.Check` (`Files`, `Calls.Echo`).
`tests/device-tests.sh --help` lists every option.

### Devices

- **iPhone**: physical, paired with this Mac and connected (USB or the same network), Developer Mode on. With one
  connected the runner picks it; otherwise `--ios-udid`. Its agent is reached over Wi-Fi: the runner finds the
  phone's address from the scenario host it advertises over mDNS, or take it from `--ios-agent http://<ip>:9311`.
- **Android**: a physical phone (emulators can't do Bluetooth or Nearby reliably), USB debugging on, Google Play
  services installed, `adb` on the PATH or `ANDROID_HOME` set. The runner grants the Bluetooth / nearby permissions with
  `adb shell pm grant` and forwards the agent port.
- **Mac**: this one, Bluetooth on.

Identities can live in `tests/devices.local.json` (git-ignored) instead of flags:

```json
{
  "ios": { "udid": "00008130-...", "agent": "http://192.168.1.20:9311" },
  "android": { "serial": "R5CT..." }
}
```

or in `UHT_IOS_UDID`, `UHT_IOS_AGENT`, `UHT_ANDROID_SERIAL`.

### First run on a device

iOS and macOS ask for Bluetooth and Local Network access the first time the app runs - answer them, or that device's
Bluetooth / HTTP / Multipeer / Nearby cells fail with "hosting didn't start". Each transport gets 30 seconds to start;
the app's page lists what is running and why not.

## Adding a scenario

Add it to `ScenarioCatalog` (`tests/Shiny.UniversalHubs.Scenarios`). It runs in CI against every fake on the next
build, and on every cell of the next device run. If it needs the host to report something, add a method to
`IScenarioHub` / `ScenarioHub`.
