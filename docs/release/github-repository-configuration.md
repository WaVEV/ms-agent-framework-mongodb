# GitHub repository configuration

This guide lists the GitHub-side configuration required before this repository
can use its protected build, integration, attestation, and package-publication
workflows. Apply these settings after the validated `main` and
`build/python-packaging-release` branches have been pushed.

Repository administrators own these settings. Do not enable the PyPI publishing
approval variable until package ownership, approvers, support, and security
contacts are confirmed and
[ADR 0013](../decisions/0013-establish-project-and-publishing-governance.md)
is accepted.

The .NET package is not built or released by GitHub Actions: Evergreen packs,
signs, and publishes it from `dotnet-v*` tags (see
[`dotnet/evergreen/README.md`](../../dotnet/evergreen/README.md), which lists
the Evergreen project settings). The only .NET GitHub settings below are the
pull-request build and security checks, the `dotnet-integration` environment,
and the `dotnet-v*` tag ruleset.

## 1. General repository settings

Under **Settings > General**:

1. Set the default branch to `main`.
2. Allow merge commits. The documented promotion flow merges reviewed staging
   branches into `main`; do not require linear history.
3. Enable automatic deletion of merged pull-request branches.
4. Disable force pushes and branch deletion through the rulesets below.
5. Keep **Allow GitHub Actions to create and approve pull requests** disabled.

Under **Settings > Actions > General**:

1. Allow the actions used by this repository. If the organization uses an
   allowlist, it must include:
   - `actions/*`;
   - `github/codeql-action/*`;
   - `pypa/gh-action-pypi-publish/*`.
2. Set the default workflow token permission to **Read repository contents**.
   Workflows request their narrowly scoped write permissions at job level.
3. Require approval for workflows from first-time or outside contributors.
4. Do not make repository or environment secrets available to fork pull
   requests.
5. Retain workflow logs and artifacts for at least 90 days for release
   evidence. Individual workflows may use a shorter retention period for
   non-release artifacts.

## 2. Branch rulesets

Create separate branch rulesets under **Settings > Rules > Rulesets**. Use
rulesets rather than relying on reviewer convention alone.

### Common rules

Apply these rules to `main` and `build/python-packaging-release`:

- require a pull request before merging;
- require at least one approval (two approvals are recommended for `main`);
- dismiss stale approvals when new commits are pushed;
- require approval of the most recent reviewable push;
- require all review conversations to be resolved;
- require status checks to pass and require branches to be up to date;
- block force pushes;
- block branch deletion;
- do not allow bypass except for a small, audited release-administrator team.

Do not require signed commits until the organization has confirmed that every
human and automation path can satisfy that policy. The release workflows create
tags, not commits.

If the organization keeps `develop` as a long-lived integration branch, apply
the same common rules to it. The current release contract gives `develop` no
tagging or publishing authority: release-bearing changes must still reach
`main` by reviewed pull request (Python's through its build branch).

### `main`

Require these checks because they run on every pull request:

- `.NET dependency, secret, and code scanning / .NET dependency vulnerability audit`;
- `.NET dependency, secret, and code scanning / Repository secret scan`;
- `.NET dependency, secret, and code scanning / CodeQL code scanning (C#)`;
- `Credential pattern scan / scan`;
- `Dependency review / dependency-review`.

The `.NET build` and Python workflows use path filters, so making their checks
unconditional on `main` can leave an unrelated pull request waiting for a check
that was correctly not created. For a .NET-affecting pull request, reviewers
must also verify `.NET build / Build` and `.NET build / Windows unit tests`
before merge. For a Python-affecting pull request, reviewers must also verify
these applicable checks before merge:

- `Python quality / quality`;
- `Python Agent Framework compatibility / compatibility-readiness`;
- `CodeQL / analyze`;
- `Python dependency vulnerability scan / audit`.

Python package-manifest changes (`python/pyproject.toml`) should reach `main`
only from `build/python-packaging-release`. .NET releases need no build branch:
a release is a `dotnet-v*` tag on `main`, built by Evergreen.

Do not require the `.NET credentialed integration tests` (`integration-*`)
checks on pull requests. They run on push to `main`, weekly, and on demand.

### `build/python-packaging-release`

This branch is for Python release changes, so every pull request targeting it
must touch the Python/workflow paths that start its readiness workflows.
Require:

- `Python quality / version-readiness`;
- `Python quality / quality`;
- `Python Agent Framework compatibility / compatibility-readiness`;
- `CodeQL / analyze`;
- `Credential pattern scan / scan`;
- `Python dependency vulnerability scan / audit`;
- `Dependency review / dependency-review`.

GitHub exposes a check for selection only after it has run at least once. Push
the workflows, run them on the branch, and then select the exact check names
shown above. Do not substitute a dynamic matrix row for a stable aggregate.

## 3. Release-tag rulesets

Create tag rulesets for:

- `dotnet-v*`;
- `python-v*`.

Block tag updates and deletion. Release tags are immutable after creation. If
the organization also restricts tag creation, grant the minimum bypass needed
for the repository's GitHub Actions release coordinators and test both
coordinators before enabling publication. Human maintainers must not create,
move, or delete `python-v*` release tags as a normal release procedure.
`dotnet-v*` tags are created by a release maintainer, which starts the
Evergreen release (see [CONTRIBUTING.md](../../CONTRIBUTING.md)); restrict
their creation to release maintainers.

## 4. GitHub Environments

Create two environments under **Settings > Environments**.

### `dotnet-integration`

- Required reviewers: integration/release maintainers.
- Deployment branches: `main` only.
- Secrets:
  - `MONGODB_URI`;
  - `MONGODB_DATABASE`.

Use a dedicated Atlas test database and least-privilege test identity with the
Search/Vector Search index permissions required by the integration suite. Do
not reuse production credentials. Restrict network access to the runner path
chosen by the organization and rotate the identity on the normal secret
rotation schedule.

### PyPI production environment

Create an environment such as `pypi`:

- Required reviewers: PyPI package owners; prevent self-review when supported.
- Deployment branch: `main` only.
- No PyPI password or API token.

In PyPI, configure a Trusted Publisher (or a pending publisher before the first
upload) with these exact values:

| Field | Value |
| --- | --- |
| Owner | GitHub repository owner/organization |
| Repository | `ms-agent-framework-mongodb` |
| Workflow | `release-python.yml` |
| Environment | the exact value of `PYPI_ENVIRONMENT` |

The workflow uses GitHub OIDC and `pypa/gh-action-pypi-publish`; adding a PyPI
token would create an unnecessary long-lived credential.

## 5. Repository variables and secrets

Configure variables under **Settings > Secrets and variables > Actions >
Variables**:

| Variable | Required value or initial state |
| --- | --- |
| `PYPI_ENVIRONMENT` | Exact PyPI production environment name |
| `PYPI_PUBLISHING_APPROVED` | Unset or `false` until governance approval; then exactly `true` |
| `PYTHON_PROVENANCE_APPROVED` | Unset or `false` until provenance/release ownership is approved; then exactly `true` |

Environment secrets are limited to:

- `dotnet-integration`: `MONGODB_URI`, `MONGODB_DATABASE`;
- the environment named by `PYPI_ENVIRONMENT`: none (Trusted Publishing).

NuGet signing and the NuGet API key are Evergreen project variables, not GitHub
secrets.

## 6. Security settings

Under **Settings > Security** (names vary by GitHub plan):

1. Enable the dependency graph.
2. Enable Dependabot alerts and security updates.
3. Enable code scanning with GitHub Actions; do not also enable a conflicting
   default CodeQL setup.
4. Enable secret scanning and push protection.
5. Enable private vulnerability reporting.

Use [SECURITY.md](../../SECURITY.md) as the public reporting policy. Configure
repository access so only the confirmed maintainer, release, and security teams
can approve protected environments or bypass rulesets.

## 7. Verification before enabling publication

1. Confirm both protected branches exist remotely and `main` is the
   default branch.
2. Open non-publishing test pull requests against each protected branch and confirm
   every required check appears and blocks merge when failed.
3. Push a trusted .NET commit to `main` and approve `dotnet-integration`; confirm
   every `integration-*` category executes at least one test.
4. Manually dispatch both compatibility workflows and retain their reports.
5. Run the Python release coordinator with its publishing approval variable
   unset. Confirm it can create/reuse the immutable tag and produce release
   evidence, but cannot publish.
6. Confirm rejected environment approval prevents publication.
7. Confirm PyPI Trusted Publishing matches the workflow and environment exactly.
8. Accept ADR 0013 and record named owners, approvers, support, security,
   signing, and recovery responsibilities.
9. Only then set the Python approval variables to `true` and perform the first
   prerelease.

See [`dotnet/evergreen/README.md`](../../dotnet/evergreen/README.md) and the
[Python release runbook](python-release.md) for language-specific release
and recovery procedures.
