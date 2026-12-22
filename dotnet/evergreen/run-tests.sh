#!/usr/bin/env bash
set -o errexit  # Exit the script with error if any of the commands fail
set -o pipefail # A failing `dotnet test` fails the script even though its output is piped through tee

# TEST_SUITE selects what to run:
#   unit         - every test project with Category!=Integration, on every test target framework; needs no MongoDB.
#   integration  - the unit tests, then Category=Integration, which boots an Atlas Local container per test process
#                  through Testcontainers, so needs Docker. MONGODB_URI must not be set (see MongoTestEnvironment).
TEST_SUITE=${TEST_SUITE:=unit}
BUILD_CONFIGURATION=${BUILD_CONFIGURATION:=Release}

cd "$(dirname "${BASH_SOURCE[0]}")/.."

results_dir="./artifacts/test-results"
# {framework} keeps the per-target-framework runs of one test assembly from overwriting each other's results.
logger_args=(--logger "junit;LogFileName=TEST_{assembly}_{framework}.xml;FailureBodyFormat=Verbose" --logger "console;verbosity=normal")

# `dotnet test` exits 0 when a filter matches no tests, which would turn a typo or a lost trait into a green run.
run_tests() {
  local output
  output=$(mktemp)
  # --blame-hang-timeout kills a single test that runs longer than this, so a hung wait can't stall the task.
  dotnet test "$@" --blame-hang-timeout 10m --blame-hang-dump-type none 2>&1 | tee "$output"
  if grep -q "No test matches the given testcase filter" "$output"; then
    rm -f "$output"
    echo "error: a test run matched no tests" >&2
    exit 1
  fi
  rm -f "$output"
}

echo "Building solution ('${BUILD_CONFIGURATION}')"
dotnet clean ./MongoDB.AgentFramework.slnx -c "${BUILD_CONFIGURATION}"
dotnet build ./MongoDB.AgentFramework.slnx -c "${BUILD_CONFIGURATION}"

echo "Running unit tests"
run_tests ./MongoDB.AgentFramework.slnx -c "${BUILD_CONFIGURATION}" --no-build --filter "Category!=Integration" \
  --results-directory "${results_dir}/unit" "${logger_args[@]}"

if [ "$TEST_SUITE" = "integration" ]; then
  echo "Running integration tests"
  # Evergreen hosts are ephemeral, so the Testcontainers resource reaper (an extra image pull) isn't needed.
  TESTCONTAINERS_RYUK_DISABLED=true \
    run_tests ./MongoDB.AgentFramework.slnx -c "${BUILD_CONFIGURATION}" --no-build --filter "Category=Integration" \
    --results-directory "${results_dir}/integration" "${logger_args[@]}"
fi
