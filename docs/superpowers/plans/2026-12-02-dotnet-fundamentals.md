# .NET Fundamentals Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development to implement this plan
> task-by-task (chosen by the user on 2026-12-02). Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Make `MongoDB.AgentFramework` build, test and release like MongoDB's other .NET packages, and give working
agents a fast, reliable inner loop that includes real-MongoDB tests, before any of the review's design fixes start.

**Architecture:** Task 0 makes the up-front specs reference-only for .NET (L-006). Phase A fixes the inner loop (SDK
pinning, shared build props, xUnit v3, a local Atlas container for integration tests, an end-to-end agent test, agent
instructions), so that every later change is verified against real MongoDB. Phase B moves packaging, CI and release
to Evergreen, following `mongo-mevd-provider` (which follows `mongo-efcore-provider`), then makes the package itself
idiomatic: dependency ranges, target frameworks, signing, project-file cleanup. Every decision and change is recorded
in `docs/worklog.md`.

**Tech Stack:** .NET SDK 11.0.100, C#, MSBuild central package management, xUnit v3 on VSTest, Testcontainers with
`mongodb/mongodb-atlas-local`, MongoDB.Driver 3.x, Microsoft Agent Framework (MAF), Evergreen with Garasign signing,
GitHub Actions for pull-request builds.

**Spec:** [`docs/review-feedback.md`](../../review-feedback.md) (review items `R-NNN`). Background:
[`docs/overview-agent-framework-and-integration.md`](../../overview-agent-framework-and-integration.md). Log:
[`docs/worklog.md`](../../worklog.md). Reference implementation for build, CI and release:
`~/code/mongo-mevd-provider` (commit `ff59dba`, 2026-12-01), especially its `evergreen/README.md`.

## Global Constraints

- Scope is `dotnet/` only, plus the .NET workflows in `.github/`. Do not touch `python/`.
- All commands run from `dotnet/` unless stated. Run tests with `MONGODB_URI` and `MONGODB_DATABASE` **unset** unless a
  step says otherwise; integration tests then use a per-process Atlas-local container (Task 4).
- Work on branch `dotnet-fundamentals`, cut from `main` at `7ca92cd`. One commit per task. Remotes: `origin` is the
  user's fork (`ajcvickers/ms-agent-framework-mongodb`), `upstream` is `mongodb-developer/ms-agent-framework-mongodb`
  (read-only for us). Push only to `origin`, and only when the user asks.
- Commit subjects follow the repo's Conventional Commits style, for example `build(dotnet): ...`,
  `test(dotnet): ...`, `docs(dotnet): ...`.
- Every task ends by appending an entry to `docs/worklog.md` (format in that file) and citing the `R-NNN` items it
  addresses.
- The specs in `docs/spec/` are reference only for .NET (`docs/spec/README-dotnet.md`, L-006). Don't edit them for
  .NET-only changes. The ADRs in `docs/decisions/` are the decision record: if a task overturns one, revise or
  supersede it in the same task and record it in the log. Behaviour rules that matter live in tests (Task 0 Step 2).
- Where build, test, packaging or release conventions are in question, do what `mongo-mevd-provider` does unless this
  plan says otherwise, and log any deliberate difference.
- Keep the build green with `TreatWarningsAsErrors`. Do not add `NoWarn` entries to get past a warning without
  logging why.
- Every task must leave `dotnet test` green: the full suite, including integration tests against the container.

## Baseline (measured 2026-12-02 on `main` at `7ca92cd`)

| What | Today |
| --- | --- |
| Build | 1 library (`net8.0;net9.0;net10.0`), 14 samples and 2 test projects, all `net10.0`, plus `PackageSmokeTest` (outside the solution). No `global.json`, so the machine default SDK (11.0.100 here) is used. |
| Unit tests | 1,100 pass in about 5 s (`MongoDB.AgentFramework.Tests` 974, `IngestionSamples.Tests` 126), xUnit v2. |
| Line coverage | 88.7% overall without MongoDB (`History` 89.6%, `Memory` 85.0%, `Persistence` 87.2%, `RAG` 90.9%, `Internal` 91.4%). |
| How MongoDB is faked | About 2,500 lines of hand-written `DispatchProxy` fakes of `IMongoClient`/`IMongoCollection`, one copy per feature (`*/*TestDoubles.cs`). The coverage number therefore says nothing about real driver or server behaviour. |
| Integration tests | 13, skipped unless `MONGODB_URI` and `MONGODB_DATABASE` are set. CI runs them only against a real Atlas cluster (repository secrets) on push to `main` and weekly, never on pull requests. |
| Integration tests against `mongodb/mongodb-atlas-local` | 10 pass and 3 RAG tests fail, taking 4 minutes. One expects pre-provisioned indexes (`MongoDBIndexMissingException`). Two time out after 2 minutes waiting for documents to become searchable. |
| End-to-end agent test | None. No test or sample runs a `ChatClientAgent` with these providers (R-044). |
| CI and release | GitHub Actions only. PR build (`dotnet-quality.yml`): format check, Release build, unit tests, pack plus bespoke package verification, sample builds. Release, attestation and SBOM workflows, backed by 43 PowerShell scripts (R-010). MongoDB's other .NET packages use Evergreen instead. |

## Decisions to confirm before starting

Each has a recommended default that the tasks below assume. Record the outcome of each as a `decision` entry in
the log before executing the tasks that depend on it.

| # | Decision | Recommended default | Affects |
| --- | --- | --- | --- |
| D1 | Library target frameworks | `net11.0;net10.0;net8.0;net472`, the same as `mongo-mevd-provider`. `net472` for MAF's .NET Framework users (R-003, L-004); `net8.0` because MAF 1.28 still ships it; `net10.0` is the current LTS; `net11.0` is current, and MEAI already ships `net11.0` assets (closes R-001). Drop `net9.0`. Check the support dates of .NET 8 and 9 before finalising. | Tasks 6, 10 |
| D2 | Strong naming (R-004) | **Decided (L-008): strong-name, and Authenticode-sign the package.** Microsoft's library guidance says to strong-name open-source libraries that target .NET Framework, across all TFMs, and never to add, remove or change the key after release. Package signing (Task 8) is complementary, not a replacement. The user is adding strong naming to `mongo-mevd-provider` first; Task 11 follows MEVD's implementation. | Tasks 8, 11 |
| D3 | Dependency ranges | Minimum-only, never upper bounds (R-002). A bare version is a floor: the oldest version we compile and test against, and what apps get by default, since NuGet picks the lowest version that satisfies every constraint. Policy: (1) a floor is the lowest version we test that has no known vulnerability; (2) we test at the floors on every PR and at the latest versions weekly; (3) a security fix in a dependency means raising its floor in a patch release; (4) floors otherwise move only when we need a newer API, not on every upstream release. Apps can always take a newer or patched version themselves without waiting for us. Starting floors: MAF `1.28.0`, `Microsoft.Extensions.AI.Abstractions` `10.11.0` (MAF 1.28's floor), `Microsoft.Extensions.Logging.Abstractions` `10.0.9`, `MongoDB.Driver` `3.14.1`. | Task 9 |
| D4 | Runtime MAF assembly-version check in the session and checkpoint stores | Remove it (R-043, R-046). NuGet resolution plus the compatibility workflow replace it. | Task 9 |
| D5 | Packaging, CI and release (R-010) | An Evergreen project modelled on `mongo-mevd-provider`: Windows and Ubuntu test variants, pack, Garasign Authenticode signing, and on a release tag smoke tests against the packed package, NuGet push and SSDLC reports. Plus a minimal GitHub Actions pull-request build like MEVD's `Build.yml`. This retires the 43 PowerShell scripts and the release, attestation and SBOM workflows. The user creates the Evergreen project and its variables, as they did for MEVD. | Task 8 (simplifies 9, 10, 12) |
| D6 | Package metadata (R-009) | As `mongo-mevd-provider`: `Authors` `MongoDB`, `Company` `MongoDB, Inc.`, `Copyright` `Copyright MongoDB, Inc. All rights reserved.`, license `MIT`. Publishing through MongoDB's Evergreen NuGet key settles ADR 0013's publishing identity. **Decided (L-009):** the repository's final home is `https://github.com/mongodb/mongo-maf-provider`, which sets `PackageProjectUrl` and `RepositoryUrl`. Optional: the EF provider's `packageIcon.png`. | Task 12 |
| D7 | Integration tests in the default `dotnet test` run | Yes. They run against a local container, and the fast loop filters them out explicitly. | Task 4 |

---

## Phase A: a fast, reliable inner loop

### Task 0: Make the specs reference-only for .NET

Carries out L-005 as amended by L-006. The specs stay in `docs/spec/` because Python still uses them.
`docs/spec/README-dotnet.md` and the pointer at the top of `docs/spec/README.md` were written on 2026-12-02 and are
committed with this task.

**Files:**
- Commit: `docs/spec/README-dotnet.md`, `docs/spec/README.md` (one-line pointer)
- Modify: `.github/copilot-instructions.md`, `docs/decisions/README.md`
- Modify or create: tests for the behaviour rules in Step 2

- [ ] **Step 1: Scope the spec governance away from .NET**

`.github/copilot-instructions.md` makes the specs canonical, every `MUST` a release blocker, and any `SHOULD`
override an ADR. Don't delete that text, since Python still follows it; scope it to Python and add, directly after
it:

```markdown
## .NET sources of truth

For the .NET package, the specs are reference only; see `docs/spec/README-dotnet.md`. .NET behaviour is defined by
the code and its tests, the ADRs in `docs/decisions/` that still hold (a change that overturns one revises or
supersedes it), and `docs/worklog.md`. .NET working instructions: `dotnet/AGENTS.md`.
```

Make the same scoping change to the precedence rules in `docs/decisions/README.md`. The file is shared with Python,
so show the user the diff before committing.

- [ ] **Step 2: Make sure the behaviour rules that matter are tests**

For each rule below, find the test that enforces it (`git grep` the test folders). Where there is none, add one in
that feature's test folder, written so that it fails if the rule is broken. List each rule and its test in the log
entry.

1. RAG never builds a pipeline from model-generated input: the query text appears only as `queryVector` input or
   `$search` `text.query`, never as a field name, filter or stage (`RAG/` tests over `RAGPipelineBuilder`).
2. Scope and tenant filters are inside `$vectorSearch.filter` (and `$search` `compound.filter`), not in a later
   `$match` (`Memory/` and `RAG/` pipeline tests).
3. Runtime providers never create indexes during retrieval or persistence (index-management tests; R-017's explicit
   `EnsureVectorSearchIndexAsync` is a separate method and is tracked there).
4. Connection strings and credentials never appear in exception messages or logs (`Observability/` tests).

- [ ] **Step 3: Triage the ADRs**

Add a status line to each ADR that the review overturns, and list all 18 with their status in
`docs/decisions/README.md`. Starting point, to confirm with the user: 0012 (session store has no MAF contract) and
0018 (runtime version gate) are revised by R-045 and Task 9; 0014 (tested ranges as upper bounds) is revised by Task 9;
0011 (staged quality gates tied to the spec) and 0013 (publishing governance, still proposed) are revised by Task 8's
move to Evergreen. The rest stand. ADRs are shared with Python: where an ADR still holds for Python, revise it for
.NET only and say so in the ADR.

- [ ] **Step 4: Verify, log and commit**

Run: `dotnet build MongoDB.AgentFramework.slnx && dotnet test MongoDB.AgentFramework.slnx`
Expected: green; Step 2's new tests pass.

```bash
git add docs/spec/README-dotnet.md docs/spec/README.md .github/copilot-instructions.md docs/decisions dotnet docs/worklog.md
git commit -m "docs: make the specs reference-only for .NET; pin key behaviour rules in tests"
```

### Task 1: Pin the SDK with `global.json`

Addresses R-007.

**Files:**
- Create: `dotnet/global.json`
- Modify: `.github/workflows/dotnet-*.yml` (every `actions/setup-dotnet` step; Task 8 replaces most of these workflows)

- [ ] **Step 1: Create `dotnet/global.json`, the same as `mongo-mevd-provider`'s**

```json
{
  "sdk": {
    "version": "11.0.100",
    "rollForward": "latestMinor",
    "allowPrerelease": true
  }
}
```

- [ ] **Step 2: Verify the SDK resolves and the build still passes**

Run: `dotnet --version && dotnet build MongoDB.AgentFramework.slnx`
Expected: `11.0.1xx` or later 11.x, then `0 Error(s)`.

- [ ] **Step 3: Point CI at it**

In each `setup-dotnet` step, add `global-json-file: dotnet/global.json` and keep the existing `dotnet-version:`
lines only for runtimes the tests need (`8.0.x`, `10.0.x`).

- [ ] **Step 4: Log and commit**

Append `L-NNN · change · Pin SDK 11.0.100 with global.json (R-007)`.

```bash
git add dotnet/global.json .github/workflows docs/worklog.md
git commit -m "build(dotnet): pin SDK with global.json"
```

### Task 2: Shared build props, central package management, CA2007

Addresses R-006 and R-020.

**Files:**
- Create: `dotnet/Directory.Build.props`, `dotnet/Directory.Packages.props`
- Move: `dotnet/src/MongoDB.AgentFramework/.editorconfig` to `dotnet/.editorconfig` (repo-wide rules), and add a small
  `dotnet/src/.editorconfig` for library-only rules
- Modify: every `*.csproj` under `dotnet/` (remove `Version=` from `PackageReference` and duplicated properties)

- [ ] **Step 1: Create `dotnet/Directory.Build.props`, following `mongo-mevd-provider`'s**

```xml
<Project>

  <PropertyGroup>
    <LangVersion>latest</LangVersion>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
    <IsPackable>false</IsPackable>
  </PropertyGroup>

  <PropertyGroup>
    <ContinuousIntegrationBuild Condition="'$(CI)' == 'true'">true</ContinuousIntegrationBuild>
    <EmbedUntrackedSources>true</EmbedUntrackedSources>
  </PropertyGroup>

</Project>
```

The library sets `<IsPackable>true</IsPackable>` itself. Package metadata moves here in Task 12. Samples currently
build without `TreatWarningsAsErrors`; if they fail with it, fix the warnings rather than opting them out, and log
anything non-trivial.

MEVD also sets `<AnalysisLevel>latest</AnalysisLevel>`. Add it, build, and count the new warnings. If there are more
than about 50, remove it again and log a follow-up instead of growing this task.

- [ ] **Step 2: Create `dotnet/Directory.Packages.props` with today's versions (no version changes in this task)**

```xml
<Project>
  <PropertyGroup>
    <AgentFrameworkVersion Condition="'$(AgentFrameworkVersion)' == ''">[1.13.0,1.17.0)</AgentFrameworkVersion>
  </PropertyGroup>
  <ItemGroup>
    <PackageVersion Include="Microsoft.Agents.AI.Abstractions" Version="$(AgentFrameworkVersion)" />
    <PackageVersion Include="Microsoft.Agents.AI.Workflows" Version="$(AgentFrameworkVersion)" />
    <PackageVersion Include="Microsoft.Extensions.AI.Abstractions" Version="[10.7.0,11.0.0)" />
    <PackageVersion Include="Microsoft.Extensions.Logging.Abstractions" Version="[10.0.9,11.0.0)" />
    <PackageVersion Include="MongoDB.Driver" Version="[3.10.0,4.0.0)" />
    <PackageVersion Include="Microsoft.CodeAnalysis.PublicApiAnalyzers" Version="5.6.0" />
    <PackageVersion Include="Microsoft.SourceLink.GitHub" Version="10.0.401" />
    <PackageVersion Include="Microsoft.NET.Test.Sdk" Version="17.14.1" />
    <PackageVersion Include="xunit" Version="2.9.3" />
    <PackageVersion Include="xunit.runner.visualstudio" Version="3.1.4" />
    <PackageVersion Include="coverlet.collector" Version="6.0.4" />
  </ItemGroup>
</Project>
```

`PackageSmokeTest` sits outside the solution and consumes the packed package. Give it
`<ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>` so it keeps its explicit versions until Task 8
retires it.

- [ ] **Step 3: Strip versions and duplicated properties from the project files**

Remove `Version="..."` from every `PackageReference`, the per-project `AgentFrameworkVersion` property groups, and
`Nullable`/`ImplicitUsings`/`TreatWarningsAsErrors`/`IsPackable false` lines that now come from
`Directory.Build.props`. Keep `OutputType`, `TargetFramework(s)` and `NoWarn` lines.

- [ ] **Step 4: Enable CA2007 for library code only**

In `dotnet/src/.editorconfig`:

```ini
[*.cs]
dotnet_diagnostic.CA2007.severity = error
```

- [ ] **Step 5: Verify that nothing changed except where versions are declared**

Run: `dotnet build MongoDB.AgentFramework.slnx && dotnet test MongoDB.AgentFramework.slnx`
Expected: build succeeds with CA2007 on; the same 1,100 tests pass. To show CA2007 is live, temporarily remove one
`.ConfigureAwait(false)` in `src/`, confirm the build fails with `CA2007`, then restore it.

Run: `dotnet build -p:AgentFrameworkVersion=1.16.0 MongoDB.AgentFramework.slnx`
Expected: succeeds. This shows the compatibility workflow's override still flows through central package management.

- [ ] **Step 6: Log and commit**

Append a `change` entry citing R-006 and R-020.

```bash
git add -A dotnet docs/worklog.md
git commit -m "build(dotnet): central package management, shared props, CA2007"
```

### Task 3: Move tests to xUnit v3

Addresses R-014. Uses the same test stack as `mongo-mevd-provider`: xUnit v3 on VSTest, so `dotnet test --filter`
and the JUnit logger that Evergreen reads both work unchanged. Do this before Task 4, which uses xUnit v3 assembly
fixtures and dynamic skips.

**Files:**
- Modify: `dotnet/Directory.Packages.props`, both test `*.csproj`
- Modify: the custom integration attributes (`MongoIntegrationFact`, `MongoHistoryIntegrationFact`,
  `MongoPersistenceIntegrationFact`, and the ingestion-test equivalents) and any test code using v2-only APIs

- [ ] **Step 1: Swap packages**

In `Directory.Packages.props`, replace the `xunit`, `xunit.runner.visualstudio` and `Microsoft.NET.Test.Sdk` entries
with MEVD's set (keep `coverlet.collector`):

```xml
<PackageVersion Include="xunit.v3" Version="3.2.2" />
<PackageVersion Include="xunit.runner.visualstudio" Version="4.0.1" />
<PackageVersion Include="Microsoft.NET.Test.Sdk" Version="18.12.0" />
<PackageVersion Include="JunitXml.TestLogger" Version="7.1.0" />
```

Test projects reference all of these plus `coverlet.collector`, and set `<OutputType>Exe</OutputType>`, which xUnit
v3 requires.

- [ ] **Step 2: Replace the integration attributes with a trait plus a dynamic skip**

Every integration test gets `[Trait("Category", "Integration")]`. The custom `Skip`-in-constructor attributes go:
Task 4 makes MongoDB always available, so a missing database becomes a failure rather than a silent skip. Until Task
4 lands, keep the skip with `Assert.SkipWhen(string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MONGODB_URI")), "...")`
at the start of each integration test.

- [ ] **Step 3: Fix compile errors from the v2-to-v3 API changes**

Typical ones are `ITestOutputHelper` moving to the `Xunit` namespace, `IAsyncLifetime` returning `ValueTask`,
`Assert.ThrowsAsync` signatures, and `[Collection]` definitions. Follow the xUnit v3 migration guide
(https://xunit.net/docs/getting-started/v3/migration).

- [ ] **Step 4: Verify the same tests run**

Run: `dotnet test MongoDB.AgentFramework.slnx`
Expected: 1,100 passed, 13 skipped (MongoDB not configured yet).

Run: `dotnet test MongoDB.AgentFramework.slnx --filter "Category!=Integration"`
Expected: 1,100 passed, 0 skipped. This is the fast loop.

Run: `dotnet test MongoDB.AgentFramework.slnx --collect:"XPlat Code Coverage" --results-directory /tmp/af-coverage`
Expected: a `coverage.cobertura.xml` per test project.

The existing `invoke-test-projects-with-trx.ps1` keeps working, because VSTest's `trx` logger is unchanged. Task 8
retires it.

- [ ] **Step 5: Log and commit**

```bash
git add -A dotnet docs/worklog.md
git commit -m "test(dotnet): move to xUnit v3"
```

### Task 4: Run integration tests against a per-process Atlas-local container

The core of the inner loop: real MongoDB semantics (unique indexes, transactions, TTL, `$vectorSearch`, `$search`,
`$rankFusion`) are tested locally and on every pull request, with no secrets. `mongo-mevd-provider`'s conformance
tests do the same.

**Files:**
- Create: `dotnet/tests/MongoDB.AgentFramework.Tests/Infrastructure/AtlasLocalFixture.cs`
- Create: `dotnet/tests/MongoDB.AgentFramework.Tests/Infrastructure/MongoTestEnvironment.cs`
- Create: the same pair for `IngestionSamples.Tests`, or a small shared test-support project if it grows beyond these two files
- Modify: the 13 integration tests, and `dotnet/Directory.Packages.props` (add `Testcontainers` `4.17.0`, as MEVD uses)
- Modify: `.github/workflows/dotnet-quality.yml` (integration tests run on PRs; Task 8 replaces this workflow)

**Interfaces:**
- Produces: `MongoTestEnvironment.Uri` (`string`), `MongoTestEnvironment.CreateDatabaseName(string testName)` returns
  a unique database name, and the assembly fixture `AtlasLocalFixture : IAsyncLifetime`. Tasks 5, 6 and 8 use these.

- [ ] **Step 1: Write the fixture**

```csharp
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

[assembly: AssemblyFixture(typeof(MongoDB.AgentFramework.Tests.Infrastructure.AtlasLocalFixture))]

namespace MongoDB.AgentFramework.Tests.Infrastructure;

/// <summary>
/// One Atlas-local container per test process, unless MONGODB_URI points at an existing deployment.
/// Atlas-local is a single-node replica set with Atlas Search and Vector Search, so transactions,
/// $vectorSearch, $search and $rankFusion all work.
/// </summary>
public sealed class AtlasLocalFixture : IAsyncLifetime
{
    private IContainer? _container;

    public async ValueTask InitializeAsync()
    {
        string? external = Environment.GetEnvironmentVariable("MONGODB_URI");
        if (!string.IsNullOrWhiteSpace(external))
        {
            MongoTestEnvironment.Uri = external;
            return;
        }

        _container = new ContainerBuilder()
            .WithImage(MongoTestEnvironment.AtlasLocalImage)
            .WithPortBinding(27017, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilContainerIsHealthy())
            .Build();
        await _container.StartAsync().ConfigureAwait(false);
        MongoTestEnvironment.Uri =
            $"mongodb://{_container.Hostname}:{_container.GetMappedPublicPort(27017)}/?directConnection=true";
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync().ConfigureAwait(false);
        }
    }
}
```

And `MongoTestEnvironment`:

```csharp
namespace MongoDB.AgentFramework.Tests.Infrastructure;

public static class MongoTestEnvironment
{
    // Pin an exact tag. `latest` was MongoDB 8.3.2 on 2026-12-02; check with
    // `docker run --rm --entrypoint mongod mongodb/mongodb-atlas-local:<tag> --version`.
    // Hybrid search ($rankFusion) needs MongoDB 8 or later.
    public const string AtlasLocalImage = "mongodb/mongodb-atlas-local:latest";

    private static string? s_uri;

    public static string Uri
    {
        get => s_uri ?? throw new InvalidOperationException(
            "MongoDB is not available. Integration tests need Docker running (for the Atlas-local container) " +
            "or MONGODB_URI set to an existing deployment.");
        internal set => s_uri = value;
    }

    // MongoDB database names are limited to 63 bytes; truncate the test name, never the unique suffix.
    public static string CreateDatabaseName(string testName) =>
        $"aftest_{(testName.Length > 40 ? testName[..40] : testName)}_{Guid.NewGuid().ToString("N")[..8]}";
}
```

Replace `latest` with an exact tag before committing, and log the tag. If `InitializeAsync` throws because Docker
is unavailable, catch the Testcontainers exception and rethrow with the same message as the `Uri` getter.

- [ ] **Step 2: Give every integration test its own database**

`MongoTestEnvironment.CreateDatabaseName(nameof(TestMethod))` returns `aftest_<test>_<8 hex chars>`. Each test drops
its database in `DisposeAsync`. Remove the `MONGODB_DATABASE` requirement and the dynamic skips from Task 3.

- [ ] **Step 3: Run the integration tests and confirm the known failures**

Run: `dotnet test MongoDB.AgentFramework.slnx --filter "Category=Integration"`
Expected: 10 pass. `HybridRrfSearchIsolatesTenantsOnPreProvisionedIndexes`,
`FullTextSearchIsolatesTenantsOnAPreProvisionedIndex` and `VectorAnnAndEnnSearchIsolateTenantsOnAPreProvisionedIndex`
fail, as in the baseline.

- [ ] **Step 4: Make the RAG integration tests provision their own indexes**

They assume an Atlas cluster where `MONGODB_RAG_*` indexes already exist. In each test's setup, create the collection,
insert the documents, create the indexes with `MongoDBRAGIndexManager.EnsureVectorSearchIndexAsync`,
`EnsureSearchIndexAsync` or `EnsureHybridAsync`, and call `WaitUntilVectorSearchIndexReadyAsync` /
`WaitUntilSearchIndexReadyAsync` before querying. Keep the existing `MONGODB_RAG_*` variables working when set, for
the real-Atlas job.

- [ ] **Step 5: Find out why documents never became searchable**

Before changing timeouts, reproduce one of the two 2-minute timeouts and find the cause. Candidates: the index was
never created (follows from Step 4), the index definition's field paths don't match the documents, or the poll
checks the wrong collection. Record the root cause in the log. Do not just raise the timeout.

- [ ] **Step 6: Verify the whole suite and its run time**

Run: `dotnet test MongoDB.AgentFramework.slnx`
Expected: 1,113 passed, 0 skipped, 0 failed, with the integration portion under about 60 s on a warm Docker. If it is
slower, record where the time goes in the log.

Run the same command twice in parallel from two terminals.
Expected: both pass. Separate containers and unique database names keep them independent, which matters for
parallel agents.

- [ ] **Step 7: Make the failure mode clear when Docker is not running**

With Docker stopped, run the integration filter.
Expected: the fixture fails fast with a message that says Docker is required, or to set `MONGODB_URI`. It must not
skip silently or hang.

- [ ] **Step 8: Run integration tests on every pull request**

In `dotnet-quality.yml`, run the full `dotnet test` (ubuntu runners have Docker). Keep `dotnet-integration.yml` as
the weekly real-Atlas run with `MONGODB_URI` from secrets, as today.

- [ ] **Step 9: Log and commit**

```bash
git add -A dotnet .github/workflows docs/worklog.md
git commit -m "test(dotnet): run integration tests against per-process Atlas-local"
```

### Task 5: End-to-end tests with a real `ChatClientAgent`

Addresses R-044. These tests use the package the way users do, so they will expose R-026 and R-027.

**Files:**
- Create: `dotnet/tests/MongoDB.AgentFramework.Tests/EndToEnd/RecordingChatClient.cs`
- Create: `dotnet/tests/MongoDB.AgentFramework.Tests/EndToEnd/AgentRunTests.cs`
- Modify: `dotnet/Directory.Packages.props`, test csproj (add `Microsoft.Agents.AI` at the current `AgentFrameworkVersion`)

**Interfaces:**
- Consumes: `MongoTestEnvironment` from Task 4.
- Produces: `RecordingChatClient : IChatClient`, which records every `IEnumerable<ChatMessage>` it receives and
  returns scripted responses. Later fix work for R-026, R-027 and R-030 adds tests here.

- [ ] **Step 1: Write the recording client**

```csharp
using Microsoft.Extensions.AI;

namespace MongoDB.AgentFramework.Tests.EndToEnd;

internal sealed class RecordingChatClient(params string[] replies) : IChatClient
{
    private int _next;

    public List<IReadOnlyList<ChatMessage>> Requests { get; } = [];

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        Requests.Add(messages.ToList());
        string reply = replies[Math.Min(_next++, replies.Length - 1)];
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, reply)));
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}
```

- [ ] **Step 2: Write the tests: one that should pass now, and two that pin known bugs**

In `AgentRunTests.cs`, build a `ChatClientAgent` over `RecordingChatClient` with `ChatClientAgentOptions`, setting
`ChatHistoryProvider` and `AIContextProviders` (the property names in MAF 1.13; recheck after Task 9 moves to 1.28),
against a unique database from `MongoTestEnvironment`:

1. `HistoryRoundTripsAcrossTwoRuns`: two runs on one session with `MongoDBChatHistoryProvider`. The second request
   to the chat client contains the first turn's user and assistant messages, in order. Expected to pass now.
2. `RagContextReachesTheModelAsUserContent`: with `MongoDBRAGContextProvider` over seeded, indexed documents, the
   request the chat client receives contains the retrieved text in a non-`Tool` message. Mark it
   `[Fact(Skip = "R-026: RAG injects Tool-role messages")]`.
3. `HistoryDoesNotPersistRagContext`: with both providers, after two runs the history collection contains only user
   and assistant turns. Mark it `[Fact(Skip = "R-027: history stores injected context")]`.

Before adding the `Skip`, run each test and confirm it fails for the stated reason; a test that fails for another
reason is not pinning the bug.

- [ ] **Step 3: Verify**

Run: `dotnet test MongoDB.AgentFramework.slnx --filter "FullyQualifiedName~AgentRunTests"`
Expected: 1 passed, 2 skipped.

- [ ] **Step 4: Log and commit**

```bash
git add -A dotnet docs/worklog.md
git commit -m "test(dotnet): end-to-end ChatClientAgent tests (R-044)"
```

### Task 6: Run the tests on every .NET (Core) target framework

Addresses R-005. Uses D1. `net472` is added to the tests in Task 10, together with the library's `net472` target.

**Files:**
- Modify: both test csproj, `.github/workflows/dotnet-quality.yml`

- [ ] **Step 1: Multi-target the test projects**

`<TargetFrameworks>net11.0;net10.0;net8.0</TargetFrameworks>`. Until Task 10 adds `net11.0` to the library, the
`net11.0` tests run the library's `net10.0` build, which is how .NET 11 apps consume it today.

- [ ] **Step 2: Verify**

Run: `dotnet test MongoDB.AgentFramework.slnx`
Expected: the full suite passes on all three TFMs. The fast loop (`--framework net11.0` plus the integration filter)
stays at about 5 s.

- [ ] **Step 3: Log and commit**

```bash
git add -A dotnet .github/workflows docs/worklog.md
git commit -m "test(dotnet): run tests on every library TFM"
```

### Task 7: Inner-loop instructions for agents

**Files:**
- Create: `dotnet/AGENTS.md`, `dotnet/CLAUDE.md` (single line `@AGENTS.md`)

- [ ] **Step 1: Write `dotnet/AGENTS.md`**

It contains the measured commands and times from Tasks 3 to 6, and nothing aspirational:

- Fast loop: `dotnet test MongoDB.AgentFramework.slnx --framework net11.0 --filter "Category!=Integration"`.
- Full loop: `dotnet test MongoDB.AgentFramework.slnx` (needs Docker; one container per process; safe to run in
  parallel).
- Coverage: the `--collect:"XPlat Code Coverage"` command from Task 3.
- Rules: leave `MONGODB_URI` unset; don't commit with failing or newly skipped tests; every skip cites an `R-NNN`; log
  decisions and changes in `docs/worklog.md`; revise or supersede any ADR a change overturns; don't edit
  `docs/spec/` for .NET-only changes; follow `mongo-mevd-provider` for build, test and release conventions.
- Where things live: features under `src/MongoDB.AgentFramework/<Feature>/`, fakes under `tests/**/TestDoubles`,
  end-to-end tests under `tests/**/EndToEnd`, public API baseline in `PublicAPI.*.txt` (RS0016/RS0017 failures mean
  the API changed; update `PublicAPI.Unshipped.txt` deliberately).

- [ ] **Step 2: Check the instructions against reality**

Run every command in the file, in a fresh shell, from `dotnet/`. Each must succeed as written.

- [ ] **Step 3: Log and commit**

```bash
git add dotnet/AGENTS.md dotnet/CLAUDE.md docs/worklog.md
git commit -m "docs(dotnet): agent inner-loop instructions"
```

---

## Phase B: packaging, release and an idiomatic library

### Task 8: Evergreen packaging and release, and a minimal pull-request build

Addresses R-010. Uses D5 (and D2 for signing). Do this first in Phase B, so that Tasks 9, 10 and 12 change one
packaging setup instead of maintaining PowerShell scripts that are about to be deleted.

**Files:**
- Create: `dotnet/evergreen/` with `evergreen.yml`, `README.md`, `generate-version.sh`, `install-dependencies.sh`,
  `run-tests.sh`, `pack-packages.sh`, `sign-packages.sh`, `run-smoke-tests.sh`, `push-packages.sh`,
  `download-augmented-sbom.sh`, `fetch-kondukto-token.sh`, `generate-ssdlc-report.sh` and
  `template_ssdlc_compliance_report.md`, copied from `~/code/mongo-mevd-provider/evergreen/` and adapted
- Create: `.github/workflows/dotnet-build.yml`, adapted from `~/code/mongo-mevd-provider/.github/workflows/Build.yml`
- Delete: `.github/workflows/dotnet-quality.yml`, `dotnet-release.yml`, `dotnet-release-attestation.yml`,
  `dotnet-sbom-provenance.yml`; the `dotnet/scripts/` files no remaining workflow uses; `dotnet/tests/PackageSmokeTest/`
- Keep: `dotnet-security.yml` (vulnerability audit, CodeQL, secret scan), `dotnet-agent-framework-compatibility.yml`
  and the scripts it calls, `dotnet-integration.yml` (weekly real-Atlas run)
- Modify: `dotnet/AGENTS.md`, `dotnet/README.md` and `CONTRIBUTING.md` (release instructions), ADRs 0011 and 0013

- [ ] **Step 1: Copy and adapt the scripts**

Copy MEVD's `evergreen/` directory into `dotnet/evergreen/`. In every script:

- Start with `cd "$(dirname "$0")/.."` so it runs from `dotnet/` (Evergreen checks out the repo root; Python lives
  alongside).
- Solution `./MongoDB.AgentFramework.slnx`; library project `./src/MongoDB.AgentFramework/MongoDB.AgentFramework.csproj`.
- Release tags are `dotnet-v<version>` in this repo, because Python shares it. In `generate-version.sh` use
  `${triggered_by_git_tag#dotnet-v}`, `git describe --tags --match 'dotnet-v*'` with the `dotnet-v` prefix stripped,
  and the fallback `<Version>` from the library csproj plus `-ci.<short sha>`.
- `run-tests.sh`: `TEST_SUITE=unit` runs `--filter "Category!=Integration"`; `TEST_SUITE=integration` also runs
  `--filter "Category=Integration"` with `TESTCONTAINERS_RYUK_DISABLED=true`, as MEVD does. Keep MEVD's JUnit logger
  arguments, so Evergreen's `attach.xunit_results` shows the results. Make the script fail when a run reports "No
  test matches the given testcase filter".
- `run-smoke-tests.sh`: follow MEVD's approach (temporary `nuget.config` pointing at `./artifacts/nuget`, test project
  switched from the project reference to a package reference at `$PACKAGE_VERSION`, changes reverted on exit), and
  run the integration and end-to-end tests against the packed package.
- Drop MEVD's MyGet push variant unless the user wants it.

- [ ] **Step 2: Adapt `evergreen.yml`**

Keep MEVD's variants: Windows unit tests (`windows-2022-latest-small`), Ubuntu unit and integration tests
(`ubuntu2204-large`), Package Pack (sign with Garasign Authenticode, upload to S3), and, on a git tag only, smoke
tests, NuGet push (after pack and smoke tests) and SSDLC reports (after push). Point script paths at
`dotnet/evergreen/`. The git tag alias regex is `^dotnet-v.*`.

- [ ] **Step 3: Verify the scripts locally**

From the repo root:

```bash
bash dotnet/evergreen/generate-version.sh
TEST_SUITE=unit bash dotnet/evergreen/run-tests.sh
TEST_SUITE=integration bash dotnet/evergreen/run-tests.sh
PACKAGE_VERSION=$(bash dotnet/evergreen/generate-version.sh) bash dotnet/evergreen/pack-packages.sh
PACKAGE_VERSION=<the same version> bash dotnet/evergreen/run-smoke-tests.sh
```

Expected: a version like `0.1.0-preview.1-ci.<sha>` (there are no `dotnet-v*` tags yet), green unit and integration
runs with JUnit files under `artifacts/test-results`, a `.nupkg` and `.snupkg` in `artifacts/nuget`, a green smoke
run, and an unchanged working tree afterwards (`git status`). Signing, push and SSDLC need Evergreen credentials and
can't run locally; validate `evergreen.yml` with `evergreen validate` if the CLI is installed, or ask the user to.

- [ ] **Step 4: Replace the pull-request build**

`.github/workflows/dotnet-build.yml`, from MEVD's `Build.yml`: on `pull_request` and `push` to `main`, with `paths`
limited to `dotnet/**` and the workflow file. Steps: checkout, `setup-dotnet` with `global-json-file:
dotnet/global.json`, restore, Release build, unit tests, integration tests, pack, upload the packages. Pin actions to
commit SHAs, as both repos do (reuse MEVD's pins). Until Task 10, add a `windows-latest` job running the unit tests,
so Windows is covered before the Evergreen project exists.

- [ ] **Step 5: Retire the bespoke tooling**

Delete the workflows listed above. Then find the scripts still in use:
`git grep -n -o 'scripts/[A-Za-z.-]*' .github/workflows dotnet/evergreen`. Delete every other file in `dotnet/scripts/`
along with its `*.tests.ps1`, and delete `dotnet/tests/PackageSmokeTest/`, which the smoke script replaces. Update
the release sections of `dotnet/README.md` and `CONTRIBUTING.md` to describe tag-driven Evergreen releases, and add
the local script commands from Step 3 to `dotnet/AGENTS.md`.

- [ ] **Step 6: Get the Evergreen project created**

The user creates it, as they did for `mongo-mevd-provider`. Stop and ask them to, giving them MEVD's project-settings
list: config file `dotnet/evergreen/evergreen.yml`; variables `aws_key`, `aws_secret`, `aws_upload_bucket`,
`ecr-evergreen-role`, `GRS_USERNAME`, `GRS_PASSWORD`, `AUTHENTICODE_KEY_NAME`, `NUGET_SIGN_CERTIFICATE_FINGERPRINT`,
`nuget_api_key`, `papertrail_key_id`, `papertrail_secret_key`, `kondukto_role_arn`,
`UPLOAD_SSDLC_RELEASE_ASSETS_ROLE_ARN`; Git Tag Versions enabled with the `^dotnet-v.*` alias. Until it exists, the
GitHub build from Step 4 is the gate; record in the log when the project goes live and its first patch build passes.

- [ ] **Step 7: Revise ADRs 0011 and 0013, log, and commit**

0011's staged quality gates and 0013's publishing governance are replaced by Evergreen's tag-driven pipeline and
MongoDB's NuGet publishing identity. Record D5 as a decision and this task as a change.

```bash
git add -A dotnet .github docs CONTRIBUTING.md
git commit -m "build(dotnet): Evergreen packaging and release; minimal PR build"
```

### Task 9: Minimum-only dependency ranges on current versions; remove the runtime version check

Addresses R-002, R-046, and the runtime check in R-043. Uses D3 and D4.

**Files:**
- Modify: `dotnet/Directory.Packages.props`
- Modify: `src/MongoDB.AgentFramework/Persistence/MongoDBAgentSessionStore.cs` and `.../MongoDBCheckpointStore.cs`
  (remove `ValidateResolvedFrameworkAssemblyVersion`, the version-provider constructor parameters and constants)
- Modify: the tests for that check (delete them), `PublicAPI.Unshipped.txt` if any public member goes
- Modify: ADRs 0014 and 0018 (revise or supersede where they require the cap or the runtime check)
- Modify: `.github/dependabot.yml`, `.github/workflows/dotnet-agent-framework-compatibility.yml`,
  `.github/workflows/dotnet-security.yml`, `dotnet/AGENTS.md`

- [ ] **Step 1: Write a test that fails because of the cap**

Add a test asserting that `MongoDBCheckpointStore` constructs when the resolved Workflows assembly is 1.28. Today
the constructor throws `MongoDBConfigurationException` for any version of 1.17 or later. Run it and confirm it fails
for that reason.

- [ ] **Step 2: Set the ranges**

```xml
<AgentFrameworkVersion Condition="'$(AgentFrameworkVersion)' == ''">1.28.0</AgentFrameworkVersion>
...
<PackageVersion Include="Microsoft.Extensions.AI.Abstractions" Version="10.11.0" />
<PackageVersion Include="Microsoft.Extensions.Logging.Abstractions" Version="10.0.9" />
<PackageVersion Include="MongoDB.Driver" Version="3.14.1" />
```

A bare version in NuGet is a minimum. Remove the runtime check and its constructor plumbing.

- [ ] **Step 3: Fix what MAF 1.17 to 1.28 broke**

Build and test. Fix compile errors or behaviour changes from the newer MAF. Each one gets a log line, because these
are exactly what the old cap was hiding.

- [ ] **Step 4: Verify floor and latest**

Run: `dotnet test MongoDB.AgentFramework.slnx`, then the pack and smoke commands from Task 8 Step 3.
Expected: green. Floor and latest are both 1.28.0 today, so this one run covers both; the compatibility workflow
covers later MAF releases (Step 5).

- [ ] **Step 5: Keep the floors safe and the latest versions tested**

The D3 policy only holds if CI enforces it.

1. **Audit at the floors.** `dotnet-security.yml` already fails when `dotnet list package --vulnerable
   --include-transitive` finds anything. Check its output lists the library project
   (`src/MongoDB.AgentFramework`), whose graph resolves at the floors. Then show it catches a vulnerable floor:
   temporarily set the `MongoDB.Driver` floor to a version with a published advisory (find one at
   https://github.com/advisories?query=ecosystem%3Anuget+MongoDB.Driver), run the audit command locally, confirm it
   reports the package, and restore the floor. Record the version used in the log.
2. **Test the latest versions weekly.** `dotnet-agent-framework-compatibility.yml` runs only on `workflow_dispatch`.
   Add `schedule: - cron: "17 6 * * 1"` so new MAF releases are tested every Monday without moving the floors.
3. **Stop routine floor raises.** With central package management, a Dependabot version update to a runtime
   dependency raises its floor. In `.github/dependabot.yml`, add `ignore` entries for the library's runtime
   dependencies (`MongoDB.Driver`, `Microsoft.Agents.AI.*`, `Microsoft.Extensions.AI.Abstractions`,
   `Microsoft.Extensions.Logging.Abstractions`) with `update-types: ["version-update:semver-major",
   "version-update:semver-minor", "version-update:semver-patch"]`. Keep version updates for test and build packages.
   Security fixes are still caught by the audit in item 1. Check GitHub's current documentation for whether `ignore`
   also suppresses Dependabot *security* PRs, and record the answer in the log; either way, the audit job is the
   backstop.
4. **Write the policy down** in a "Dependencies" section of `dotnet/AGENTS.md`: the four D3 rules, and the steps for
   a security fix (raise the floor in `Directory.Packages.props`, run the full suite, tag a patch release, log it).

- [ ] **Step 6: Update the ADRs, log, and commit**

Record D3 (with its policy) and D4 as decisions and this task as a change, naming each ADR revised or superseded.

```bash
git add -A dotnet docs .github
git commit -m "build(dotnet): minimum-only dependency ranges on MAF 1.28; drop runtime version gate"
```

### Task 10: Target frameworks

Addresses R-003 (`net472` only; see L-004) and R-001. Uses D1.

**Files:**
- Modify: `src/MongoDB.AgentFramework/MongoDB.AgentFramework.csproj`, `dotnet/Directory.Packages.props`
- Create: `dotnet/eng/LegacySupport.props` and `dotnet/src/LegacySupport/`, copied from `~/code/mongo-mevd-provider`
- Modify: source files that use APIs missing on `net472`
- Create: `dotnet/tests/Directory.Build.props` (the `net472` test TFM on Windows only)
- Modify: both test csproj, `dotnet/README.md` (supported frameworks), `.github/workflows/dotnet-build.yml`

- [ ] **Step 1: Set the library's TFMs and build**

`<TargetFrameworks>net11.0;net10.0;net8.0;net472</TargetFrameworks>`, as MEVD. Build.
Expected: compile errors for APIs `net472` lacks (for example `ArgumentNullException.ThrowIfNull`,
`Convert.ToHexString`, `string.Create`, `Task.WaitAsync`, `ValueTask.CompletedTask`, `SHA256.HashData`).

- [ ] **Step 2: Add polyfills and the `net472` package dependencies**

Copy MEVD's `eng/LegacySupport.props` and `src/LegacySupport/` (shims for `IsExternalInit`, caller and diagnostic
attributes, `Index`/`Range`, trimming attributes, `UnreachableException`), and import the props file from the library
csproj as MEVD does. For APIs those don't cover, add small internal helpers under `src/LegacySupport/`, compiled only
for `net472`. For `net472` only, add `Microsoft.Bcl.AsyncInterfaces`, `System.Text.Json`,
`System.Threading.Tasks.Extensions` and `System.Diagnostics.DiagnosticSource` at the versions MAF 1.28 depends on for
`net472` (read them from MAF's nuspec).

- [ ] **Step 3: Add `net472` to the tests on Windows**

`dotnet/tests/Directory.Build.props`, as MEVD's `test/Directory.Build.props`:

```xml
<Project>
  <Import Project="$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)../'))" />
  <PropertyGroup>
    <NetFrameworkTfm Condition="$([MSBuild]::IsOSPlatform('Windows'))">net472</NetFrameworkTfm>
  </PropertyGroup>
</Project>
```

Test projects: `<TargetFrameworks>net11.0;net10.0;net8.0;$(NetFrameworkTfm)</TargetFrameworks>`. Integration tests
need Docker with Linux containers; if the Windows runners don't have it, run only `Category!=Integration` on
`net472` and log that.

- [ ] **Step 4: Verify**

Run: `dotnet build -c Release MongoDB.AgentFramework.slnx`, then the pack and smoke commands from Task 8 Step 3, then
`unzip -l artifacts/nuget/MongoDB.AgentFramework.*[0-9].nupkg | grep lib/`.
Expected: all TFMs build; the package contains `lib/net11.0`, `lib/net10.0`, `lib/net8.0` and `lib/net472`; the smoke
run is green. On Windows (Evergreen's Windows variant, or the GitHub `windows-latest` job), the `net472` tests pass.

- [ ] **Step 5: Log and commit**

```bash
git add -A dotnet docs .github
git commit -m "build(dotnet): target net11.0, net10.0, net8.0 and net472"
```

### Task 11: Strong naming

Addresses R-004. Uses D2 (L-008). The user is adding strong naming to `mongo-mevd-provider` first. Before starting,
look at how MEVD did it (`git -C ~/code/mongo-mevd-provider log --oneline -i --grep='strong'`, then its `.snk`
location, signing properties, `AssemblyVersion` policy and `InternalsVisibleTo`) and follow it; where MEVD differs
from the steps below, do what MEVD does and log the difference. If MEVD hasn't done it yet, stop and ask the user.

**Files:**
- Create: `dotnet/MongoDB.AgentFramework.snk`
- Modify: `src/MongoDB.AgentFramework/MongoDB.AgentFramework.csproj` (signing), `InternalsVisibleTo` (add the public key),
  test csproj (sign tests too, so `InternalsVisibleTo` works)

- [ ] **Step 1: Generate the key**

Save this as `/tmp/snk/gen.cs` and run `dotnet run /tmp/snk/gen.cs -- dotnet/MongoDB.AgentFramework.snk` from the
repo root:

```csharp
using System.Security.Cryptography;

using var rsa = new RSACryptoServiceProvider(1024);
File.WriteAllBytes(args[0], rsa.ExportCspBlob(includePrivateParameters: true));
```

Commit the `.snk`. Microsoft's guidance is that open-source strong-name keys are checked in.

- [ ] **Step 2: Sign**

```xml
<SignAssembly>true</SignAssembly>
<AssemblyOriginatorKeyFile>$(MSBuildThisFileDirectory)../../MongoDB.AgentFramework.snk</AssemblyOriginatorKeyFile>
```

Set `<AssemblyVersion>0.0.0.0</AssemblyVersion>` while the package is 0.x, and `1.0.0.0` at 1.0: keeping the
assembly version at major-only means .NET Framework apps don't need binding redirects for minor and patch updates.

- [ ] **Step 3: Verify**

Save as `/tmp/snk/check.cs` and run `dotnet run /tmp/snk/check.cs -- src/MongoDB.AgentFramework/bin/Debug/net10.0/MongoDB.AgentFramework.dll`
from `dotnet/`:

```csharp
using System.Reflection;

byte[]? token = AssemblyName.GetAssemblyName(args[0]).GetPublicKeyToken();
Console.WriteLine(token is { Length: > 0 } ? Convert.ToHexString(token) : "NOT strong-named");
```

Expected: a public key token; all tests and the smoke run pass.

- [ ] **Step 4: Log and commit**

```bash
git add -A dotnet docs/worklog.md
git commit -m "build(dotnet): strong-name the assembly"
```

### Task 12: Project-file and package cleanup

Addresses R-008, R-009, R-012 and R-013. Uses D6.

**Files:**
- Modify: `dotnet/Directory.Build.props`, `src/MongoDB.AgentFramework/MongoDB.AgentFramework.csproj`,
  `tests/MongoDB.AgentFramework.Tests/*.csproj`, `tests/IngestionSamples.Tests/*.csproj`, `dotnet/README.md`
- Create: `dotnet/Directory.Build.targets`

- [ ] **Step 1: Move package metadata to the shared props, as MEVD does**

Add to `dotnet/Directory.Build.props`:

```xml
<PropertyGroup>
  <Authors>MongoDB</Authors>
  <Company>MongoDB, Inc.</Company>
  <Copyright>Copyright MongoDB, Inc. All rights reserved.</Copyright>
  <PackageLicenseExpression>MIT</PackageLicenseExpression>
  <PackageProjectUrl>https://github.com/mongodb/mongo-maf-provider</PackageProjectUrl>
  <RepositoryUrl>https://github.com/mongodb/mongo-maf-provider</RepositoryUrl>
  <PublishRepositoryUrl>true</PublishRepositoryUrl>
  <PackageRequireLicenseAcceptance>false</PackageRequireLicenseAcceptance>
  <PackageReadmeFile>README.md</PackageReadmeFile>
</PropertyGroup>
```

The repository may not have moved to `mongodb/mongo-maf-provider` yet when this runs; use the final URL anyway (L-009), since it is what the published package must point at. Create
`dotnet/Directory.Build.targets` like MEVD's, packing `README.md` (here `dotnet/README.md`, R-008) and adding
`Microsoft.SourceLink.GitHub` for packable projects only. Remove those properties and items from the library csproj.

- [ ] **Step 2: Remove SDK defaults, essay comments and redundant references**

Delete `DebugType portable`, `Deterministic`, `IncludeSymbols`/`SymbolPackageFormat` (Task 8's pack script passes
them) and the multi-paragraph comments (keep one line where a setting is non-obvious). Remove the test projects'
explicit MAF references and check the tests still compile. If they don't, find the real cause; R-012 says the
stated reason is wrong.

- [ ] **Step 3: Verify the package**

Run the pack and smoke commands from Task 8 Step 3, then
`unzip -p artifacts/nuget/MongoDB.AgentFramework.*[0-9].nupkg MongoDB.AgentFramework.nuspec`.
Expected: green; the nuspec shows D6's metadata, and the package's `README.md` is the .NET README.

- [ ] **Step 4: Log and commit**

```bash
git add -A dotnet docs/worklog.md
git commit -m "build(dotnet): package metadata, readme and project-file cleanup"
```

---

## Out of scope for this plan

Each of these gets its own plan once the inner loop exists:

- The package split question (R-011).
- Async and disposal items (R-021 to R-024) and R-025.
- Correctness and design items (R-015 to R-019, R-026 to R-045). Tasks 4 and 5 give them real-MongoDB and real-agent
  tests to start from.

## Review Focus

The failure modes most likely to bite, and the test that covers each:

1. **Integration tests silently not running.** Covered by Task 4 Step 7 (fails fast without Docker) and Task 8 Step 1
   (`run-tests.sh` fails when a filter matches no tests).
2. **Parallel agents interfering with each other.** Covered by Task 4 Step 6 (two concurrent full runs).
3. **A newer MAF breaking the package after the cap is removed, or a vulnerable floor.** Covered by Task 9 Step 4
   (floor and latest) and Step 5 (audit at floors, weekly latest-version run).
4. **`net472`-only behaviour differences** (polyfills, synchronization context deadlocks without `ConfigureAwait`).
   Covered by Task 10 Step 4, which runs the whole suite on `net472` on Windows.
5. **An unsigned, mis-versioned or broken package reaching nuget.org.** Covered by Task 8: the version comes only
   from the `dotnet-v*` tag, the push task verifies the Authenticode signature against
   `NUGET_SIGN_CERTIFICATE_FINGERPRINT`, and push depends on the smoke tests passing against the packed package.
