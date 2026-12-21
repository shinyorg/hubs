#!/usr/bin/env bash
# The AOT check: publishes tests/Shiny.UniversalHubs.AotTests with Native AOT (any AOT or trim warning, ours or a
# dependency's, fails it) and runs it - every shared scenario over every transport, and a mesh. Exits non-zero when
# publishing or any check fails.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
out="$root/tests/Shiny.UniversalHubs.AotTests/bin/aot-check"

rm -rf "$out"
# no packing: a release pushes every package in artifacts/, and this build is unversioned
dotnet publish "$root/tests/Shiny.UniversalHubs.AotTests" -c Release -o "$out" -p:GeneratePackageOnBuild=false
# a managed build would leave the assembly beside the executable - and prove nothing
[[ ! -e "$out/Shiny.UniversalHubs.AotTests.dll" ]] || { echo "Not a Native AOT build"; exit 1; }
"$out/Shiny.UniversalHubs.AotTests"
