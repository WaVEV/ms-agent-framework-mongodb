#!/usr/bin/env bash
set -o errexit
set -o pipefail

# Fails if a Release build of the library did not produce a SourceLink file for every target framework, which means
# the packed PDBs would have no source link. Run after `dotnet pack -c Release`. Skipped, with a note, when the clone
# has no `origin` remote: SourceLink needs a GitHub remote URL to map sources to.

cd "$(dirname "${BASH_SOURCE[0]}")/.."

if ! git remote get-url origin >/dev/null 2>&1; then
  echo "No 'origin' remote; skipping the SourceLink check."
  exit 0
fi

project=src/MongoDB.AgentFramework/MongoDB.AgentFramework.csproj
frameworks=$(dotnet msbuild "$project" -getProperty:TargetFrameworks | tr -d '[:space:]')

IFS=';' read -ra tfms <<< "$frameworks"
for tfm in "${tfms[@]}"; do
  file="src/MongoDB.AgentFramework/obj/Release/${tfm}/MongoDB.AgentFramework.sourcelink.json"
  if [ ! -f "$file" ]; then
    echo "Missing SourceLink file for ${tfm}: ${file}"
    exit 1
  fi
  if ! grep -q 'raw.githubusercontent.com' "$file"; then
    echo "SourceLink file for ${tfm} has no GitHub mapping: ${file}"
    exit 1
  fi
done

echo "SourceLink files present for: ${frameworks}"
