#!/bin/sh
# Builds the launcher. Requires the .NET SDK (8 or newer); Mono is no longer needed.
set -e
cd "$(dirname "$0")"
dotnet build StageTourEnhancedLauncher.csproj -c Release
