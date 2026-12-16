# REVIEW.md

Guidance for the Claude PR review ([workflow](.github/workflows/claude-review.yml)). Every line is read on every paid review, so keep it short and don't repeat what the skill or `AGENTS.md` already says.

## Method

Follow the `agent-skills:code-review-and-quality` skill: its five axes, review process and severity labels. Check the change against `spec/SPEC.md` and `tasks/plan.md` (and the task issue's acceptance criteria when the PR closes one), and against the conventions in `AGENTS.md`.

## Focus for raft-mq

- **Raft safety:** terms only grow; at most one vote per term; log matching; a leader commits by counting replicas only for entries of its current term; commit index never moves back; term, vote and log are durable before they are acted on.
- **Simulation:** a consensus bug fix adds an invariant or a fixed-seed regression test to `tests/RaftMq.Core.Tests/Simulation`; never weaken an invariant to get green.
- **Queue as transport:** messages can be delayed, duplicated, reordered or lost, so handlers must be idempotent and assume no more ordering than the spec's transport contract.
- **Async:** races, deadlocks, `.Result`/`.Wait()`, missing `CancellationToken` flow, unobserved tasks.
- **Workflows:** a new or changed external `uses:` is pinned to a full commit SHA with a version comment; job permissions stay minimal.
- **Public API:** naming, nullability and breaking changes. The build already enforces `PublicAPI.Unshipped.txt`, AOT and analyzers.

## Skip

Anything the build or `dotnet format` enforces, `Nit:`, `Optional:` and `FYI` findings, praise, and code the PR doesn't touch.

## Output

One inline comment per finding, with the skill's severity prefix, the problem, why it matters and a fix. Then one summary comment: the verdict (approve or request changes) and the finding count by severity. With no findings, post only the summary.
