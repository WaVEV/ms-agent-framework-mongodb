# Decision and change log

A running record of the decisions made and changes landed while improving the .NET package. Newest entries go at
the bottom. Entries are terse: what was decided or changed, why, and what it relates to.

- **IDs:** `L-001`, `L-002`, ... Never reuse or renumber them.
- **Kinds:** `decision` (a choice, including choices not to do something) or `change` (code, build, CI or docs that
  landed). A change that carries out a decision cites the decision's ID.
- **Refs:** review items (`R-NNN` in [review-feedback.md](review-feedback.md)), plan tasks, commits, ADRs.
- A decision that overturns an ADR must also revise or supersede that ADR, and say so here. Larger architectural
  decisions still get an ADR in `docs/decisions/`; this log links to it. The specs in `docs/spec/` are reference
  only for .NET (L-006) and are not edited for .NET-only changes.

## Entries

### L-001 · 2026-11-30 · decision · Review covers .NET only

The code review and the work that follows cover `dotnet/` only. Python is out of scope.

### L-002 · 2026-11-30 · decision · Markdown is the source of truth for review docs

`review-feedback.md` and `overview-agent-framework-and-integration.md` are authoritative. Their Google Doc copies are
for sharing only and are refreshed from the markdown, never edited and copied back.

### L-003 · 2026-12-02 · decision · Fix fundamentals before design issues

Before addressing the review's design and correctness items, get the package building like an idiomatic .NET
library and give working agents a fast, reliable inner loop, including real-MongoDB tests that run locally.
Plan: [2026-12-02-dotnet-fundamentals.md](superpowers/plans/2026-12-02-dotnet-fundamentals.md).

### L-004 · 2026-12-02 · decision · R-003 drops .NET Standard 2.0

`MongoDB.Driver` 3.x ships `net472`, `netstandard2.1` and `net6.0` only, so a `netstandard2.0` target is impossible.
.NET Framework support means a `net472` target (R-003, R-004).

### L-005 · 2026-12-02 · decision · Specs are archived, not binding (amended by L-006)

`docs/spec/` was the up-front build spec (written 2026-08-01, touched in 3 of 250 commits since). It describes MAF
1.13 (now 1.28), several of its MUSTs are already unmet (R-035, R-036), and its governance ("every MUST is a release
blocker", "a SHOULD needs an ADR to override") would turn every review fix into a spec-plus-ADR change. Instead:

- Archive `docs/spec/` (including `implementation-map.md`) as reference only, and remove the spec governance text
  from `.github/copilot-instructions.md`.
- Keep the ADRs that still hold as the decision record; revise or supersede the ones the review overturns.
- Move the behaviour rules that matter into tests and short design notes: RAG is read-only and never accepts
  model-generated BSON, filters, field names or pipelines; scope and tenant filters go inside `$vectorSearch.filter`;
  index creation is separate from runtime; credentials are redacted from logs and errors.
- Keep `docs/development/` as dated background research.

The specs also cover Python, which is out of scope (L-001), so the Python owner must agree before the archive
lands. Carried out by Task 0 of the fundamentals plan.

### L-006 · 2026-12-02 · decision · Specs stay in place; reference only for .NET

Amends L-005. The specs still serve the Python package, so they are not moved or archived. Instead,
[`spec/README-dotnet.md`](spec/README-dotnet.md) says how .NET uses them: reference, not requirements; .NET behaviour
is defined by the code and tests, the ADRs that still hold, and this log. The spec `README.md` gained a one-line
pointer to it. The rest of L-005 stands: spec governance text is scoped away from .NET, behaviour rules that matter
become tests, and the ADRs are triaged. Carried out by Task 0 of the fundamentals plan.

### L-007 · 2026-12-02 · decision · Build, test and release follow MongoDB's other .NET providers

Packaging, CI and release use Evergreen, modelled on `mongo-mevd-provider` (itself modelled on
`mongo-efcore-provider`): Windows and Ubuntu test variants, Garasign Authenticode signing, and tag-driven smoke tests,
NuGet push and SSDLC reports, plus a minimal GitHub Actions pull-request build. This replaces the bespoke GitHub
release workflows and their 43 PowerShell scripts (R-010). Where build, test or packaging conventions are in question,
the .NET package does what MEVD does unless the fundamentals plan says otherwise. Consequences in the plan: D5 and D6
follow MEVD, D1 adds `net11.0`, D2 (strong naming) is reopened because MEVD and EF don't strong-name, and tests use
xUnit v3 on VSTest as MEVD does.

### L-008 · 2026-12-02 · decision · Strong-name the assembly and sign the package

Follow Microsoft's library guidance (updated 2026-03-23): open-source libraries that target .NET Framework should be
strong-named across all target frameworks, and the key must never be added, removed or changed after release. So
the assembly is strong-named (R-004), with the key checked in, and the NuGet package is also Authenticode-signed
through Evergreen. `mongo-efcore-provider` targets only modern .NET, so it needn't strong-name; `mongo-mevd-provider`
targets `net472` and will add strong naming first (while it is still preview), and this package follows its
implementation (plan Task 11).

### L-009 · 2026-12-02 · decision · Repository name: `mongodb/mongo-maf-provider`

The repository's final home is `https://github.com/mongodb/mongo-maf-provider`, matching `mongo-efcore-provider` and
`mongo-mevd-provider`. Package metadata uses it (R-009, plan Task 12). The package ID stays `MongoDB.AgentFramework`.

### L-010 · 2026-12-02 · change · Work through the user's fork

The local clone now has `origin` = `https://github.com/ajcvickers/ms-agent-framework-mongodb` (the user's fork, which
we can push to) and `upstream` = `mongodb-developer/ms-agent-framework-mongodb` (read-only for us). All three `main`s
are at `7ca92cd`. Work branches push to `origin`, and only when the user asks.

### L-011 · 2026-12-02 · change · Specs reference-only for .NET; key behaviour rules pinned in tests

Carries out L-005 as amended by L-006. `docs/spec/README-dotnet.md` and the pointer at the top of
`docs/spec/README.md` are committed. `.github/copilot-instructions.md` scopes its spec-canonical and requirement
language governance to Python and adds a ".NET sources of truth" section; `docs/decisions/README.md` scopes its
precedence rule the same way. The behaviour rules that matter are now pinned by tests:

- **RAG never builds a pipeline from model-generated input** (the query text appears only as the `$search` `text.query`
  value, never as a field name, filter or stage): new
  `RAG/RAGPipelineBuilderTests.Query_text_appears_only_as_the_search_query_value_and_never_as_a_field_name_filter_or_stage`.
- **Scope and tenant filters are inside `$vectorSearch.filter` / `$search` `compound.filter`, never a later `$match`**:
  existing `RAG/RAGSecurityTests` (three pipeline tests that assert no `$match`) and
  `Memory/MongoDBMemoryBehaviorTests.SearchPlacesScopeInsideAnnOrEnnStage`.
- **Runtime providers never create indexes during retrieval or persistence**: new
  `RAG/MongoDBRAGProviderSearchTests.SearchNeverCreatesAnIndex` and
  `Memory/MongoDBMemoryBehaviorTests.StoreAndSearchNeverCreateTheVectorSearchIndex` (R-017's explicit
  `EnsureVectorSearchIndexAsync` is a separate provisioning method).
- **Connection strings and credentials never appear in exception messages or logs**: existing Observability
  sentinel-secret telemetry tests, e.g.
  `Observability/MongoDBTelemetryTests.TrackAsync_WhenActionThrows_ClassifiesErrorCategoryAndNeverLeaksMessage` and the
  per-feature `..._WhenDriverThrowsWithSentinelSecret_NeverLeaksSecret...` tests.

ADR triage (all 18 listed with status in `docs/decisions/README.md`): 0011 and 0013 revised for .NET by Task 8's move
to Evergreen; 0012 and 0018 revised for .NET by R-045 and Task 9; 0014 revised for .NET by Task 9. Each carries a
".NET status" line and still holds for Python where applicable; the other 13 stand.

### L-012 · 2026-12-02 · change · Pin SDK 11.0.100 with global.json (R-007)

`dotnet/global.json` pins the build SDK to `11.0.100` (`rollForward: latestMinor`, `allowPrerelease: true`), the
same as `mongo-mevd-provider`, so local builds and CI resolve one known SDK instead of whatever happens to be
installed. Every `actions/setup-dotnet` step in the seven `dotnet-*.yml` workflows now passes
`global-json-file: dotnet/global.json`; the runtime-version lists (`8.0.x`, `9.0.x`, `10.0.x`) are kept because the
library and `PackageSmokeTest` still target `net8.0`/`net9.0`/`net10.0`, and the SDK-only `10.0.x` entries in the
version-resolve, release-coordinator, and NuGet-publish jobs are dropped now that the SDK comes from `global.json`.

### L-013 · 2026-12-02 · change · Shared build props, central package management, CA2007 (R-006, R-020)

`dotnet/Directory.Build.props` now holds the settings every project shares (`LangVersion`, `Nullable`,
`ImplicitUsings`, `TreatWarningsAsErrors`, `AnalysisLevel latest`, `IsPackable false`, CI-conditional
`ContinuousIntegrationBuild`, `EmbedUntrackedSources`), and `dotnet/Directory.Packages.props` declares every package
version centrally, so `PackageReference`s no longer carry `Version=`. The `$(AgentFrameworkVersion)` default moved
here from the two projects that repeated it, so the compatibility-matrix `-p:AgentFrameworkVersion=...` override
still flows through central package management. `tests/PackageSmokeTest` opts out
(`ManagePackageVersionsCentrally=false`) because it consumes the packed package as an ordinary NuGet consumer.
`AnalysisLevel latest` added no new warnings, so it stayed. Library-only analyzer rules moved to
`dotnet/src/.editorconfig`, which also promotes CA2007 (`ConfigureAwait(false)`) to an error for library code only;
`dotnet/.editorconfig` is the new top-most file (`root = true`).

### L-014 · 2026-12-02 · change · Move tests to xUnit v3 (R-014)

Both test projects now use MEVD's test stack: `xunit.v3` 3.2.2 and `xunit.runner.visualstudio` 4.0.1 (replacing
`xunit` 2.x), `Microsoft.NET.Test.Sdk` 18.12.0, and `JunitXml.TestLogger` 7.1.0 (`coverlet.collector` kept). Both
projects set `<OutputType>Exe</OutputType>`, which xUnit v3 requires, and suppress the v3 analyzer `xUnit1051`
(`TestContext.Current.CancellationToken`) in the project files as the MEVD stack does; the only v2-to-v3 break was
that analyzer — no `ITestOutputHelper`, `IAsyncLifetime`, `Assert.ThrowsAsync` or `[Collection]` usage needed
changing.

The nine custom `Skip`-in-constructor integration attributes (`MongoIntegrationFact`, `MongoHistoryIntegrationFact`,
`MongoPersistenceIntegrationFact`, and the ingestion-test equivalents) are removed. Each of the 13 integration tests
now carries `[Fact]`, keeps its existing per-feature `[Trait("Category", "integration-...")]`, and gains
`[Trait("Category", "Integration")]` alongside it (ruling 1: `--filter "Category=Integration"` selects exactly those
13, and every existing `integration-*` filter still selects the same tests as before). Each test also gains an
interim `Assert.SkipWhen` that skips when `MONGODB_URI` **or** `MONGODB_DATABASE` is unset, with a message naming
both variables (ruling 2: today's attributes required both). Task 4 makes MongoDB always available, at which point
the skip becomes a failure rather than a silent skip. Verified: full suite 1,106 passed / 13 skipped (unchanged);
`--filter "Category!=Integration"` 1,106 passed / 0 skipped; `--collect:"XPlat Code Coverage"` writes a
`coverage.cobertura.xml` per test project; the VSTest `trx` logger still writes a `.trx` (990 total, 980 executed)
so `invoke-test-projects-with-trx.ps1` keeps working (retired by Task 8).

### L-015 · 2026-12-02 · change · Integration tests run against a per-process Atlas-local container (D7, L-003, L-007)

The 13 integration tests now run in every `dotnet test`, with no secrets, against a `mongodb/mongodb-atlas-local`
container started through Testcontainers 4.17.0 (as `mongo-mevd-provider` does), or against `MONGODB_URI` when it is
set, in which case no container starts. `tests/MongoDB.AgentFramework.Tests/Infrastructure/` holds
`AtlasLocalFixture` (assembly fixture) and `MongoTestEnvironment` (`Uri`, `CreateDatabaseName`); IngestionSamples.Tests
compiles the same two files through a linked `Compile` item, so it gets its own fixture and container without a
shared test-support project. Each test uses its own `aftest_<test>_<8 hex>` database and drops it afterwards;
`MONGODB_DATABASE` and the Task 3 dynamic skips are gone. Image pinned to
`mongodb/mongodb-atlas-local:8.3.2-20260608T114107Z` (MongoDB 8.3.2, mongot 1.69.0, digest
`sha256:d969ee06...`, the image `latest` resolved to locally): the undated `8.3.2` tag is rebuilt in place, so only
the date-stamped tag is immutable. MEVD uses `latest`; this is a deliberate difference.

The container starts on the first integration test, not when the assembly fixture is created: xUnit v3 creates
assembly fixtures even when a filter selects no integration test, so an eager start (as first written) cost every
`Category!=Integration` run a container and failed it outright without Docker. Without Docker, each integration test
fails in about 2 s with "MongoDB is not available. Integration tests need Docker running (for the Atlas-local
container) or MONGODB_URI set to an existing deployment."; unit tests still pass.

Root cause of the two 2-minute RAG timeouts: the indexes never existed. The tests expected operator-provisioned
`agent_framework_rag_vector`/`agent_framework_rag_search` indexes, which Atlas Local doesn't have, and `$search` and
`$vectorSearch` against a missing index return an empty result, not an error, so the readiness poll could not tell
"not indexed yet" from "no index" and waited out its full timeout. Reproduced on the container: documents present,
`$listSearchIndexes` empty, both stages returning `[]`; the field paths (`text`, `embedding`, `tenant_id`) and the
polled collection were correct. Fix (tests only, no library change): each RAG test creates its collection, inserts its
documents, creates its indexes with `MongoDBRAGIndexManager.Ensure*Async` and waits with `WaitUntil*ReadyAsync`
before querying; the poll timeouts are unchanged. When any `MONGODB_RAG_*` variable is set the tests use that
pre-provisioned collection and indexes in `MONGODB_DATABASE` instead, as before. Only Hybrid validates its indexes
before searching; ANN, ENN and FullText return empty results for a missing index.

Measured on a warm Docker (Apple silicon): full suite 1,119 passed, 0 skipped, in 16 s wall (the plan's "1,113"
predates the 6 tests added since its baseline); integration tests only, 15 s; unit tests only, 3.5 s with no
container. The container takes 5.6 s from create to healthy; the index-building tests take 1 to 3 s each. Two full
runs in parallel both passed (17 s and 20 s), with one container per test process. CI: the ubuntu leg of
`dotnet-quality.yml` now runs the integration tests; the Windows leg passes `-Filter "Category!=Integration"`
through `invoke-test-projects-with-trx.ps1`, because Windows runners can't run the Linux-only image.
`dotnet-integration.yml` is unchanged (push to `main` and weekly, against Atlas), but the tests now create and drop
`aftest_*` databases there, so its database user needs rights beyond `MONGODB_DATABASE`.

### L-016 · 2026-12-02 · change · End-to-end ChatClientAgent tests pin R-026 and R-027 (R-044)

`tests/MongoDB.AgentFramework.Tests/EndToEnd/` now drives the package the way a user does: `RecordingChatClient`
(an `IChatClient` that records every request and returns scripted replies) feeds a real `ChatClientAgent` whose
`ChatClientAgentOptions.ChatHistoryProvider`/`AIContextProviders` are the MongoDB providers. `Microsoft.Agents.AI` is
added to `Directory.Packages.props` at `$(AgentFrameworkVersion)` (resolves 1.13.0) and referenced versionless by the
test project. All three tests are `Category=Integration`.

`HistoryRoundTripsAcrossTwoRuns` passes: the second request replays the first turn's user and assistant messages, in
order. The other two pin the review's known bugs and are `Skip`ped: `RagContextReachesTheModelAsUserContent` (R-026:
the retrieved chunk arrives as a `ChatRole.Tool` message) and `HistoryDoesNotPersistRagContext` (R-027: the injected
context message is persisted and replayed). Both were run without `Skip` and fail for the stated bug; the failure
output is recorded in the Task 5 report.

Test 3 injects its context message through a minimal serializable `AIContextProvider`, not
`MongoDBRAGContextProvider`: the real RAG provider's message carries a `MongoDBRAGResult` (AdditionalProperties and
citation annotation) that `MongoDBChatHistoryProvider.SerializeMessage` cannot round-trip through
`System.Text.Json`, so it would fail before R-027's message-filtering could be observed. The un-serializable
`MongoDBRAGResult` is a separate defect worth its own review item. Full suite: 1,120 passed / 2 skipped; fast loop
(`Category!=Integration`): 1,106 passed.

### L-017 · 2026-12-02 · change · Tests run on every library target framework (R-005)

The test projects now multi-target instead of building for one TFM, so a compile- or run-time break in any
framework the library ships is caught: `tests/MongoDB.AgentFramework.Tests` targets `net11.0;net10.0;net8.0` (the
library's `net8.0`/`net10.0` targets plus `net11.0`), and `tests/IngestionSamples.Tests` targets `net11.0;net10.0`
only, per the ruling, because it references `samples/IngestionSamples`, a single-TFM (`net10.0`) sample that is not
being multi-targeted. Until Task 10 adds `net11.0` to the library, the `net11.0` tests run against the library's
`net10.0` build, which is how a .NET 11 app consumes it today.

CI needed no new runtime: the test-running `setup-dotnet` steps already install `8.0.x`/`9.0.x`/`10.0.x` alongside
the `11.0.100` SDK from `global-json-file`, which is exactly the `net8.0`/`net10.0`/`net11.0` runtime set the new
test TFMs need. Only the TFM note in `.github/workflows/dotnet-quality.yml` changed, to record the test TFMs and
that rationale. Full suite (`dotnet test MongoDB.AgentFramework.slnx`, Release): `MongoDB.AgentFramework.Tests`
991 passed / 2 skipped on each of `net8.0`/`net10.0`/`net11.0`; `IngestionSamples.Tests` 129 passed on each of
`net10.0`/`net11.0`; ~31 s wall. Fast loop (`--framework net11.0 --filter "Category!=Integration"`): 1,106 passed
in ~5 s. Relates to R-005, D1.

### L-018 · 2026-12-02 · change · Agent inner-loop instructions (and a History test-double flake fix)

`dotnet/AGENTS.md` documents the inner loop for coding agents with the commands and times measured in Tasks 3 to 6,
and `dotnet/CLAUDE.md` is the one-line `@AGENTS.md` pointer. It records the fast loop (`dotnet test
MongoDB.AgentFramework.slnx --framework net11.0 --filter "Category!=Integration"`, ~5 s, 1,106 tests, no Docker), the
full loop (`dotnet test MongoDB.AgentFramework.slnx`, needs Docker, one Atlas-local container per test process, safe
to run in parallel), coverage (`--collect:"XPlat Code Coverage"`), the rules (leave `MONGODB_URI` unset; no failing
or newly skipped tests; every skip cites an `R-NNN`; log decisions and changes in this file; revise or supersede any
ADR a change overturns; don't edit `docs/spec/` for .NET-only changes; follow `mongo-mevd-provider` for build, test
and release conventions), and where things live (features, `*TestDoubles.cs` beside their tests, `EndToEnd/`, the
`PublicAPI.*.txt` baseline).

Step 2 (run every command) found the fast loop flaky:
`MongoDBChatHistoryBehaviorTests.ConcurrentBatchesReceiveUniqueMonotonicSequences` failed about one run in three
with a `NullReferenceException` in `HistoryCollectionProxy.Matches`. Root cause: `DeleteOneAsync`/`DeleteManyAsync`
in `HistoryTestDoubles.cs` mutated the shared `List<BsonDocument>` without the `State.LockedAsync` gate every sibling
method uses, so a concurrent insert and delete corrupted the list. Both deletes now take the gate (the fix the
`FindAsync` comment records was applied to the same class of bug); 15 consecutive fast-loop runs pass. Relates to
L-003, Task 7 of the fundamentals plan.

### L-019 · 2026-12-02 · decision · D5: Evergreen packaging, CI and release (R-010)

Carries out L-007 for packaging and release. The .NET package gets an Evergreen project modelled on
`mongo-mevd-provider` (copied from its HEAD `005f782`): Windows and Ubuntu test variants, pack with Garasign
Authenticode signing on every commit, and on a `dotnet-v<version>` tag smoke tests against the packed package, NuGet
push and SSDLC reports. Release tags keep the `dotnet-v` prefix because the Python package shares the repository; the
git tag alias is `^dotnet-v.*`. GitHub Actions keeps a minimal pull-request build like MEVD's `Build.yml`, plus the
security, weekly real-Atlas integration and Agent Framework compatibility workflows. This retires the bespoke GitHub
release, attestation and SBOM workflows and the PowerShell scripts behind them (R-010), and supersedes ADRs 0011 and
0013 for .NET (both still stand for Python). MEVD's manual MyGet push variant is left out. The user creates the
Evergreen project and its variables, as for MEVD; until it is live, `dotnet-build.yml` is the gate.

### L-020 · 2026-12-02 · change · Evergreen packaging and release; minimal PR build (L-019, R-010)

`dotnet/evergreen/` holds MEVD's `evergreen.yml`, `README.md` and scripts, adapted: each script changes to `dotnet/`
first (via `BASH_SOURCE`, since Evergreen sources some of them); solution, project and package names are this
package's; `generate-version.sh` reads `dotnet-v*` tags and falls back to the csproj `<Version>` plus
`-ci.<short sha>`; product and repository names are `mongo-maf-provider` (L-009); `dotnet/sbom.json` is the CycloneDX
skeleton the SSDLC task augments, as in MEVD. Deliberate differences from MEVD:

- `run-tests.sh` runs the whole solution with `Category!=Integration` (`TEST_SUITE=unit`) and then
  `Category=Integration` (`TEST_SUITE=integration`), on every test target framework rather than net11.0 only (L-017),
  and fails if a run reports "No test matches the given testcase filter". JUnit file names add `{framework}` so the
  per-framework runs don't overwrite each other.
- `install-dependencies.sh` also installs the .NET 10 and 8 runtimes, which the net10.0/net8.0 test targets need.
- `run-smoke-tests.sh` runs `Category=Integration` from `tests/MongoDB.AgentFramework.Tests` (integration and
  end-to-end tests) on every test target framework against the packed package, and first evicts that package version
  from the global packages folder so a local re-run can't pick up a stale copy.

`.github/workflows/dotnet-build.yml` replaces `dotnet-quality.yml`: restore, Release build, unit and integration tests,
pack and upload on Ubuntu, plus a Windows unit-test job until Task 10; path-filtered to `dotnet/**`, actions pinned to
MEVD's SHAs. Removed: `dotnet-quality.yml`, `dotnet-release.yml`, `dotnet-release-attestation.yml`,
`dotnet-sbom-provenance.yml` and 34 of the 43 files in `dotnet/scripts/`. Kept, because
`dotnet-agent-framework-compatibility.yml` and `dotnet-integration.yml` use them: `assert-trx-executed.ps1`,
`resolve-agent-framework-versions.ps1`, `verify-agent-framework-compatibility.ps1`, `AgentFrameworkCompatibility.ps1`,
`TrxResults.ps1` and their four `*.tests.ps1`, and `tests/PackageSmokeTest` (the compatibility script builds it). The
retired `build/dotnet-packaging-release` branch was dropped from the integration and security workflow triggers.
Docs: release sections of `dotnet/README.md`, `CONTRIBUTING.md`, `dotnet/CHANGELOG.md`, `dotnet/AGENTS.md` (local
script commands) and the .NET parts of `docs/release/github-repository-configuration.md`; superseded banners on the
.NET release pages in `docs/development/release/`; ADRs 0011 and 0013 marked superseded for .NET.

Verified locally (Docker, `MONGODB_URI` unset): version `0.1.0-preview.1-ci.bb0227d`; unit run green (980 tests on each of
net11.0/net10.0/net8.0, 126 ingestion tests on each of net11.0/net10.0); integration run green (13 per framework, 2 of
them skipped for R-026/R-027, plus 3 ingestion tests per framework); pack produced the
`.nupkg` and `.snupkg`; smoke run 11 passed / 2 skipped on each of net11.0/net10.0/net8.0 against the package, and the
working tree was unchanged afterwards. `evergreen validate` reports the config valid (no project specified, so project
settings and aliases weren't checked). Signing, push and SSDLC need Evergreen credentials. Pending: the user creates
the Evergreen project; record here when it goes live and its first patch build passes.

### L-021 · 2026-12-02 · decision · D3: minimum-only dependency ranges (R-002, R-046)

The library's runtime dependencies are bare versions in `Directory.Packages.props`, which NuGet treats as minimums with
no upper bound. The floor is the oldest version we compile and test against, and what apps get by default, since
NuGet picks the lowest version that satisfies every constraint; apps can always take a newer or patched version
without waiting for us. Policy: (1) a floor is the lowest version we test that has no known vulnerability; (2) we test
at the floors on every pull request and at the latest versions weekly; (3) a security fix in a dependency means
raising its floor in a patch release; (4) floors otherwise move only when we need a newer API, not on every upstream
release. Floors: MAF (`Microsoft.Agents.AI.Abstractions` and `Microsoft.Agents.AI.Workflows`) `1.28.0`;
`Microsoft.Extensions.AI.Abstractions` `10.11.0` (MAF 1.28's minimum);
`Microsoft.Extensions.Logging.Abstractions` `10.0.13`, not the planned `10.0.9`, because
`Microsoft.Agents.AI.Workflows` 1.28.0 requires at least 10.0.13 and a lower floor is an NU1605 downgrade error;
`MongoDB.Driver` `3.14.1` (its latest). Written down in `dotnet/AGENTS.md`, "Dependencies". Revises ADR 0014 for .NET
(still stands for Python).

### L-022 · 2026-12-02 · decision · D4: no runtime Agent Framework version check (R-043, R-046)

`MongoDBAgentSessionStore` and `MongoDBCheckpointStore` no longer compare the resolved Agent Framework assembly
version with a hard-coded `[1.13, 1.17)` range at construction. That gate made the package unusable with any current
MAF (R-046) even when an app deliberately resolved a newer one. NuGet resolution (D3's floors) and the weekly
compatibility workflow replace it. Stored-document `schema_version`/`framework_version` checks are unchanged. Revises
ADR 0018 for .NET (and the Task 9 note on ADR 0012); 0018 still stands for Python.

### L-023 · 2026-12-02 · change · Minimum-only ranges on MAF 1.28; runtime version gate removed (L-021, L-022)

`Directory.Packages.props`: `AgentFrameworkVersion` defaults to `1.28.0` (was `[1.13.0,1.17.0)`);
`Microsoft.Extensions.AI.Abstractions` `10.11.0` (was `[10.7.0,11.0.0)`), `Microsoft.Extensions.Logging.Abstractions`
`10.0.13` (was `[10.0.9,11.0.0)`), `MongoDB.Driver` `3.14.1` (was `[3.10.0,4.0.0)`). The packed nuspec lists each as a
bare minimum. Both stores lose `ValidateResolvedFrameworkAssemblyVersion`, the internal
`Minimum`/`MaximumSupportedFrameworkAssemblyVersion(Exclusive)` constants and the internal `Func<Version>` constructor
overloads; no public API changed (`PublicAPI.Unshipped.txt` untouched). Tests: the ten gate tests (five per store:
in range, below the floor, at the ceiling, default-assembly alarm, connection-string version check) are replaced by
one test per store that constructs against the real resolved MAF and asserts it is at least 1.28. It was written first
against the version seam with a simulated 1.28 assembly, and failed with the gate's `MongoDBConfigurationException`.

MAF 1.17 to 1.28 broke nothing here: the solution built with no errors or new warnings (warnings are errors) and every
test passed unchanged. The cap had hidden no compile or behaviour break in the code we exercise. Not adopted: MAF
1.28's `AgentSessionStore` (R-045, separate work).

CI: `.github/dependabot.yml` ignores all version updates (major, minor, patch) for `MongoDB.Driver`,
`Microsoft.Agents.AI`, `Microsoft.Agents.AI.*`, `Microsoft.Extensions.AI.Abstractions` and
`Microsoft.Extensions.Logging.Abstractions`; test and build packages keep version updates. GitHub's docs say `ignore`
applies to both version and security updates, and the note that `update-types` "only affects version updates, not
security updates" sits under `allow`, not `ignore`; so these entries may also suppress Dependabot security PRs for
those packages. The audit is the backstop either way. `dotnet-agent-framework-compatibility.yml` already ran weekly
(`17 6 * * 1`, since `1d92a87`), testing the latest stable and preview MAF without moving the floor. The audit in
`dotnet-security.yml` lists `MongoDB.AgentFramework`, whose graph resolves at the floors. Demonstrated locally with
`MongoDB.Driver` temporarily at `2.18.0` (GHSA-7j9m-j397-g4wx, high, fixed in 2.19.0): restore failed with NU1903
for every project, and `dotnet list package --vulnerable --include-transitive` reported `MongoDB.Driver` 2.18.0 (and
its transitive `SharpCompress` 0.30.1, `Snappier` 1.0.0); floor restored to 3.14.1, audit clean. Compatibility
scripts: `verify-agent-framework-compatibility.ps1` defaults to `1.28.0` and its report no longer cites the old range;
`resolve-agent-framework-versions.ps1` reads the default range from `Directory.Packages.props` (the csproj stopped
declaring it in L-013). Docs: `dotnet/AGENTS.md` "Dependencies", `dotnet/README.md` session/checkpoint store sections,
`dotnet/CHANGELOG.md`, csproj comments, the overview, ADRs 0012/0014/0018 and the ADR index.

Verified (Docker, `MONGODB_URI` unset): full suite green (985 on each of net11.0/net10.0/net8.0, 2 skipped for
R-026/R-027; 129 ingestion tests on each of net11.0/net10.0); pack and smoke with `0.1.0-preview.1-ci.e00c52f`:
11 passed / 2 skipped on each of net11.0/net10.0/net8.0. Floor and latest MAF are both 1.28.0 today, so this run
covers both.

### L-024 · 2026-12-02 · change · Weekly compatibility run floats all runtime dependencies (L-021, L-023)

The weekly compatibility run overrode only `AgentFrameworkVersion`. So the first MAF release that raised its minimum
`Microsoft.Extensions.AI.Abstractions` or `Microsoft.Extensions.Logging.Abstractions` would have failed our own restore
with NU1605. That would have been a false red, since apps resolve the higher version transitively, and the only fix
would have been raising floors, against L-021 rule 4. The latest versions of the other three runtime dependencies
were also never tested.

`Directory.Packages.props` now makes those floors properties defaulting to the floors, like `AgentFrameworkVersion`:
`ExtensionsAIVersion` (10.11.0), `ExtensionsLoggingVersion` (10.0.13) and `MongoDBDriverVersion` (3.14.1). A plain
restore, build or pack is unchanged, and the packed nuspec still declares the floors.

`dotnet-agent-framework-compatibility.yml`'s resolve job adds a bash step that reads each package's latest stable
version from the NuGet flat-container index, writes it to the job outputs and to `runtime-dependencies.md` in the
resolution artifact, and passes it to every matrix run. `verify-agent-framework-compatibility.ps1` takes
`-MSBuildProperties Name=Value,...` and appends them to all seven dotnet invocations (restore, build, test, pack, and
the PackageSmokeTest consumer restore and run). Its reporting self-test asserts that every invocation passes them.
`PackageSmokeTest.csproj` references the three packages conditionally, as it already did for MAF, so the consumer graph
also uses the floated versions.

Resolved today: `Microsoft.Extensions.AI.Abstractions` 11.0.1, `Microsoft.Extensions.Logging.Abstractions` 11.0.0,
`MongoDB.Driver` 3.14.1. With these and MAF 1.28.0, the library restored to exactly those versions, the solution built,
and the unit tests passed on every test TFM. The 11.x Microsoft.Extensions packages emit "doesn't support net8.0/net9.0"
MSBuild warnings, which don't fail the build. Rule 2 in `dotnet/AGENTS.md` and the `dependabot.yml` comment now say
exactly what runs weekly.

### L-025 · 2026-12-02 · decision · D1: target `net11.0`, `net10.0`, `net8.0` and `net472` (R-001, R-003)

The library targets `net11.0;net10.0;net8.0;net472`, the same as `mongo-mevd-provider` (`1fe2bf8`). `net11.0` is the
current release and MEAI already ships `net11.0` assets (R-001). `net10.0` is the current LTS. `net472` serves MAF's
.NET Framework users (R-003); `netstandard2.0` is impossible (L-004). `net9.0` is dropped. Support dates, checked
today against Microsoft's .NET support policy page and `releases-index.json`: .NET 8 (LTS) and .NET 9 (STS) both
reached end of support on 2026-11-10 (9's STS support was extended to 24 months, so it ended the same day as 8);
.NET 10 (LTS) and .NET 11 (STS) are supported until 2028-11-14. So `net8.0` is now out of support too. It stays
anyway, as in MEVD: MAF 1.28 still ships `net8.0` assets, apps still on .NET 8 or 9 keep a matching build, and it costs
one more test TFM. Revisit when MAF drops `net8.0`. No ADR covered target frameworks, so none is revised.

### L-026 · 2026-12-02 · change · Target `net11.0`, `net10.0`, `net8.0` and `net472` (L-025, R-001, R-003, L-004)

The library's `TargetFrameworks` is now `net11.0;net10.0;net8.0;net472`. The package has `lib/net11.0`, `lib/net10.0`,
`lib/net8.0` and `lib/net472`.

`net472` shims follow MEVD. `dotnet/eng/LegacySupport.props` compiles folders of `dotnet/src/LegacySupport/` into the
`net472` build only, each switched on by an `Inject*OnLegacy` property that the library csproj sets before importing it.
MEVD sets these in `src/Directory.Build.props`; there is one source project here, so they sit in its csproj. Copied
from MEVD: `CallerAttributes`, `DiagnosticAttributes` (for `[NotNull]`) and `IsExternalInit`. MEVD's `SystemIndex`,
`TrimAttributes` and `UnreachableException` are not copied, because the build doesn't need them (`System.Index` comes
from `Microsoft.Bcl.Memory`, which MAF brings in). Added: `RequiredMembers` (`required` members), `TimeProvider`
(`GetUtcNow` and `System` only, for `MongoDBRAGProvider`'s internal clock) and `BclPolyfills`. `BclPolyfills` uses
C# 14 extension members to add, with the .NET signatures, the static or instance members the code calls:
`ArgumentNullException.ThrowIfNull` (47 call sites), `SHA256.HashData`, `HMACSHA256.HashData`, `Convert.ToHexString`,
`float`/`double.IsFinite`, `Enum.GetValues<T>`, `string.Join(char, ...)`, `string.Create(IFormatProvider, ...)`,
`string.StartsWith(char)`, `Stopwatch.GetElapsedTime`, `ValueTask.CompletedTask`, `Stream.Write(ReadOnlySpan<byte>)`,
`KeyValuePair.Deconstruct`, `Enumerable.TakeLast` and a `CryptographicOperations.FixedTimeEquals` copied from the
runtime. So feature code has no `#if`. Two call sites changed instead, with the same result on every target: an array
range (`segments[..(i + 1)]` needs `RuntimeHelpers.GetSubArray`) became `string.Join(".", segments, 0, i + 1)`, and the
`Dictionary` copy constructor that takes an `IEnumerable` became `ToDictionary`. All the shims are internal.

`net472`-only `PackageReference`s, at the versions MAF 1.28.0's `.NETFramework4.7.2` dependency groups require (from the
`Microsoft.Agents.AI.Abstractions`/`Workflows` 1.28.0 nuspecs): `Microsoft.Bcl.AsyncInterfaces` 10.0.13,
`System.Text.Json` 10.0.13, `System.Threading.Tasks.Extensions` 4.6.3 and `System.Diagnostics.DiagnosticSource`
10.0.13. Like the other floors (L-024), each is an overridable property (`BclAsyncInterfacesVersion`,
`SystemTextJsonVersion`, `TasksExtensionsVersion`, `DiagnosticSourceVersion`). Fixed versions would have failed the weekly
compatibility run straight away: with today's latest `Microsoft.Extensions.AI.Abstractions` 11.0.1 and
`Microsoft.Extensions.Logging.Abstractions` 11.0.0, the `net472` restore failed with NU1605 (they need
`System.Text.Json`, `Microsoft.Bcl.AsyncInterfaces` and `DiagnosticSource` 11.0.0). The workflow now resolves and
passes the latest stable of all four. `.github/dependabot.yml` ignores version updates for them, like the other floors.

Tests: `dotnet/tests/Directory.Build.props` (as MEVD's `test/Directory.Build.props`) sets `NetFrameworkTfm` to `net472`
on Windows only and now holds the `xUnit1051` suppression that both test csprojs used to repeat. Only that one
suppression moved; MEVD's other test settings are not needed here. `MongoDB.AgentFramework.Tests` targets
`net11.0;net10.0;net8.0;$(NetFrameworkTfm)`. `IngestionSamples.Tests` stays `net11.0;net10.0` (its sample is
`net10.0`-only). For `net472` the test project also compiles `IsExternalInit`, because it sees both the library's copy
(through `InternalsVisibleTo`) and Docker.DotNet's (CS8356). It also references `System.Reflection.DispatchProxy`
4.8.2 for the test doubles, and has test-only shims in `tests/MongoDB.AgentFramework.Tests/LegacySupport/` (non-generic
`TaskCompletionSource`, `Task.WaitAsync`, `Order`, `File.ReadAllTextAsync`, `ValueTask.FromResult`,
`DateTimeOffset.UnixEpoch`, `RandomNumberGenerator.GetBytes`, `Array.Clear(Array)`, `Type.GetMethod` by generic
arity). Two test lines changed on every target: `IReadOnlySet<string>` became `ISet<string>`, and an array slice
pattern became `Skip(1)`. `PackageSmokeTest` targets `net11.0;net10.0;net8.0`. It has no `net472` target because the
compatibility workflow runs on Linux.

CI: on Windows (Evergreen's `windows-unit-tests` variant and the `windows-latest` job in `dotnet-build.yml`), the
existing `Category!=Integration` run now includes `net472`. Atlas Local needs Linux containers, so integration tests
stay on Ubuntu. No script needed a TFM change: `run-tests.sh` runs the solution on every test TFM, and the
`install-dependencies.sh` runtime list was already `10.0`/`8.0` (Task 6). Only comments changed. `9.0.x` is dropped
from the `setup-dotnet` steps in `dotnet-integration.yml`, `dotnet-security.yml` (two jobs) and
`dotnet-agent-framework-compatibility.yml`, because nothing targets `net9.0` now (L-012 kept it for `net9.0`).
Docs: `dotnet/README.md` "Supported frameworks", `dotnet/AGENTS.md`, `dotnet/CHANGELOG.md`.

Verified on macOS. The `net472` library builds with warnings as errors, and the `net472` test project compiles with
`-p:NetFrameworkTfm=net472`. The `net472` tests could not be run: there is no Windows machine, and they first run on
Windows CI. Full suite (Docker, `MONGODB_URI` unset): 983 passed and 2 skipped (R-026/R-027) on each of
net11.0/net10.0/net8.0, and 129 ingestion tests passed on each of net11.0/net10.0. Pack (`0.1.0-preview.1-ci.6e04add`) has all four `lib/` folders,
and the `net472` dependency group lists the four BCL packages. Smoke passed 11 and skipped 2 on each of
net11.0/net10.0/net8.0. `PackageSmokeTest` passed on each of net11.0/net10.0/net8.0. With the weekly run's floated
versions, the solution restored and built (including `net472` tests) and the unit tests passed.

### L-027 · 2026-12-02 · change · Strong-name the assembly (R-004, L-008, MEVD 89e6851)

The library and every other project under `dotnet/` are now strong-named with the MongoDB C# driver's checked-in key,
copied from `mongo-mevd-provider` as `dotnet/MongoDB.Driver.snk` (MEVD commit 89e6851, "Strong-name the assembly with
the MongoDB C# driver key"). `dotnet/Directory.Build.props` sets `SignAssembly`, `AssemblyOriginatorKeyFile` and the
`MongoPublicKey` property exactly as MEVD's commit does. Both `InternalsVisibleTo` entries carry
`Key="$(MongoPublicKey)"`: the library's to `MongoDB.AgentFramework.Tests`, and `samples/IngestionSamples`'s to
`IngestionSamples.Tests` (the sample's test doubles implement its internal interfaces, so that entry is a real friend
reference in a signed assembly). Tests use `System.Reflection.DispatchProxy`, not Moq/Castle, so no
`DynamicProxyGenAssembly2` entry was added. `AssemblyVersion` is left at its default, as MEVD does; the plan brief's
major-only `AssemblyVersion` is not applied (a deliberate follow-MEVD difference). The public key token
`94992a530f44e321` — the same identity as `MongoDB.Driver` and `MongoDB.VectorData` — is recorded in
`dotnet/CHANGELOG.md`, and the never-change rule in `dotnet/AGENTS.md` and `dotnet/evergreen/README.md`. This must
land before the first release: adding or changing the key afterwards is a binary break (L-008, R-004).

Verified on macOS: the public key token is `94992A530F44E321` on every target (net11.0/net10.0/net8.0/net472). Full
suite (Docker, `MONGODB_URI` unset): 983 passed and 2 skipped (R-026/R-027) on each of net11.0/net10.0/net8.0, and 129
ingestion tests passed on each of net11.0/net10.0. Pack `0.1.0-preview.1-ci.4d43bfe` has all four `lib/` folders; smoke
passed 11 and skipped 2 on each of net11.0/net10.0/net8.0.

### L-028 · 2026-12-02 · change · Package metadata, README and project-file cleanup (R-008, R-009, R-012, R-013, L-009)

Package metadata moves to `dotnet/Directory.Build.props`, as MEVD has it: `Authors` `MongoDB`,
`Company`/`Copyright` `MongoDB, Inc.`, `PackageLicenseExpression` MIT, `PackageProjectUrl`/`RepositoryUrl`
`https://github.com/mongodb/mongo-maf-provider` (L-009), `PublishRepositoryUrl`, `PackageRequireLicenseAcceptance`
false, and `PackageReadmeFile` README.md. A new `dotnet/Directory.Build.targets` adds `Microsoft.SourceLink.GitHub`
and packs `README.md`, for packable projects only. Because a relative path in an imported file resolves against the
*importing* project, the item is `$(MSBuildThisFileDirectory)README.md` — `dotnet/README.md`, the .NET README (R-008),
not the repo-root README that opens with Python install instructions.

The library csproj drops the moved metadata, the `Microsoft.SourceLink.GitHub` reference and the README item, and the
SDK defaults and redundant settings `DebugType portable`, `Deterministic`, `IncludeSymbols` and `SymbolPackageFormat`
(the pack script passes the symbols settings; `DebugType` stays at the SDK's portable default — a deliberate difference
from MEVD's `embedded`, because `pack-packages.sh` publishes a `.snupkg`). Its multi-paragraph comments are cut to one
line where a setting is non-obvious. `PublicApiAnalyzers`, `EnablePackageValidation`, `PackageOutputPath`, the PublicAPI
files and everything else functional stay.

The test projects drop their explicit `Microsoft.Agents.AI`/`Microsoft.Agents.AI.Workflows` (and
`Microsoft.Agents.AI.Abstractions`) references (R-012). They were redundant: the library's own
`Microsoft.Agents.AI.Workflows` reference pulls in `Microsoft.Agents.AI` (its nuspec depends on it), and both flow
transitively through the ProjectReference, so the tests compile and run unchanged. The comment's stated reason
(clean-restore asset flow through a ProjectReference) was wrong, as R-012 says.

`dotnet/README.md` (the packed readme) loses its Status paragraph describing CI internals, which named Evergreen and a
GitHub Actions build that are not live yet, and its relative links (`../docs/...`, `evergreen/README.md`) become
absolute `https://github.com/mongodb/mongo-maf-provider/...` links. The stale comments in `tests/PackageSmokeTest/`
that named the deleted `verify-package.ps1` and `ConsumerCacheVerification.ps1` now describe
`scripts/verify-agent-framework-compatibility.ps1`, the only thing that drives that project.

### L-029 · 2026-12-02 · change · Address final branch-review findings (R-001, R-002, R-003, R-008, R-009, R-012, R-045, R-046)

One fix wave for the final whole-branch review; no library behaviour change.

Release-facing docs. `dotnet/README.md` drops the "no version published, no `dotnet-v*` tag" sentence and the "1.0
gated on an upstream session-hosting contract" paragraph, which were false at the floor. Its Status table and Session
Store/Checkpoint sections no longer say MAF has "no public session-hosting persistence contract" or that the stores are
"verified 1.13.0 through 1.16.0": they now say the stores are tested at MAF 1.28, that MAF 1.28 ships a public
`AgentSessionStore`, and that adopting it is tracked as R-045. `dotnet/CHANGELOG.md` folds the never-published
`[Unreleased]` entries into `[0.1.0-preview.1]` (the version in the csproj was never published), drops its own "no
version published" sentence, corrects the Session Store known limitation the same way, and fixes the two stale
`github.com/mongo/ms-agent-framework-mongodb` links to `https://github.com/mongodb/mongo-maf-provider` (R-008, R-009,
R-045, R-046).

CI. `.github/workflows/dotnet-integration.yml` adds `--framework net11.0` to the test step, so each matrix leg runs one
TFM against the shared real Atlas cluster instead of all three concurrently (3x self-provisioned `aftest_*` databases
and search indexes, TRX overwritten per TFM). `.github/workflows/dotnet-build.yml` adds `timeout-minutes: 30` to both
jobs and `python/tests/contracts/fixtures/**` to both path filters, because the test project consumes
`python/tests/contracts/fixtures/history_contract.json`.

`dotnet/evergreen/run-smoke-tests.sh` backs up any pre-existing `dotnet/nuget.config` (any case variant) before it
starts and restores it from the trap, and the trap removes every NuGet config variant the run created. Previously it
overwrote a pre-existing `nuget.config` and deleted it on exit, and a stray `dotnet/NuGet.Config` was seen after some
runs.

Dependencies. `dotnet/Directory.Packages.props` drops the unreferenced `Microsoft.Agents.AI` `PackageVersion` (R-012
removed the last reference); `.github/dependabot.yml` drops the exact-name ignore for it, keeping the
`Microsoft.Agents.AI.*` pattern; L-023's "test-only `Microsoft.Agents.AI`" floor note is corrected (R-002, R-012).
RS0026/RS0027 move from `dotnet/src/.editorconfig` to `<NoWarn>` in the library csproj, so they are suppressed when
the project is built through a symlinked path (they fired from `/tmp` -> `/private/tmp`).

Docs. `dotnet/AGENTS.md` documents the integration-test contract (`await AtlasLocalFixture.EnsureStartedAsync()` before
reading `MongoTestEnvironment.Uri`, `MongoTestEnvironment.CreateDatabaseName(...)` dropped in `DisposeAsync`,
`[Trait("Category", "Integration")]`; both types in `tests/MongoDB.AgentFramework.Tests/Infrastructure/`) and corrects
the per-feature list to `--filter` category values (there is no `integration-ingestion` job; `integration-rag` is the
`integration-rag-vector` job). `docs/spec/README-dotnet.md` records R-001/R-002/R-003 as resolved (L-023, L-026). The
csproj's `<Version>` comment no longer cites `docs/spec` or a session-contract gate. ADR 0012's .NET status line cites
L-022 instead of "Task 9". `CONTRIBUTING.md`'s .NET release steps now require bumping `PackageSmokeTest`'s
`MongoDB.AgentFramework` package version with `<Version>`, and confirming the commit to be tagged has green Evergreen
and GitHub Actions runs before tagging (releases do not gate on the Windows or unit-test variants, as in MEVD)
(R-001, R-003, R-009, R-045).

Verified on macOS (Docker, `MONGODB_URI` unset): `dotnet build MongoDB.AgentFramework.slnx` succeeds with 0 warnings,
and the same library build from a symlinked path (`/tmp/af-symlink-check`) is also 0 warnings (with `-p:NoWarn=`
overridden the RS0026/RS0027 errors reappear, proving the analyzer runs there). Fast loop (`--framework net11.0
--filter "Category!=Integration"`): 972 + 126 passed, 0 failed. Pack `0.1.0-preview.1-ci.43ab480` and smoke (11 passed
/ 2 skipped on each of net11.0/net10.0/net8.0) run with a pre-existing untracked `dotnet/nuget.config` in place: the
file is byte-identical afterwards (`cmp`) and no other NuGet config remains; a second smoke run with no pre-existing
file leaves none behind. The three edited YAML files parse. `.github/dependabot.yml`, `dotnet-build.yml` and
`dotnet-integration.yml` parse with `yaml.safe_load`.

### L-030 · 2026-12-03 · decision · No `dotnet format --verify-no-changes` in the PR build

Not added back after Task 8 retired it. With no code-style rules in `dotnet/.editorconfig`, it would enforce only
default whitespace formatting (analyzer warnings already fail the build through `TreatWarningsAsErrors`), and
`mongo-mevd-provider` doesn't run it either. Revisit together with MEVD if the providers adopt shared style rules, in
which case `EnforceCodeStyleInBuild` is the better place to enforce them.

### L-031 · 2026-12-03 · change · Polish from an independent whole-branch review (R-045)

An independent review agent read the whole branch for cleanup, verbose comments and non-idiomatic .NET; no library
behaviour change.

Public docs. `MongoDBAgentSessionStore` and `MongoDBCheckpointStore` remarks no longer say MAF has no public session
persistence contract or cite "researched at 1.13.0 through 1.16.0"; they say MAF 1.28 provides `AgentSessionStore` and
the store doesn't derive from it yet (R-045). The checkpoint store's `CheckpointManager` paragraph about versions below
the floor, and its "version-gate behavior" wording, are gone.

CI and build. The four `dotnet-*.yml` workflows pin one version per action (checkout v7.0.1, setup-dotnet v6.1.0,
upload-artifact v7.0.2, the SHAs `dotnet-build.yml` already used); three had older pins. They use only the plain
`global-json-file`, `dotnet-version` and artifact inputs, but the changed workflows have not run yet.
`PackageSmokeTest.csproj` reads its `MongoDB.AgentFramework` version from the library csproj's `<Version>` instead of
repeating it, checked with `dotnet msbuild -getProperty`; `CONTRIBUTING.md` no longer asks for a second bump.

Docs and tests. Dated banners on the `docs/development` pages that still described the 1.13.0 floor, the version gate
or the removed packaging workflows (the release pages already had one). R-ID narration removed from three test
comments; `Skip` citations stay.

Not changed. `CapabilityResult` keeps `ToDictionary(..., StringComparer.Ordinal)`: `detectedValues` is an
`IReadOnlyDictionary`, and the `Dictionary` copy constructor that takes one and a comparer doesn't exist on `net472`.
References to `review-feedback.md` stay in durable files while the branch is in progress; they go with the doc.

Verified: `dotnet build MongoDB.AgentFramework.slnx -p:NetFrameworkTfm=net472` 0 warnings; fast loop 972 + 126 passed.


### L-032 · 2026-12-03 · change · RAG context is one User message; history keeps injected context out (R-026, R-027, R-047)

Found by running the two skipped end-to-end tests and a real RAG + history agent against Atlas Local: the model got a
`Tool` message with no tool call (R-026); `MongoDBChatHistoryProvider` stored injected context and replayed it next
to a fresh injection, so a chunk appeared twice from turn 2 (R-027); and with the real RAG provider on the same agent
`RunAsync` threw `InvalidCastException` serializing the `BsonDocument` in the message's `_rag_result` property (R-047).
MAF's default store filter only excludes `ChatHistory`-sourced messages, not `AIContextProvider`-sourced ones.

Decision (the user chose option B): `MongoDBRAGContextProvider` returns one `ChatRole.User` message with a
`TextContent` per chunk, each with its own `CitationAnnotation` whose `RawRepresentation` is the complete
`MongoDBRAGResult`. Per-chunk id, score and source moved from the message to the content's `AdditionalProperties`;
the message keeps only `_rag_generated`. `ResultKey` (`_rag_result`) is removed. Trade-off: chunk text is now
user-role, so it loses the "retrieved data is not instructions" separation the `Tool` role gave; documented in
`docs/development/rag/dotnet-rag-vector-search.md`.

`MongoDBChatHistoryProvider` defaults `StoreInputRequestMessageFilter` to external-source messages only; a filter set
in the options replaces the default. This also keeps Memory context out of history.

Tests: RAG context-provider unit tests rewritten for the new shape plus serialization, tagging and per-chunk citation
tests; three history unit tests (default filter, unserializable injected property, explicit filter replaces default).
The two skipped end-to-end tests now run, and two new real-database tests run history + RAG and history + Memory + RAG
on one agent over two turns. With the default filter disabled, all three history end-to-end tests fail.

Verified: full suite 993 tests on each of net8.0, net10.0 and net11.0 plus 129 ingestion tests, 0 skipped, 22 s wall;
`-p:NetFrameworkTfm=net472` build clean.

Follow-up from three independent reviews of the change (RAG shape, history filter, test coverage; the coverage review
also ran 11 mutations of the production code, all caught):

- The history fix is scoped to `MongoDBChatHistoryProvider`. Agent Framework's `InMemoryChatHistoryProvider`, which a
  `ChatClientAgent` creates when none is set, still stores context-provider output and replays it next to a fresh
  injection from turn 2. Not fixable here; documented, with `InMemoryHistoryInteropTests` pinning the supported
  `StorageInputRequestMessageFilter` setting.
- `SerializeMessage` also maps `InvalidCastException`, `NotSupportedException` and `InvalidOperationException` to
  `MongoDBMappingException`, so R-047's failure mode is a mapped error on the paths the default filter doesn't cover
  (opt-out filter, direct `SaveMessagesAsync`).
- `RAGQuickstart` and `MemoryAndRAG` read the per-chunk properties from the text parts (they read the message and
  printed nothing or `[unknown]`).
- Docs: the exact default predicate (`External` only; custom source types are dropped too), `ChatMessage.Text` joins
  chunks with no separator (decided to document it and keep one part per chunk), `TextSearchProvider` emits one
  formatted string, and in a `ChatClientAgent` run the RAG query only ever sees the current external message.
  `dotnet-history.md` records the deviation from the spec; CHANGELOG notes both behavior changes.
- Tests added: unserializable message mapping, direct save bypasses the filter, all-filtered batch, custom source
  type, null source name, JSON carries no result metadata, in-memory history with the external-only filter, streaming
  and non-streaming history + RAG, embedded queries never contain chunk text, and both Memory/RAG provider orders.

### L-033 · 2026-12-03 · change · Start an upstream issues list in the review doc (L-032)

`docs/review-feedback.md` gets an "Upstream issues" section with its own IDs (`U-001` onwards) for problems in
dependencies that we work around or document but can't fix here: the in-memory chat history storing context-provider
messages (U-001), `ChatMessage.Text` joining text parts with no separator (U-002), and NuGet restore breaking under a
symlinked path (U-003, needs a minimal repro). None is filed yet. The Google Doc copy doesn't have it.

### L-034 · 2026-12-03 · change · Fixes from the final whole-branch review (L-029, L-031)

Four independent reviewers read the whole branch (CI and release machinery, the packed artifact and API, claims against
reality plus security, whole-suite coverage and health). No blockers. Fixed here, on the fundamentals branch because
that is where each problem was introduced; the coverage and test-double work is split out. L-032 and L-033 are logged on
the RAG/history branch, which stacks on this one.

SourceLink was broken in every shipped PDB: the explicit `Microsoft.SourceLink.GitHub` reference in
`Directory.Build.targets` makes the SDK suppress its own built-in SourceLink targets (`SuppressImplicitGitSourceLink`
when the package's `PkgMicrosoft_SourceLink_Common` property is set) while the package's own targets are never
imported, so no `.sourcelink.json` was generated; a stale `net9.0` file from the dropped target masked it. The reference
and its `PackageVersion` are removed. `evergreen/verify-sourcelink.sh` fails a pack when a Release build has no SourceLink
file for any target framework (skipped without an `origin` remote); `pack-packages.sh` and the PR build run it. Checked
by packing: all four PDBs carry the GitHub mapping and no local paths, and the check fails when a file is removed.

Credentials: `fetch-kondukto-token.sh` and `sign-packages.sh` wrote `kondukto_credentials.env` and `signing-envfile` into
the working tree with default permissions (the signing file appended on every run). Both now live under the git-ignored
`artifacts/`, are created readable only by the current user, and the signing file is removed after use; both names are
also in `.gitignore`. `sign-packages.sh` is sourced by Evergreen, so it uses a subshell umask and no trap. The jsign
command line lost its confusing nested quotes but expands the same. Not run end to end (no credentials).

Test infrastructure: `AtlasLocalFixture` publishes the unauthenticated container port on `127.0.0.1` only (checked with
`docker ps`; this breaks a remote `DOCKER_HOST`, which the user accepted). Test runs pass `--blame-hang-timeout 10m
--blame-hang-dump-type none` in `run-tests.sh`, the smoke script and the workflows, so a single hung test is killed
(checked: a 4 s timeout aborts a run and names the test). Workflows: `timeout-minutes` on the integration and
compatibility jobs, concurrency groups on the build and integration workflows, `matrix.version` passed through `env:`, the
integration preflight requires only `MONGODB_URI` (`MONGODB_DATABASE` is read only by the RAG tests in pre-provisioned
mode), the PR build's pack step passes `--include-symbols -p:SymbolPackageFormat=snupkg` so the upload finds a symbols
package, and CodeQL builds `MongoDB.AgentFramework.slnx` explicitly (`build-mode: manual`) because autobuild looks for
`.sln`/`.csproj`.

Other: `push-packages.sh` wait loop now increments its counter (inherited bug from `mongo-efcore-provider`, which should
be told); symbols already go to the symbol server because `dotnet nuget push` pushes a `.snupkg` beside the `.nupkg`
unless `--no-symbols` is passed (a comment records this; the user decided symbols should be published). A package icon
is added, the same `packageIcon.png` that `mongo-efcore-provider` and the C# driver ship. The ADR 0012 index row cites
L-022, the compatibility matrix doc describes the removed `dotnet-quality.yml` in the past tense, a csproj comment records
that the packed net11.0 dependency group omits `Microsoft.Extensions.Logging.Abstractions` (it arrives transitively), and
`evergreen/README.md` documents the new script, credential location and timeout.

Not changed. The 18 public overrides without a `<summary>` already have `<inheritdoc />`, the standard form. The
reviewer's suggestion to add an explicit `Microsoft.NETFramework.ReferenceAssemblies.net472` reference was not applied: it
can't be checked without Windows, and the first Windows CI run will show whether the targeting pack is present.

Verified on macOS: `-p:NetFrameworkTfm=net472` build 0 warnings; full suite on net8.0, net10.0 and net11.0 plus the
ingestion tests all pass (the two R-026/R-027 skips still exist on this branch); `TEST_SUITE=unit bash
dotnet/evergreen/run-tests.sh` exits 0; the four workflows parse; the shell scripts pass `bash -n`.

### L-035 · 2026-12-03 · decision · Chat History stores exact JSON bytes, schema version 3 (R-029)

Messages were stored by parsing the serializer's JSON into a `BsonDocument`, which retypes numbers by heuristic and so
isn't exact. Decided: store the serializer's UTF-8 bytes as BSON Binary, as the session and checkpoint stores already do.
Nothing queries inside the payload, so it needn't be structured. `schema_version` becomes 3 and version 1 and 2 documents
are rejected with a migration error, not read or migrated, because the package is unreleased. Revises ADR 0008. The
test-double fidelity work was split off to its own slice.

### L-036 · 2026-12-03 · change · Chat History exact-bytes storage (L-035, R-029)

`SerializeMessage` and `DeserializeMessage` use `SerializeToUtf8Bytes` / `Deserialize<ChatMessage>(bytes)`; the batch
fingerprint hashes the payload bytes (Base64). `SchemaVersion` is 3 (`PublicAPI.Unshipped.txt` updated). The shared
`history_contract.json` fixture still says schema 2 because it belongs to Python; the .NET contract test no longer
asserts the schema version against it. New tests: exact read-back of numbers and text (unit and real Atlas Local),
stored bytes equal the serializer's, v2 and non-Binary payloads rejected, retry with equal separate instances converges.

What the old path did, found by probing each value on its own: `ulong.MaxValue` and `decimal.MaxValue` threw a raw
`OverflowException` from `BsonDocument.Parse` (not a `MongoDBMappingException`, so the whole save failed); `1.50m` came
back `1.5`, `-0.0` came back `0`, `double.Epsilon` and `1e300` came back respelled, and 28-digit decimals collapsed to
doubles. `long` values beyond 2^53, `long.MinValue`, `1.0m` and `0.1 + 0.2` survived, so the review's "large integers"
only applies beyond `long`.

Final review (fresh reviewer) found three Important issues, all fixed with tests that failed first: a corrupt stored
payload (for example a `data:` URI content with a bad URI) escaped as a raw `UriFormatException` because
`FormatException` was dropped from the read catch; NaN or infinity in a message escaped as a raw `ArgumentException`
on save (older than this change); and the developer guide and README still described schema 2. Both catch filters now map
`JsonException`, `FormatException`, `ArgumentException`, `NotSupportedException` and `InvalidOperationException`. Known and
left: a write that collides with a v2 document of the same explicit message id reports a generic duplicate-identity
`MongoDBPersistenceException`, not a version message; and "equal" messages whose `AdditionalProperties` were built in a
different order serialize to different bytes, as they did before.

Coverage review (three fresh reviewers: unit gaps by mutation sweep, real-Atlas gaps, adversarial correctness) added tests
for the pre-insert duplicate check, fingerprint covering the exact bytes (including `1.50m` against `1.5m`), explicit-id
retry from a new instance, v2 documents and reservations, a JSON `null` / truncated / non-object / invalid-UTF-8 payload,
unserializable values writing nothing, one-value-per-case read-back, mapping telemetry, and on real Atlas: stored bytes and
subtype, latest-N window, partial-write retry by a new instance, v2 documents in a real collection and clearing them,
corrupt payloads, and a message near the 16 MB limit. The reviewers also found two older product bugs, confirmed on real
Atlas and not fixed here (tests for them would fail, so they are not landed): two concurrent first writers to a new session
often fail with E11000 on the sequence-counter upsert, and a message over 16 MB throws a raw `FormatException` after the
counter and reservation were written.
The two older bugs are logged as R-048 and R-049 in the review doc, and replacing the hand-written test doubles with real-server
tests is tracked as R-050.
Second review round (regressions, consequences, test risks): a null element in a direct batch now fails with
`MongoDBMappingException` as before, not a raw `NullReferenceException` (test first); the E2E tool-call test also asserts
two requests and that the replayed content is new instances; theory switches throw on an unknown case; duplicate and
reservation tests assert the message, not only the type. Found and recorded, not fixed: exact bytes store escaped text, so
escape-heavy messages (emoji, quotes) reach the 16 MB limit sooner than before (added to R-049); duplicate checks now depend
on exact bytes, so nodes on different serializer versions can disagree during a rolling upgrade.
Third-round doc fixes: ADR 0008's revision is scoped to .NET (banner, section title, index row) because Python stays on schema 2;
CHANGELOG entry; version 1 documents are skipped, not rejected (no scope discriminator), so the docs and the error text now say
only version 2 is rejected, and that a migration must deserialize and re-serialize (a naive JSON conversion gives bytes the
duplicate check rejects); mixed-version and rollback behavior documented. Known and left: the sequence counter of an upgraded
session keeps `schema_version` 2 (it is never checked); the shared fixture's `schema_version` is now checked by neither language.
Known and left: the unsupported-version message was reworded to say only version 3 is readable; `RetryStateVersion` is
unchanged, so retry entries keyed by old fingerprints in a persisted session are never matched or pruned.

Verified: new tests failed first on the old code (the retry test too, because of the overflow); the whole History,
EndToEnd, telemetry and API tests pass on net11.0 including the real Atlas Local test; mutation check (bytes pushed
back through `BsonDocument.Parse`) fails the exact read-back tests on both the double and Atlas Local; full
`dotnet test MongoDB.AgentFramework.slnx` passes on net8.0, net10.0 and net11.0; `-p:NetFrameworkTfm=net472` builds with
0 warnings. Not verified: the `net472` tests (can't run on macOS) and CI.

### L-048 · 2026-12-10 · change · Raise the `System.Text.Json` floor to 10.0.16 (GHSA-jhxf-6qff-p2jg)

- **Why:** the advisory (high, denial of service, published 2026-12-10) covers `System.Text.Json` 10.0.13, so NuGetAudit failed restore (NU1903)
  repo-wide. Fixed in 10.0.16 (11.0.1 for 11.x). Policy D3: raise the floor; no release exists yet, so this ships in 0.1.0-preview.1.
- **Change:** `SystemTextJsonVersion` and `BclAsyncInterfacesVersion` (which `System.Text.Json` 10.0.16 requires; NU1605 otherwise) are 10.0.16.
  `System.Text.Json` is now a direct reference on every target framework, not `net472` only: on `net8.0` it came transitively from
  `Microsoft.Extensions.AI.Abstractions` at its own minimum (10.0.13), so a `net472`-only bump left `net8.0` on the vulnerable version
  (`net10.0` and `net11.0` had no `System.Text.Json` package at all). The packed nuspec lists it for `net8.0` and `net472`; NuGet prunes it
  for `net10.0` and `net11.0`, where it is part of the runtime, so the floor cannot protect those consumers: they must update their .NET
  runtime to 10.0.16 / 11.0.1, which the advisory also covers (`Microsoft.NETCore.App.Runtime.*` 10.0.0-10.0.15 and 11.0.0). AGENTS.md,
  the CHANGELOG, the library csproj comment, the `Directory.Packages.props` comment, the dependabot comment and the compatibility
  workflow's comment updated; the workflow's logic and the dependabot ignore need no change (they go through the property).
- **Other packages in the advisory:** on macOS, `Microsoft.Bcl.Cryptography` and `System.Formats.Cbor` were not in the graph and
  `dotnet list package --vulnerable --include-transitive` reported nothing for any project after the change. But restore on macOS skips
  the `net472` test target, so that check missed the `net472` test graph, where `Microsoft.Bcl.Cryptography` is (L-049).
  `Microsoft.NETCore.App.Runtime.*` is the shared runtime (see above).
- **Verified:** restore with the audit on, unit tests on `net11.0`, and the packed nuspec lists `System.Text.Json` 10.0.16 in the `net8.0`
  and `net472` groups. **Not verified on this branch:** integration tests, the smoke test, `net472` runtime (it cannot run on macOS) and Windows CI.

### L-049 · 2026-12-10 · change · Lift `Microsoft.Bcl.Cryptography` to 10.0.16 in the `net472` test graph (GHSA-jhxf-6qff-p2jg)

- **Why:** L-048 checked on macOS, where restore skips the `net472` target of the test project, so it missed that target. There, `Testcontainers`
  -> `SSH.NET` 2026.0.0 -> `Microsoft.Bcl.Cryptography` 10.0.10 failed NuGetAudit (NU1903). Test-only; the library's graph and nuspec are unchanged.
- **Change:** `Microsoft.Bcl.Cryptography` 10.0.16 (first patched 10.x) in `Directory.Packages.props`, and a `net472`-only `PackageReference` in
  `MongoDB.AgentFramework.Tests`. Audit stays on. No Dependabot change (test packages still get updates).
- **Verified:** `net472` restore (audit on), `net472` compile with 0 warnings and `dotnet list package --vulnerable --include-transitive` clean on
  macOS; unit tests on `net11.0`. **Not verified:** `net472` runtime and Windows CI.
