# Implementation Plan: raft-mq V1

Source spec: [`spec/SPEC.md`](../spec/SPEC.md) (merged in #8). Task details, acceptance criteria and
verification steps are in one GitHub issue per task, listed in [`tasks/todo.md`](todo.md).

## Overview

V1 delivers a .NET Raft library whose only network is a message broker: a broker-agnostic core
(`RaftMq.Core`: engine, storage, discovery and membership, hosting, InMemory transport), a RabbitMQ
plugin (`RaftMq.Transport.RabbitMQ`), a test pyramid that ends in a deterministic simulation suite,
and a sample with a Blazor dashboard that spawns and kills node processes, runnable as one Aspire
stack. The plan has 41 tasks,
each one pull request, grouped into 7 phases with a checkpoint after each.

## Architecture decisions

These come from the spec (decisions D-1 to D-12) and only restate what shapes the order of work.

- **Pure step core first.** The Raft rules live in `RaftStateMachine.Step(input, now) → StepResult`
  (spec, Code Style). Election, replication, sessions and membership are unit-tested on that core
  before any thread, timer or transport is involved. The node runtime (actor loop, storage writer,
  applier) is a thin shell added once the core can elect and replicate.
- **Contract before implementations.** `ITransport`, the envelope and the conformance suite land
  before either transport, so InMemory and RabbitMQ are both written against the same tests.
- **Simulation harness early.** It is built right after the first replicating runtime (task 13), not at
  the end, and every later engine task adds its invariant or scenario to it. Consensus bugs are cheap
  only when caught here.
- **Static configuration until bootstrap exists.** Tasks before phase 4 form clusters through an
  internal `StaticConfiguration` test hook and `BootstrapMode.Single`. The discovery-based
  `ExpectInitialMembers(n)` replaces it in task 26; the hook stays internal for tests.
- **RabbitMQ plugin in parallel.** It depends only on the transport contract (phase 1), so it can be
  built alongside the engine and is ready when hosting lands.
- **Release-please stays closed until V1.** Every `feat:` and `fix:` PR updates the open
  `chore: release 0.1.0` PR. Merging it publishes to nuget.org, so the owner leaves it open until the
  final checkpoint. Internal engine work uses `feat:` anyway so the changelog tells the story.

## Dependency graph

```
T01 build hardening
 └─ T02 primitives ─┬─ T03 transport contract + messages ─ T04 serializer
                    │        └─ T05 InMemory + conformance ─ T06 fault injection
                    │                 └─ T31 RabbitMQ ─ T32 reconnect        (parallel track B)
                    └─ T07 storage abstraction
                             └─ T08 election ─ T09 PreVote/CheckQuorum ─ T10 replication
                                      └─ T11 node loop ─┬─ T12 applier + ProposeAsync
                                                        │    └─ T13 simulation harness (needs T06)
                                                        │         ├─ T14 forwarding ─ T15 sessions ─┬─ T16 settlement
                                                        │         │                                 └─ T18 snapshots
                                                        │         ├─ T17 ReadBarrier, T19 leader transfer
                                                        │         └─ phase 4 membership T21–T28 (after T18; T28 also needs T19)
                                                        │              └─ phase 5 hosting T29–T30 (also needs T20)
                                                        │                   └─ phase 6 sample T33–T35, Aspire T41, E2E T36–T37
                                                        └─ T20 FileStorage (track C, needs only T07 and T11)
docs and packaging T38–T39 run alongside from phase 5; the wiki T40 comes last, after T35, T39 and T41
```

## Task list

Titles are the proposed PR titles (Conventional Commits, AGENTS.md). Size: S = 1–2 files,
M = 3–5 files, L = more (none planned).

### Phase 1: Foundation

- [#13](https://github.com/LukaszStrz/raft-mq/issues/13) T01 `chore: enable public API, AOT and trimming analyzers` (S)
- [#14](https://github.com/LukaszStrz/raft-mq/issues/14) T02 `feat: add core identifiers, log entry and configuration types` (M)
- [#15](https://github.com/LukaszStrz/raft-mq/issues/15) T03 `feat: add transport contract and wire message types` (M)
- [#16](https://github.com/LukaszStrz/raft-mq/issues/16) T04 `feat: add System.Text.Json envelope serializer` (M)
- [#17](https://github.com/LukaszStrz/raft-mq/issues/17) T05 `feat: add InMemory transport and transport conformance suite` (M)
- [#18](https://github.com/LukaszStrz/raft-mq/issues/18) T06 `feat: add fault injection to the InMemory transport` (M)

**Checkpoint 1:** InMemory transport passes the conformance suite on all three OSes; the public API
files list only the intended types.

### Phase 2: Raft engine core (static configuration)

- [#19](https://github.com/LukaszStrz/raft-mq/issues/19) T07 `feat: add storage abstraction and in-memory storage` (S)
- [#20](https://github.com/LukaszStrz/raft-mq/issues/20) T08 `feat: add leader election to the Raft state machine` (M)
- [#21](https://github.com/LukaszStrz/raft-mq/issues/21) T09 `feat: add PreVote and CheckQuorum` (S)
- [#22](https://github.com/LukaszStrz/raft-mq/issues/22) T10 `feat: add log replication and commit` (M)
- [#23](https://github.com/LukaszStrz/raft-mq/issues/23) T11 `feat: add node event loop and durable storage writer` (M)
- [#24](https://github.com/LukaszStrz/raft-mq/issues/24) T12 `feat: add applier loop, IStateMachine and ProposeAsync` (M)
- [#25](https://github.com/LukaszStrz/raft-mq/issues/25) T13 `test: add deterministic simulation harness with Raft invariants` (M)

**Checkpoint 2:** a 3–5 node static cluster over the faulty InMemory transport elects, replicates
and applies; 100 fixed seeds pass every invariant. **Review with the owner before phase 3.**

### Phase 3: Engine features

- [#26](https://github.com/LukaszStrz/raft-mq/issues/26) T14 `feat: forward proposals from followers to the leader` (S)
- [#27](https://github.com/LukaszStrz/raft-mq/issues/27) T15 `feat: deduplicate proposals with replicated client sessions` (M)
- [#28](https://github.com/LukaszStrz/raft-mq/issues/28) T16 `feat: settle proposals and retry safely with proposal ids` (M)
- [#29](https://github.com/LukaszStrz/raft-mq/issues/29) T17 `feat: add ReadBarrierAsync using ReadIndex` (S)
- [#30](https://github.com/LukaszStrz/raft-mq/issues/30) T18 `feat: add snapshots, log compaction and InstallSnapshot` (M)
- [#31](https://github.com/LukaszStrz/raft-mq/issues/31) T19 `feat: add leadership transfer` (S)
- [#32](https://github.com/LukaszStrz/raft-mq/issues/32) T20 `feat: add file storage` (M) — can run in parallel with T14–T19

**Checkpoint 3:** simulation adds crashes and restarts with FileStorage; the "no proposal applied
twice" invariant holds over 1,000 seeds.

### Phase 4: Discovery and membership

- [#33](https://github.com/LukaszStrz/raft-mq/issues/33) T21 `feat: add discovery announcements and heartbeats` (M)
- [#34](https://github.com/LukaszStrz/raft-mq/issues/34) T22 `feat: add single-server membership changes and learners` (M)
- [#35](https://github.com/LukaszStrz/raft-mq/issues/35) T23 `feat: tombstone removed nodes and wipe on removal` (M)
- [#36](https://github.com/LukaszStrz/raft-mq/issues/36) T24 `feat: add automatic join and promotion of learners` (S)
- [#37](https://github.com/LukaszStrz/raft-mq/issues/37) T25 `feat: demote and remove stale members above MinVoters` (S)
- [#38](https://github.com/LukaszStrz/raft-mq/issues/38) T26 `feat: add ExpectInitialMembers bootstrap handshake` (M)
- [#39](https://github.com/LukaszStrz/raft-mq/issues/39) T27 `feat: detect and resolve split bootstrap` (M)
- [#40](https://github.com/LukaszStrz/raft-mq/issues/40) T28 `feat: add graceful leave` (S)

**Checkpoint 4:** simulation covers concurrent starts of n, n+1 and 2n nodes, joins, leaves,
kills and removed nodes returning; no static-configuration hook is used outside tests.
**Review with the owner.**

### Phase 5: Hosting and observability

- [#41](https://github.com/LukaszStrz/raft-mq/issues/41) T29 `feat: add DI registration, options validation and hosted service` (M)
- [#42](https://github.com/LukaszStrz/raft-mq/issues/42) T30 `feat: add logging, metrics, tracing and health check` (M)

### Track B: RabbitMQ plugin (parallel, from checkpoint 1)

- [#43](https://github.com/LukaszStrz/raft-mq/issues/43) T31 `feat: add RabbitMQ transport` (M, includes the CI service container per D-4)
- [#44](https://github.com/LukaszStrz/raft-mq/issues/44) T32 `feat: reconnect RabbitMQ transport with backoff` (S)

**Checkpoint 5:** `RaftMq.IntegrationTests` runs hosted clusters over InMemory in CI;
RabbitMQ conformance passes on the Linux leg.

### Phase 6: Sample, E2E and benchmarks

- [#45](https://github.com/LukaszStrz/raft-mq/issues/45) T33 `feat: add sample node with control endpoint` (M)
- [#46](https://github.com/LukaszStrz/raft-mq/issues/46) T34 `feat: add dashboard process manager` (M)
- [#47](https://github.com/LukaszStrz/raft-mq/issues/47) T35 `feat: add live cluster view to the dashboard` (M)
- [#48](https://github.com/LukaszStrz/raft-mq/issues/48) T36 `test: add RabbitMQ end-to-end tests` (M)
- [#49](https://github.com/LukaszStrz/raft-mq/issues/49) T37 `test: add failover timing and throughput benchmark` (S)
- [#110](https://github.com/LukaszStrz/raft-mq/issues/110) T41 `feat: run the sample and dashboard with an Aspire AppHost` (M) — after T35; adds an AppHost with a RabbitMQ resource and the dashboard, so `aspire run` starts everything

### Phase 7: Packaging, docs and release

- [#50](https://github.com/LukaszStrz/raft-mq/issues/50) T38 `chore: complete package metadata and content checks` (S) — can start any time after T01
- [#51](https://github.com/LukaszStrz/raft-mq/issues/51) T39 `docs: add getting started, configuration and plugin authoring guides` (M)
- [#100](https://github.com/LukaszStrz/raft-mq/issues/100) T40 plain-language GitHub wiki (M) — edits the wiki repository, not a PR to `main`; done last, after the sample and dashboard (T33–T35), T39 and the Aspire stack (T41)

**Checkpoint 6 (V1 release):** every Success Criterion in the spec is checked off with evidence
(see [#52](https://github.com/LukaszStrz/raft-mq/issues/52)); then the owner merges the release-please PR, which tags v0.1.0 and publishes.

## Parallel tracks

Up to three sessions can work at once without touching the same files:

| Track | Tasks | Starts after |
|---|---|---|
| A: engine | T07–T19, T21–T28 (sequential) | T02 (T07, T08 also need T03) |
| B: transports | T05, T06, then T31, T32 | T04 |
| C: storage | T20 | T11 |
| D: packaging/docs | T38, then T39, then T40 | T01 (T39 needs T29 and T31; T40 needs T35, T39 and T41) |
| E: sample | T33 → T34 → T35, then T41; T36, T37 | T29 + T31 |

Inside phase 3, T17 and T19 are independent of T15–T16 and can be split off to a second session.
Engine tasks in track A all touch `RaftStateMachine`, so they stay sequential to avoid conflicts.

## Risks and mitigations

| Risk | Impact | Mitigation |
|---|---|---|
| Bootstrap handshake or split-bootstrap logic has a safety hole | High | Built only after the simulation harness exists; T26/T27 ship with their own scenario seeds; spec's "add an invariant for every consensus bug" rule. |
| Durability barrier wrong (reply sent before fsync) | High | T11 tests the barrier with a storage fake that delays writes; simulation crashes nodes between write and ack. |
| Exactly-once sessions are subtle (window, floor, expiry) | High | Split into replicated side (T15) and client side (T16); invariant "no id applied twice, none skipped wrongly" in the harness. |
| Broker latency makes default timings too tight | Medium | T37 measures failover; spec says defaults get tuned before 1.0. Changing defaults is "ask first". |
| Accidental release of an unfinished 0.1.0 | Medium | Owner keeps the release-please PR open until checkpoint 6. |
| Claude review cost | Medium | Reviews only by the owner's label; one push per review round; ask before pushing changes unrelated to the review to a reviewed PR. |
| CI time grows with simulation seeds | Low | CI runs fixed seeds (≤ 2 min); large random-seed runs (10,000 for Success Criterion 5) run locally on demand (T13) and in a nightly workflow that runs only when `main` changed since its last run. |
| `net10.0` lacks an API used on `net11.0` | Low | Both targets build in every PR; T01 turns on warnings as errors locally. |

## Open questions

None blocking. These need the owner when their task comes up:

- T31 changes the CI workflow, which the spec lists under "Ask first"; D-4 already approves the
  RabbitMQ service container.
- T37: where to publish benchmark numbers (docs page in the repo is the default).
