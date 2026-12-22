# Evergreen CI and release

`evergreen.yml` is the Evergreen project configuration for the .NET package (set the project's config file to
`dotnet/evergreen/evergreen.yml`). It is copied from `mongo-mevd-provider`'s, which is modelled on the MongoDB EF Core
provider's setup. The repository also holds the Python package, so the scripts live here and each one changes to
`dotnet/` before it runs; Evergreen checks out the repository root.

## What runs

| Build variant | Tasks | Runs on |
|---|---|---|
| Windows unit tests | Builds every target framework and runs the unit tests (`Category!=Integration`) on every test target framework | every commit / patch |
| Ubuntu 22.04 unit and integration tests | Unit tests, then the integration tests (`Category=Integration`) against an Atlas Local container per test process (Docker + Testcontainers) | every commit / patch |
| Package Pack | `dotnet pack`, Authenticode-sign, upload to S3 | every commit / patch |
| Smoke tests | Integration and end-to-end tests re-run against the packed `MongoDB.AgentFramework` package instead of the project reference | git tag only |
| Package Push (nuget) | Verify signature, push to nuget.org | git tag only, after pack and smoke tests |
| SSDLC Reports | Papertrail trace, augmented SBOM, SSDLC compliance report | git tag only, after nuget push |

Assemblies are strong-named with `MongoDB.Driver.snk`, the MongoDB C# driver's key, which is checked in (as
Microsoft's [strong naming guidance](https://learn.microsoft.com/dotnet/standard/library-guidance/strong-naming)
suggests for open-source libraries). Never change or remove this key: that changes the assembly identity and breaks
compiled consumers. The NuGet package is additionally signed (Authenticode, via Garasign). `sbom.json` in `dotnet/` is
the CycloneDX skeleton that the SSDLC task augments through Kondukto. MEVD's manual MyGet push variant is not included.

## Versioning and releasing

The package version comes from the git tag. Release tags are `dotnet-v<version>`, so that they don't collide with the
Python package's tags. To release `0.1.0-preview.1`, push the tag `dotnet-v0.1.0-preview.1`; the `release_tag`
variants then run. For other builds `generate-version.sh` uses `git describe` against the latest `dotnet-v*` tag, or,
before any tag exists, `<Version>` from `src/MongoDB.AgentFramework/MongoDB.AgentFramework.csproj` plus
`-ci.<short sha>`. The version is passed to `dotnet pack` as `-p:Version`.

## Running the scripts locally

From the repository root:

```bash
bash dotnet/evergreen/generate-version.sh
TEST_SUITE=unit bash dotnet/evergreen/run-tests.sh          # unit tests only
TEST_SUITE=integration bash dotnet/evergreen/run-tests.sh   # plus integration tests (needs Docker)
PACKAGE_VERSION=$(bash dotnet/evergreen/generate-version.sh) bash dotnet/evergreen/pack-packages.sh   # also runs verify-sourcelink.sh
PACKAGE_VERSION=... bash dotnet/evergreen/run-smoke-tests.sh   # needs the packed package in dotnet/artifacts/nuget
```

Test results (JUnit XML) go to `dotnet/artifacts/test-results`, packages to `dotnet/artifacts/nuget`. The smoke script
edits the test project and `Directory.Packages.props` and writes a `nuget.config`, and puts them back on exit. Leave
`MONGODB_URI` unset so the integration tests start their own Atlas Local container. Signing, push and the SSDLC
reports need Evergreen credentials and can't run locally.

`verify-sourcelink.sh` fails the pack if a Release build has no SourceLink file for a target framework (the packed PDBs would
have no source link); it skips with a note when the clone has no `origin` remote. The scripts that fetch or use credentials
write them under `dotnet/artifacts/` (git-ignored, readable only by the current user). Test runs pass
`--blame-hang-timeout 10m`, so one hung test is killed instead of stalling the task.

## Evergreen project settings

Project variables (Project Settings > Variables), all as in the MEVD and EF Core provider projects:

| Variable | Used for |
|---|---|
| `aws_key`, `aws_secret`, `aws_upload_bucket` | `s3.put` / `s3.get` of packages between tasks |
| `ecr-evergreen-role` | Role to pull the Garasign and silkbomb images from ECR |
| `GRS_USERNAME`, `GRS_PASSWORD`, `AUTHENTICODE_KEY_NAME` | Garasign signing |
| `NUGET_SIGN_CERTIFICATE_FINGERPRINT` | Signature verification before push; SSDLC report |
| `nuget_api_key` | Package push |
| `papertrail_key_id`, `papertrail_secret_key` | Papertrail trace |
| `kondukto_role_arn`, `UPLOAD_SSDLC_RELEASE_ASSETS_ROLE_ARN` | SBOM augmentation and SSDLC report upload |

Git tag versions: enable "Git Tag Versions" for the project, allow the tag-triggering users/teams, and add a git tag
alias with tag regex `^dotnet-v.*` that selects variants tagged `release_tag` and all tasks (`.*`).
