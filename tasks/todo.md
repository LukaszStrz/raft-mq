# raft-mq V1 task list

The tasks live in GitHub issues, the single tracker, grouped into one
[milestone](https://github.com/LukaszStrz/raft-mq/milestones) per phase.
Each issue holds the task's description, acceptance criteria, files and dependencies. This file only
lists them in plan order and holds the standing bar; it has no checkboxes, so it does not need updating
when a task is done. Design and order: [`tasks/plan.md`](plan.md). Spec: [`spec/SPEC.md`](../spec/SPEC.md).

Each task is one PR, and the PR description says `Closes #N` for its issue, so merging the PR closes it.

## Standing bar

**Every task** also meets the standing bar: `dotnet build RaftMq.slnx` with no warnings,
`dotnet test --solution RaftMq.CI.slnf` green, `dotnet format --verify-no-changes` clean, new public
types listed in `PublicAPI.Unshipped.txt`, new CI-safe test projects added to `RaftMq.CI.slnf`, and
the spec updated first if the task changes a behavior it defines.

Focused test runs use xUnit v3 filters, e.g.
`dotnet test --project tests/RaftMq.Core.Tests --filter-class "*ElectionTests"`.

## Phase 1: Foundation

- [#13](https://github.com/LukaszStrz/raft-mq/issues/13) T01: Enable public API, AOT and trimming analyzers
- [#14](https://github.com/LukaszStrz/raft-mq/issues/14) T02: Core identifiers, log entry and configuration types
- [#15](https://github.com/LukaszStrz/raft-mq/issues/15) T03: Transport contract and wire message types
- [#16](https://github.com/LukaszStrz/raft-mq/issues/16) T04: System.Text.Json envelope serializer
- [#17](https://github.com/LukaszStrz/raft-mq/issues/17) T05: InMemory transport and transport conformance suite
- [#18](https://github.com/LukaszStrz/raft-mq/issues/18) T06: Fault injection for the InMemory transport

## Phase 2: Raft engine core

- [#19](https://github.com/LukaszStrz/raft-mq/issues/19) T07: Storage abstraction and in-memory storage
- [#20](https://github.com/LukaszStrz/raft-mq/issues/20) T08: Leader election in the Raft state machine
- [#21](https://github.com/LukaszStrz/raft-mq/issues/21) T09: PreVote and CheckQuorum
- [#22](https://github.com/LukaszStrz/raft-mq/issues/22) T10: Log replication and commit
- [#23](https://github.com/LukaszStrz/raft-mq/issues/23) T11: Node event loop and durable storage writer
- [#24](https://github.com/LukaszStrz/raft-mq/issues/24) T12: Applier loop, IStateMachine and ProposeAsync
- [#25](https://github.com/LukaszStrz/raft-mq/issues/25) T13: Deterministic simulation harness with Raft invariants

## Phase 3: Engine features

- [#26](https://github.com/LukaszStrz/raft-mq/issues/26) T14: Forward proposals from followers
- [#27](https://github.com/LukaszStrz/raft-mq/issues/27) T15: Replicated client sessions (deduplication)
- [#28](https://github.com/LukaszStrz/raft-mq/issues/28) T16: Proposal settlement and retry-safe ProposalId
- [#29](https://github.com/LukaszStrz/raft-mq/issues/29) T17: ReadBarrierAsync using ReadIndex
- [#30](https://github.com/LukaszStrz/raft-mq/issues/30) T18: Snapshots, compaction and InstallSnapshot
- [#31](https://github.com/LukaszStrz/raft-mq/issues/31) T19: Leadership transfer
- [#32](https://github.com/LukaszStrz/raft-mq/issues/32) T20: File storage

## Phase 4: Discovery and membership

- [#33](https://github.com/LukaszStrz/raft-mq/issues/33) T21: Discovery announcements and heartbeats
- [#34](https://github.com/LukaszStrz/raft-mq/issues/34) T22: Single-server membership changes and learners
- [#35](https://github.com/LukaszStrz/raft-mq/issues/35) T23: Tombstones and wipe on removal
- [#36](https://github.com/LukaszStrz/raft-mq/issues/36) T24: Automatic join and promotion
- [#37](https://github.com/LukaszStrz/raft-mq/issues/37) T25: Stale demotion and removal above MinVoters
- [#38](https://github.com/LukaszStrz/raft-mq/issues/38) T26: ExpectInitialMembers bootstrap handshake
- [#39](https://github.com/LukaszStrz/raft-mq/issues/39) T27: Split bootstrap detection and Dissolve
- [#40](https://github.com/LukaszStrz/raft-mq/issues/40) T28: Graceful leave

## Phase 5: Hosting and observability

- [#41](https://github.com/LukaszStrz/raft-mq/issues/41) T29: DI registration, options validation and hosted service
- [#42](https://github.com/LukaszStrz/raft-mq/issues/42) T30: Logging, metrics, tracing and health check

## Track B: RabbitMQ plugin

- [#43](https://github.com/LukaszStrz/raft-mq/issues/43) T31: RabbitMQ transport
- [#44](https://github.com/LukaszStrz/raft-mq/issues/44) T32: RabbitMQ reconnect with backoff

## Phase 6: Sample, E2E and benchmarks

- [#45](https://github.com/LukaszStrz/raft-mq/issues/45) T33: Sample node with control endpoint
- [#46](https://github.com/LukaszStrz/raft-mq/issues/46) T34: Dashboard process manager
- [#47](https://github.com/LukaszStrz/raft-mq/issues/47) T35: Live cluster view
- [#48](https://github.com/LukaszStrz/raft-mq/issues/48) T36: RabbitMQ end-to-end tests
- [#49](https://github.com/LukaszStrz/raft-mq/issues/49) T37: Failover timing and throughput benchmark
- [#110](https://github.com/LukaszStrz/raft-mq/issues/110) T41: Aspire stack for the sample and dashboard

## Phase 7: Packaging, docs and release

- [#50](https://github.com/LukaszStrz/raft-mq/issues/50) T38: Package metadata and content checks
- [#51](https://github.com/LukaszStrz/raft-mq/issues/51) T39: User docs
- [#100](https://github.com/LukaszStrz/raft-mq/issues/100) T40: Plain-language GitHub wiki

## Checkpoint 6: V1 release

- [#52](https://github.com/LukaszStrz/raft-mq/issues/52) Checkpoint 6: V1 release (evidence for every Success Criterion)
