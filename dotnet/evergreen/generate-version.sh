#!/usr/bin/env bash
set -o errexit  # Exit the script with error if any of the commands fail

# Release builds are triggered by a `dotnet-v<version>` git tag (e.g. dotnet-v0.1.0-preview.1) and use that version.
# The `dotnet-` prefix keeps .NET release tags apart from the Python package's, which shares this repository.
# Other builds use `git describe` against the latest `dotnet-v*` tag; if the repo has no such tag yet, fall back to
# the <Version> in the project file plus a CI suffix so that the package version is still valid SemVer.

cd "$(dirname "${BASH_SOURCE[0]}")/.."

if [ -n "$triggered_by_git_tag" ]; then
    PACKAGE_VERSION=${triggered_by_git_tag#dotnet-v}
elif PACKAGE_VERSION=$(git describe --tags --match 'dotnet-v*' 2>/dev/null); then
    PACKAGE_VERSION=${PACKAGE_VERSION#dotnet-v}
else
    BASE_VERSION=$(sed -n 's|.*<Version>\(.*\)</Version>.*|\1|p' ./src/MongoDB.AgentFramework/MongoDB.AgentFramework.csproj | head -n 1)
    PACKAGE_VERSION="${BASE_VERSION}-ci.$(git rev-parse --short HEAD)"
fi

echo "$PACKAGE_VERSION"
