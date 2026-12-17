# AGENTS.md

Instructions for AI coding agents working in this repository. Details for humans and agents are in [CONTRIBUTING.md](CONTRIBUTING.md).

## Project

`raft-mq` is a .NET library that implements Raft consensus over a message queue (RabbitMQ, Kafka, ...). The core engine is `src/RaftMq.Core`; each queue transport is a separate plugin project, such as `src/RaftMq.Transport.RabbitMQ`. `samples/` holds the sample apps (`net11.0` only, not packed); CI builds and tests them through `RaftMq.CI.slnf`.

## Build and test

```sh
dotnet build RaftMq.slnx
dotnet test --solution RaftMq.CI.slnf   # unit and integration tests, as CI runs them
dotnet format --verify-no-changes       # formatting and analyzers
```

- The SDK is pinned in `global.json` (.NET 11). Libraries target `net10.0;net11.0`; tests run on `net11.0`.
- End-to-end tests in `tests/RaftMq.E2ETests` need Docker (Testcontainers) and never run in CI. Mark E2E test classes with `[Trait("Category", "E2E")]`, and add every new CI-safe test project to `RaftMq.CI.slnf`.
- `tests/RaftMq.Transport.RabbitMQ.Tests` needs a RabbitMQ broker (`RAFTMQ_RABBITMQ_URI`, default `amqp://guest:guest@localhost:5672`) with the management plugin (`RAFTMQ_RABBITMQ_MANAGEMENT_URI`, default `http://guest:guest@localhost:15672`). It is not in `RaftMq.CI.slnf`; CI runs it in a Linux-only step against a `rabbitmq:4-management` service container.
- CI builds and tests on Linux and Windows only (no macOS). The checks `Build and test (linux)` and `Build and test (windows)` are required for merging, so keep those job names stable. `ci.yml` is also a reusable workflow: `release.yml` calls it on the release tag and gates the build and publish on it, so keep it callable (`workflow_call` inputs `ref`, `skip-pack`).
- Every external `uses:` in `.github/workflows/` is pinned to a full 40-character commit SHA with a `# vX.Y.Z` comment (resolve the SHA from the release tag, dereferencing annotated tags); Dependabot keeps pins and comments up to date. Local reusable workflows (`./.github/workflows/...`) stay as paths.
- Security workflows: `codeql.yml` (jobs `CodeQL (csharp)`, `CodeQL (actions)`) and `dependency-review.yml` (job `Dependency review`). Keep those job names stable too. CodeQL builds only `src/*` projects for `net11.0`; a new library project under `src/` is picked up automatically. Dependabot (`.github/dependabot.yml`) groups updates and titles its PRs `chore(deps): ...`.
- `nightly-simulation.yml` (consensus, bootstrap and split-bootstrap simulations, two parallel jobs) and `weekly-simulation.yml` (slow broker outage simulation) run 10,000 random seeds per simulation (`RAFTMQ_SEEDS`), each only when `main` changed since that workflow's last finished run. Both use the reusable `simulation-changes.yml` and `simulation-seeds.yml`. Keep each job under an hour (timeout 60 min); a new slow simulation goes into its own job or the weekly run. They are not required checks.
- The GitHub wiki is generated from `wiki/` by `wiki.yml` on every push to `main` (edits in the wiki UI are overwritten). Its pages are the plain-language companion to `docs/`: keep them non-technical and link to `docs/` for details. When a change alters behavior the wiki describes (sample, dashboard, timings, membership), update `wiki/` in the same PR.
- Warnings are errors, locally and in CI. Library projects are `IsAotCompatible` (trimming and AOT analyzers on), and every public API must be listed in the project's `PublicAPI.Unshipped.txt`, or the build fails. Line endings are LF (see `.editorconfig` and `.gitattributes`).

## Conventions

- Branch from `main` with a prefix: `feat/`, `fix/`, `docs/`, `chore/`.
- PRs are squash-merged, and the PR title becomes the commit subject, so PR titles must follow Conventional Commits (`feat: ...`, `fix: ...`, `docs: ...`, `chore: ...`). Versions are computed from them by release-please, so `feat:` and `fix:` affect the release.
- Keep each PR to one logical change, and fill in `.github/pull_request_template.md`.
- V1 work is tracked in GitHub issues, one per task (`T01: ...`), listed in `tasks/todo.md`; `tasks/plan.md` is the design and order reference. A task PR's description says `Closes #N` for its issue, under "Related Issues" in the template. Don't add checkboxes or status to `tasks/*.md`: the issues are the only tracker.

## Claude reviews cost money

Claude PR reviews are paid for with Anthropic API credits, so:

- A PR gets one automatic Sonnet review when it is opened as a ready (non-draft) PR or a draft is marked ready for review; pushes don't start one. Open a PR as a draft if you expect to keep changing it, and mark it ready only once it is complete.
- Every later review is started only by the owner, who adds the `claude-review-sonnet` or `claude-review-opus` label. Don't add or remove those labels, don't close and reopen or toggle a PR between draft and ready to get a review, and don't mention `@claude` to start one.
- Batch all fixes for one review's findings into a single push per review round.
- That push needs no approval: pushing fixes for a Claude review's findings to the PR it reviewed is fine without asking. Ask the owner before pushing anything else to a PR that has already been reviewed.
- Don't change `.github/workflows/claude-review.yml` to run more reviews automatically (for example on pushes).
- Review guidance is in `REVIEW.md`. Update it when a convention reviewers should check changes, and keep it compact.
