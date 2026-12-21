#!/bin/bash
# The game benchmark (about 45 seconds): run it in Release on a quiet machine, before and after a change to the hot path.
set -e
cd "$(dirname "$0")/.."
dotnet run -c Release --project tests/Shiny.UniversalHubs.Benchmarks -p:GeneratePackageOnBuild=false -- "$@"
