#!/usr/bin/env bash
set -o errexit  # Exit the script with error if any of the commands fail

cd "$(dirname "${BASH_SOURCE[0]}")/.."

if [ -z "$PACKAGE_VERSION" ]; then
  PACKAGE_VERSION=$(bash ./evergreen/generate-version.sh)
  echo Calculated PACKAGE_VERSION value: "$PACKAGE_VERSION"
fi

echo Creating nuget package "$PACKAGE_VERSION" using Release build configuration...

dotnet clean ./MongoDB.AgentFramework.slnx -c Release
dotnet pack ./src/MongoDB.AgentFramework/MongoDB.AgentFramework.csproj -o ./artifacts/nuget -c Release -p:Version="$PACKAGE_VERSION" --include-symbols -p:SymbolPackageFormat=snupkg -p:ContinuousIntegrationBuild=true

bash ./evergreen/verify-sourcelink.sh
