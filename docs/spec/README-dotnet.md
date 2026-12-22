# How the .NET package uses these specs

These specifications were written up front, in August 2026 against Microsoft Agent Framework (MAF) 1.13, to build
both the Python and .NET packages. They are still the working specification for the Python package. For the .NET
package (`dotnet/`), from 2026-12-02 they are used as follows.

## Reference, not requirements

- For .NET, the specs are background on the original intent and design. They are not release-blocking, and a .NET
  change does not need a spec change or an ADR just because it departs from a spec `MUST` or `SHOULD`.
- The "Requirement language" and "Precedence and governance" sections of [README.md](README.md), and
  [implementation-map.md](implementation-map.md), do not apply to .NET work.
- Don't edit these specs for .NET-only changes. A change that affects both languages, such as a shared fixture in
  `tests/fixtures/` or a cross-language interop promise, needs the Python owner's agreement first.

## What defines .NET behaviour

1. The code in `dotnet/src/` and its tests. Behaviour rules that matter are enforced by tests.
2. The ADRs in [`../decisions/`](../decisions/README.md) that still hold. A .NET change that overturns one revises or
   supersedes it in the same change.
3. The decision and change log, [`../worklog.md`](../worklog.md), which records each .NET decision and change as it
   is made.

The review of the .NET package, [`../review-feedback.md`](../review-feedback.md), lists where the .NET code and these
specs have diverged or are expected to. The main areas:

- **MAF version:** the specs describe MAF 1.13. MAF is now at 1.28 (R-046).
- **Session store:** the specs say MAF has no public session contract. MAF now has `AgentSessionStore` (R-045).
- **Dependency ranges and target frameworks:** resolved (R-001, R-002, R-003) — minimum-only ranges on MAF 1.28
  (L-023) and the `net11.0`/`net10.0`/`net8.0`/`net472` targets (L-026).
- **RAG:** the on-demand tool mode and per-request filters required by [features/rag.md](features/rag.md) are not
  implemented in .NET (R-035, R-036).
