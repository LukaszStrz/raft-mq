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
- **End-to-end tests** in `tests/RaftMq.E2ETests` use [Testcontainers](https://dotnet.testcontainers.org/) and need a running Docker engine. CI does not run them; run them locally with:
  ```sh
  dotnet test --project tests/RaftMq.E2ETests
  ```
  Mark every E2E test class with `[Trait("Category", "E2E")]`, and add any new CI-safe test project to `RaftMq.CI.slnf`.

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
4. **Quality gates:** All automated checks and review conversations must be resolved before merging.

## Releasing

Maintainers release by tagging a commit on `main` with its version:

```sh
git tag v1.0.0
git push origin v1.0.0
```

The [Publish workflow](.github/workflows/publish.yml) builds and tests the CI solution, packs `RaftMq.Core` and `RaftMq.Transport.RabbitMQ` with the tag's version (without the `v`), pushes them to nuget.org through Trusted Publishing, and creates a GitHub release with generated notes. A tag with a suffix, such as `v1.1.0-beta.1`, publishes a prerelease.

## License

By contributing to `raft-mq`, you agree that your contributions will be licensed under the [MIT License](LICENSE).
