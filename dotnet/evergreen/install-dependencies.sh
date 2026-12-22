#!/usr/bin/env bash
set -o errexit  # Exit the script with error if any of the commands fail

# The SDK version comes from global.json so that CI and local builds use the same one. The test projects run on
# net11.0, which the SDK provides, and on net10.0 and net8.0, whose runtimes are installed alongside it. On Windows
# they also run on net472, using the host's .NET Framework; its reference assemblies come from a package that restore
# downloads.

cd "$(dirname "${BASH_SOURCE[0]}")/.."

# Test target frameworks other than the SDK's own, whose runtimes the tests need.
TEST_RUNTIME_CHANNELS=("10.0" "8.0")

# DOTNET_SDK_PATH is set by Evergreen (outside the checkout, so MSBuild globbing can't pick it up). This script runs
# from dotnet/, so the default is two levels up, outside the repository.
DOTNET_SDK_PATH=${DOTNET_SDK_PATH:=../../.dotnet}
mkdir -p "$DOTNET_SDK_PATH"

if [[ $OS =~ [Ww]indows.* ]]; then
  # From .NET 11 the installer prefers .tar.gz on Windows whenever a `tar` is on PATH. On Evergreen that is
  # GNU tar, which treats `C:\...` as a remote host ("Cannot connect to C: resolve failed"), so force .zip.
  export DOTNET_INSTALL_SKIP_TAR=1
  echo "Downloading Windows .NET SDK installer into $DOTNET_SDK_PATH folder..."
  curl -Lfo "$DOTNET_SDK_PATH"/dotnet-install.ps1 https://dot.net/v1/dotnet-install.ps1
  echo "Installing .NET SDK from global.json..."
  powershell.exe "$DOTNET_SDK_PATH"/dotnet-install.ps1 -JSonFile ./global.json -InstallDir "$DOTNET_SDK_PATH" -NoPath
  for channel in "${TEST_RUNTIME_CHANNELS[@]}"; do
    echo "Installing .NET $channel runtime..."
    powershell.exe "$DOTNET_SDK_PATH"/dotnet-install.ps1 -Runtime dotnet -Channel "$channel" -InstallDir "$DOTNET_SDK_PATH" -NoPath
  done
else
  echo "Downloading .NET SDK installer into $DOTNET_SDK_PATH folder..."
  curl -Lfo "$DOTNET_SDK_PATH"/dotnet-install.sh https://dot.net/v1/dotnet-install.sh
  echo "Installing .NET SDK from global.json..."
  bash "$DOTNET_SDK_PATH"/dotnet-install.sh --jsonfile ./global.json --install-dir "$DOTNET_SDK_PATH" --no-path
  for channel in "${TEST_RUNTIME_CHANNELS[@]}"; do
    echo "Installing .NET $channel runtime..."
    bash "$DOTNET_SDK_PATH"/dotnet-install.sh --runtime dotnet --channel "$channel" --install-dir "$DOTNET_SDK_PATH" --no-path
  done
fi
