#!/usr/bin/env bash
set -o errexit  # Exit the script with error if any of the commands fail
set -o pipefail # A failing `dotnet test` fails the script even though its output is piped through tee

# Runs the integration and end-to-end tests (Category=Integration) against the packed (and, on Evergreen, signed)
# MongoDB.AgentFramework package instead of the project reference, to check the package that will be published
# actually works. Needs Docker, as run-tests.sh does, and the package in ./artifacts/nuget (pack-packages.sh).

cd "$(dirname "${BASH_SOURCE[0]}")/.."

PACKAGE_ID="MongoDB.AgentFramework"
LIBRARY_PROJECT="./src/MongoDB.AgentFramework/MongoDB.AgentFramework.csproj"
TESTS_PROJECT="./tests/MongoDB.AgentFramework.Tests/MongoDB.AgentFramework.Tests.csproj"

if [ -z "$PACKAGE_VERSION" ]; then
  echo "PACKAGE_VERSION variable should be set"
  exit 1
fi

if [ ! -f "./artifacts/nuget/${PACKAGE_ID}.${PACKAGE_VERSION}.nupkg" ]; then
  echo "./artifacts/nuget/${PACKAGE_ID}.${PACKAGE_VERSION}.nupkg not found; run pack-packages.sh first"
  exit 1
fi

# Restore from copies rather than `git checkout`, so uncommitted local edits aren't lost.
backup_dir=$(mktemp -d)
cp "$TESTS_PROJECT" "$backup_dir/tests.csproj"
cp ./Directory.Packages.props "$backup_dir/Directory.Packages.props"

# NuGet config file names this script writes (dotnet/nuget.config) or a restore may leave behind (a stray
# dotnet/NuGet.Config has been seen). Any pre-existing file under any of these names must survive the run unchanged.
nuget_config_names=(nuget.config NuGet.Config nuget.Config NuGet.config)
nuget_config_backups=()
for name in "${nuget_config_names[@]}"; do
  if [ -f "./$name" ]; then
    cp "./$name" "$backup_dir/$name"
    nuget_config_backups+=("$name")
  fi
done

restore_changes() {
  echo "Reverting changes made for the smoke tests"
  cp "$backup_dir/tests.csproj" "$TESTS_PROJECT"
  cp "$backup_dir/Directory.Packages.props" ./Directory.Packages.props
  # Remove any NuGet config this run created, then restore any pre-existing one untouched.
  for name in "${nuget_config_names[@]}"; do
    rm -f "./$name"
  done
  for name in "${nuget_config_backups[@]}"; do
    cp "$backup_dir/$name" "./$name"
  done
  rm -rf "$backup_dir"
}
trap restore_changes EXIT

echo "Retargeting the tests to use the generated package instead of the project reference..."
# Keep nuget.org available alongside the local source for the other dependencies.
cat > ./nuget.config <<'EOT'
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
</configuration>
EOT
dotnet nuget add source "./artifacts/nuget" -n local --configfile "./nuget.config"
dotnet nuget locals temp -c
# A package of the same version left in the global packages folder by an earlier local run would be used instead
# of the one just packed.
global_packages=$(dotnet nuget locals global-packages --list | sed -n 's/^global-packages: //p')
lower_id=$(echo "$PACKAGE_ID" | tr '[:upper:]' '[:lower:]')
rm -rf "${global_packages:?}/${lower_id}/${PACKAGE_VERSION}"
dotnet clean ./MongoDB.AgentFramework.slnx

dotnet remove "$TESTS_PROJECT" reference "$LIBRARY_PROJECT"
dotnet add "$TESTS_PROJECT" package "$PACKAGE_ID" -v "$PACKAGE_VERSION"

echo "Run tests: $TESTS_PROJECT"
output=$(mktemp)
TESTCONTAINERS_RYUK_DISABLED=true \
  dotnet test "$TESTS_PROJECT" -c Release --filter "Category=Integration" \
  --results-directory "./artifacts/test-results/smoke" --blame-hang-timeout 10m --blame-hang-dump-type none \
  --logger "junit;LogFileName=TEST_{assembly}_{framework}.xml;FailureBodyFormat=Verbose" --logger "console;verbosity=normal" \
  2>&1 | tee "$output"
if grep -q "No test matches the given testcase filter" "$output"; then
  rm -f "$output"
  echo "error: a test run matched no tests" >&2
  exit 1
fi
rm -f "$output"
