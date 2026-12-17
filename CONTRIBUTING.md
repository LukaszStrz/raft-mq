# Contributing to raft-mq

Thank you for your interest in contributing to `raft-mq`!

## Before You Start

- **Bug reports and feature requests:** Please open an issue using the repository's [issue forms](https://github.com/LukaszStrz/raft-mq/issues/new/choose) before starting work on a non-trivial change so we can align on scope and design.
- **Security vulnerabilities:** Do **not** open a public issue. Follow [SECURITY.md](SECURITY.md) to submit a private vulnerability report.

## Development Setup

- **Line endings & formatting:** This repository enforces `LF` line endings across platforms via [`.gitattributes`](.gitattributes) and [`.editorconfig`](.editorconfig) (with `CRLF` reserved for `.sln`, `.cmd`, and `.bat`). Ensure your editor respects `.editorconfig`.
- **.NET SDK:** The required SDK is pinned in [`global.json`](global.json) (.NET 11). Libraries target `net10.0` (LTS) and `net11.0`; tests run on `net11.0`.
- **Build and test:**
  ```sh
  dotnet build RaftMq.slnx
  dotnet test --solution RaftMq.CI.slnf     # unit and integration tests, as CI runs them
  ```
- **Test coverage:** CI's Linux leg reports line and branch coverage per library in the `Build and test (linux)` job summary, and warns (without failing) when `RaftMq.Core` drops below the 85 % target. The full HTML report is in the run's `test-results-linux` artifact, under `coverage/`. Locally, add `--coverage --coverage-output-format cobertura` to `dotnet test`.
- **End-to-end tests** in `tests/RaftMq.E2ETests` use [Testcontainers](https://dotnet.testcontainers.org/) and need a running Docker engine. CI never runs them; run them locally with:
  ```sh
  dotnet test --project tests/RaftMq.E2ETests
  ```
  They start a `rabbitmq:4-management` container and run real sample node processes (`RaftMq.Samples.Node`) against it, one test at a time, to check the spec's Success Criteria 1 to 4 and a broker restart. A full run takes about 5 minutes, most of it the 20 leader-kill runs of Criterion 2; set `RAFTMQ_E2E_RUNS` to fewer runs for a quicker check. Each test writes its measured times to the test output (`--report-trx` keeps them in a `.trx` file). The throughput benchmark in the same project is an explicit test that a normal run skips; [docs/benchmarks.md](docs/benchmarks.md) has its command and the published results.
  Mark every E2E test class with `[Trait("Category", "E2E")]`, and add any new CI-safe test project to `RaftMq.CI.slnf`.
- **RabbitMQ transport tests** in `tests/RaftMq.Transport.RabbitMQ.Tests` (unit tests plus the transport conformance suite) need a RabbitMQ broker. They are the one broker-based exception: CI runs them in their own step on the Linux leg, against a `rabbitmq:4-management` service container, so the project is not in `RaftMq.CI.slnf`. Locally, start a broker and run them:
  ```sh
  docker run -d --rm -p 127.0.0.1:5672:5672 -p 127.0.0.1:15672:15672 rabbitmq:4-management
  dotnet test --project tests/RaftMq.Transport.RabbitMQ.Tests
  ```
  They connect to `amqp://guest:guest@localhost:5672` unless `RAFTMQ_RABBITMQ_URI` names another broker. The reconnect tests force-close connections through the management API at `http://guest:guest@localhost:15672`, or `RAFTMQ_RABBITMQ_MANAGEMENT_URI`.
- **Deterministic simulation** in `tests/RaftMq.Core.Tests/Simulation` runs Raft clusters over the fault-injecting InMemory transport and checks the Raft invariants after every step. CI runs seeds 1 to 100 on every pull request. The **Nightly simulation** workflow runs 10,000 fresh random seeds, but only on nights when `main` has new commits since its last finished run; run it by hand from the Actions tab (it then always runs, with a seed count you choose). Its summary lists any failing seeds, and the test report is uploaded as an artifact. A failure prints its seed and the last events; replay it, or run many random seeds, with:
  ```sh
  RAFTMQ_SEED=1234 dotnet test --project tests/RaftMq.Core.Tests -- --filter-class "*SimulationTests"
  RAFTMQ_SEEDS=10000 dotnet test --project tests/RaftMq.Core.Tests -- --filter-method "*Every_invariant_holds"
  ```
  Turn every seed that finds a bug into a fixed-seed regression test.
- **Wiki and doc links:** CI fails a pull request whose Markdown in `wiki/`, `docs/` or `README.md` links to a file on `main` (`raw.githubusercontent.com/LukaszStrz/raft-mq/main/...` or `github.com/LukaszStrz/raft-mq/blob/main/...`) that does not exist on the branch, so rename or delete an image or doc together with its links. Run the check locally with `eng/check-repo-links.sh`.
- **Assertions:** tests use [FluentAssertions](https://fluentassertions.com/) 8, which is under the Xceed Community License: free for this open-source project, and test-only, so it never ships in the packages. Commercial use needs a paid licence, so check before you copy the test setup into commercial code.

## Pull Request Workflow

1. **Branch from `main`:** Create a short-lived topic branch (`feat/<topic>`, `fix/<topic>`, `docs/<topic>`, `chore/<topic>`).
2. **Keep changes focused:** One logical change per pull request.
3. **Pull request titles:** The repository uses **squash merges** with the pull request title as the final commit subject and the pull request body as the commit message. Use [Conventional Commits](https://www.conventionalcommits.org/) format for PR titles:
   - `feat: ...`
   - `fix: ...`
   - `perf: ...`
   - `docs: ...`
   - `refactor: ...`
   - `test: ...`
   - `chore: ...`
4. **Quality gates:** All automated checks and review conversations must be resolved before merging. CI builds and tests on Linux and Windows; the `Build and test (linux)` and `Build and test (windows)` checks are required and block merging when they fail.
5. **Security checks:** [CodeQL](.github/workflows/codeql.yml) analyzes the C# libraries and the workflows on every PR and push to `main` (checks `CodeQL (csharp)` and `CodeQL (actions)`), and [dependency review](.github/workflows/dependency-review.yml) fails a PR that adds a dependency with a known vulnerability of moderate severity or higher (check `Dependency review`). Alerts are listed under the repository's Security tab.
6. **Dependency updates:** [Dependabot](.github/dependabot.yml) opens grouped weekly PRs for NuGet packages, GitHub Actions and the .NET SDK in `global.json`, titled `chore(deps): ...`.

## Claude Reviews

Claude reviews pull requests through the [Claude PR review workflow](.github/workflows/claude-review.yml). Each review is paid for with Anthropic API credits, so each PR gets one automatic review and later reviews are on request:

- A PR gets one Claude Sonnet 5.5 review when it is opened as a ready (non-draft) PR, or when a draft is marked ready for review. Pushes never start a review, and neither does reopening a PR.
- To ask for another review, add one of these labels to a ready PR. The workflow removes the label when it starts, so you can add it again later.
- Drafts, fork PRs and Dependabot PRs are never reviewed.

| Label | Model | Relative cost |
| --- | --- | --- |
| `claude-review-sonnet` | Claude Sonnet 5.5 | 1x |
| `claude-review-opus` | Claude Opus 5.5 | about 2x |

To keep costs down:

- Open a PR as a draft while it is still changing, and mark it ready for review once it is complete: that starts its one automatic review.
- Batch review fixes into one push, then ask for one follow-up review with a label if you need it.
- Agents may push the fixes for a review's findings to the reviewed PR without asking, but must ask the owner before pushing anything else to it.
- A review stops after 25 turns, and a review that has started always runs to completion.

Reviews follow [REVIEW.md](REVIEW.md) and the `code-review-and-quality` skill from the owner's fork of [agent-skills](https://github.com/LukaszStrz/agent-skills), loaded as a Claude Code plugin from the fork's `main` branch, so fork updates apply without a change here.

This is an accepted risk: whatever is on the fork's `main` runs in the review job, which can request the job's OIDC token (used for Anthropic Workload Identity Federation) and holds a `pull-requests: write` token. The `--allowedTools` list only limits the model's tool calls. Plugin hooks (`hooks/hooks.json`) and MCP servers (`.mcp.json`) in the plugin directory are loaded by Claude Code and run outside that list. The fork has hook scripts but no `hooks/hooks.json` today, so nothing runs now. To keep it that way, protect `main` on the fork, keep two-factor authentication on, and when syncing the fork from upstream, check that no `hooks/hooks.json` or `.mcp.json` arrives.

Changes to `claude-review.yml` take effect only after they are merged: on a PR that changes that file, the review step skips itself.

## Releasing

Versions are computed automatically from Conventional Commit PR titles by [release-please](https://github.com/googleapis/release-please), run by the [Release workflow](.github/workflows/release.yml):

- After each merge to `main`, release-please opens or updates a release PR titled `chore: release X.Y.Z` that bumps the version in `Directory.Build.props` and updates `CHANGELOG.md`.
- `fix:` bumps the patch version, `feat:` the minor version, and `feat!:` or a `BREAKING CHANGE:` footer the major version. Below 1.0.0, breaking changes bump the minor version.
- Merging the release PR tags the commit `vX.Y.Z` and creates the GitHub release. The Release workflow then runs the full CI on the tag (the same `ci.yml` jobs as a PR, including the RabbitMQ transport tests and Windows), and only if it passes builds, packs and publishes `RaftMq.Core` and `RaftMq.Transport.RabbitMQ` to nuget.org through Trusted Publishing.
- To force a version, put `Release-As: 1.0.0` in the squash commit message body when merging. That is the PR description only if the repository's squash merge message setting is "Pull request title and description".
- Builds of PRs and `main` that are not releases are packed as prereleases (`X.Y.Z-pr.N.R`, `X.Y.Z-ci.R`) and kept as CI artifacts only.

Before merging a release PR:

- **Approve its workflow runs.** The release PR is opened and updated by `github-actions[bot]`, so its CI, CodeQL and dependency review runs wait for approval. Open the PR's latest commit and click **Approve and run workflows**; the required checks can't pass until you do. Each push to `main` updates the PR, so approve again on its new latest commit.
- **Run the E2E suite locally.** Nothing in CI runs the Docker-based tests in `tests/RaftMq.E2ETests`, so run them on the release PR's branch: `dotnet test --project tests/RaftMq.E2ETests` (needs Docker).

## License

By contributing to `raft-mq`, you agree that your contributions will be licensed under the [MIT License](LICENSE).
