#!/usr/bin/env bash
# The browser check: publishes tests/Shiny.UniversalHubs.Browser (Blazor WebAssembly, trimmed, trim warnings as errors)
# and runs it in a headless Chromium browser against a hub mounted with HttpHostTransport.AcceptAsync on an app-built
# HttpServer (tests/Shiny.UniversalHubs.Browser.Host). HTTP only. Exits non-zero when publishing or any step fails.
#
#   tests/browser-test.sh                      # finds Chrome, Edge or Chromium
#   BROWSER=/path/to/chrome tests/browser-test.sh
#   tests/browser-test.sh --serve              # no browser: open the printed URL yourself
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
out="$root/artifacts/browser-check"

rm -rf "$out"
dotnet publish "$root/tests/Shiny.UniversalHubs.Browser" -c Release -o "$out"
echo "Trimmed download (brotli): $(cat "$out"/wwwroot/_framework/*.br | wc -c | awk '{printf "%.1f MB", $1/1048576}')"

browser="${BROWSER:-}"
if [[ "${1:-}" != "--serve" && -z "$browser" ]]; then
    for candidate in \
        "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome" \
        "/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge" \
        "/Applications/Chromium.app/Contents/MacOS/Chromium" \
        "$(command -v google-chrome || true)" "$(command -v chromium || true)" "$(command -v microsoft-edge || true)"; do
        if [[ -n "$candidate" && -x "$candidate" ]]; then browser="$candidate"; break; fi
    done
    [[ -n "$browser" ]] || { echo "No Chromium browser found - set BROWSER or use --serve"; exit 2; }
fi

if [[ "${1:-}" == "--serve" ]]; then
    dotnet run --project "$root/tests/Shiny.UniversalHubs.Browser.Host" -- "$out/wwwroot"
else
    dotnet run --project "$root/tests/Shiny.UniversalHubs.Browser.Host" -- "$out/wwwroot" "$browser"
fi
