#!/bin/zsh
# Runs the device-test matrix: builds, installs and launches the app on the iPhone, the Android phone and this Mac,
# fails if any of them is missing, and runs every cell. Any runner flag passes through, eg.
#   tests/device-tests.sh --devices ios,macos --transports Http,Multipeer --junit artifacts/device-tests.xml
# See tests/Shiny.UniversalHubs.DeviceTests/readme.md.
set -e
cd "$(dirname "$0")/.."
dotnet run --project tests/Shiny.UniversalHubs.DeviceTests.Runner -- "$@"
