# REVIEW.md

Guidance for the Claude PR review ([workflow](.github/workflows/claude-review.yml)). Humans may use it too. Keep it short: every line is read on every paid review.

## How to review

- Use the `agent-skills:code-review-and-quality` skill and its five axes: correctness, readability, architecture, security, performance.
- Start from `gh pr diff`. Read other files only where the diff needs context; don't explore the repository.
- The source of truth is `spec/SPEC.md` (design) and `tasks/plan.md` (task order and scope). If the PR closes a task issue, check the change against that task's acceptance criteria, and flag drift from the spec.

## What matters most here

1. **Raft safety.** Terms only grow; a node votes at most once per term; log matching holds; only entries from the leader's current term are committed by counting replicas; commit index never moves back; persisted state (term, vote, log) is durable before it is acted on.
2. **The queue as transport.** Messages can be delayed, duplicated, reordered or lost. Handlers must be idempotent and must not assume ordering beyond what the transport contract in the spec guarantees.
3. **Concurrency and async.** Races, deadlocks, blocking calls (`.Result`, `.Wait()`), missing `CancellationToken` flow, unobserved tasks, `async void`.
4. **Public API.** Every public type and member is listed in the project's `PublicAPI.Unshipped.txt`; naming, nullability and breaking changes in the NuGet packages; XML docs on public members.
5. **Library constraints.** Libraries are `IsAotCompatible` (no reflection-based serialization or dynamic code), target `net10.0;net11.0`, and use central package management.
6. **Tests.** Behavior changes need tests. Docker or Testcontainers tests belong in `tests/RaftMq.E2ETests` with `[Trait("Category", "E2E")]`, never in CI; new CI-safe test projects are added to `RaftMq.CI.slnf`.
7. **Conventions** in `AGENTS.md`: PR title is a Conventional Commit, one logical change per PR, CI job names stay stable.

## Skip

- Formatting, naming style, `using` order and anything else the analyzers or `dotnet format` enforce: warnings are errors, so CI already catches them.
- Nits, personal preferences and praise.
- Code the PR doesn't touch, unless the change breaks it.

## Severity

- **Critical**: breaks Raft safety, loses or corrupts data, security hole, or the build or tests fail. Must fix before merge.
- **Major**: a bug, a missing test for changed behavior, a public API or spec problem. Should fix before merge.
- **Minor**: clear improvement worth making, not blocking. Report at most a few.

## Output

- One inline comment per finding, on the exact line: `**[Critical|Major|Minor]** problem. Why it matters. Suggested fix.` Use a suggestion block when the fix is a few lines.
- One top-level summary comment: verdict (`Approve`, `Approve with minor comments` or `Request changes`), then the findings count by severity, then at most three lines on anything that doesn't fit inline.
- No findings: post only the summary with the verdict.
