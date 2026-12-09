# raft-mq V1 task list

Plan and order: [`tasks/plan.md`](plan.md). Spec: [`spec/SPEC.md`](../spec/SPEC.md).
Each task is one PR. Tick a task when its PR merges.

**Every task** also meets the standing bar: `dotnet build RaftMq.slnx` with no warnings,
`dotnet test --solution RaftMq.CI.slnf` green, `dotnet format --verify-no-changes` clean, new public
types listed in `PublicAPI.Unshipped.txt`, new CI-safe test projects added to `RaftMq.CI.slnf`, and
the spec updated first if the task changes a behavior it defines.

Focused test runs use xUnit v3 filters, e.g.
`dotnet test --project tests/RaftMq.Core.Tests --filter-class "*ElectionTests"`.

---

## Phase 1: Foundation

### T01 Enable public API, AOT and trimming analyzers
`chore:` · Deps: none · Size S

Reach the spec's "target state, added with the first code PR": warnings as errors locally,
`IsAotCompatible` and trimming analyzers on library projects, `Microsoft.CodeAnalysis.PublicApiAnalyzers`
with empty `PublicAPI.Shipped.txt` / `Unshipped.txt` per library. Add `FluentAssertions` 8 and
`Microsoft.Extensions.TimeProvider.Testing` to central package versions and the test props.

- [ ] Building with a warning fails locally, not only in CI
- [ ] Adding a public type without listing it fails the build
- [ ] Smoke test rewritten with FluentAssertions and passes

Files: `Directory.Build.props`, `src/Directory.Build.props`, `Directory.Packages.props`,
`tests/Directory.Build.props`, `src/*/PublicAPI.*.txt`

### T02 Core identifiers, log entry and configuration types
`feat:` · Deps: T01 · Size M

`NodeId` (128-bit, `New()`, `FromEnvironmentOrNew()`, ordering for bootstrap sets), `ProposalId`
(clientId + seq), `LogEntry` (index, term, kind: command / configuration / no-op / session / dissolve,
leader timestamp, payload), `ClusterConfiguration` (voters, learners, tombstones), `RaftRole`,
`NotLeaderException`, `ProposalOutcomeUnknownException`.

- [ ] Value semantics and ordering of `NodeId` tested, including the lexicographic set order used in bootstrap
- [ ] `ClusterConfiguration` rejects a node that is both voter and learner, and any tombstoned id

Files: `src/RaftMq.Core/{NodeId,ProposalId,LogEntry,ClusterConfiguration,Exceptions}.cs`, tests

### T03 Transport contract and wire message types
`feat:` · Deps: T02 · Size M

`ITransport`, `TransportContext`, `InboundMessage`, `TransportState` exactly as in the spec. The
envelope record (`v`, `cluster`, `from`, `to`, `type`, `term`, `incarnation`, `body`) and one record per
message type in the spec's complete V1 list, including the `preVote` flag and `InstallSnapshot`
offset/done.

- [ ] Every message type from the spec's envelope table exists, and no others
- [ ] No broker type appears in `RaftMq.Core`

Files: `src/RaftMq.Core/Transport/*.cs`, `src/RaftMq.Core/Messages/*.cs`

### T04 System.Text.Json envelope serializer
`feat:` · Deps: T03 · Size M

`IMessageSerializer` and the default source-generated STJ implementation (D-5). Receiving side drops
and logs once on a protocol `major.minor` mismatch (D-10) and on a foreign cluster name.

- [ ] Round-trip test for every message type
- [ ] Version mismatch and wrong cluster are dropped, logged once per sender
- [ ] Serializer is trim/AOT clean (no reflection warnings)

Files: `src/RaftMq.Core/Serialization/*.cs`, tests

### T05 InMemory transport and transport conformance suite
`feat:` · Deps: T04 · Size M

New library project `tests/RaftMq.Transport.Conformance` with an abstract xUnit test class every plugin
derives from: addressing, cluster isolation, broadcast including sender, never blocking, duplicate
NodeId's second `StartAsync` fails. `InMemoryTransport` (hub per process) in the core, passing it.

- [ ] Conformance suite is a non-test library referenced by plugin test projects
- [ ] `InMemoryTransportConformanceTests` in `RaftMq.Core.Tests` passes on all three OSes

Files: `tests/RaftMq.Transport.Conformance/*`, `src/RaftMq.Core/Transport/InMemory/*`, `RaftMq.slnx`,
`RaftMq.CI.slnf`

### T06 Fault injection for the InMemory transport
`feat:` · Deps: T05 · Size M

Seeded loss, delay, duplication, reordering, partitions (symmetric and one-way), node pause, all driven
by `TimeProvider` and an injected `Random`, so runs are reproducible.

- [ ] Same seed gives the same delivery sequence (test)
- [ ] Partitions can be added and healed at runtime
- [ ] Fault-free configuration still passes conformance

Files: `src/RaftMq.Core/Transport/InMemory/FaultPolicy.cs` and hub changes, tests

---

## Phase 2: Raft engine core

### T07 Storage abstraction and in-memory storage
`feat:` · Deps: T02 · Size S

`IRaftStorage` (term, votedFor, append, truncate-from, read range, snapshot metadata and stream,
persisted configuration, bootstrap lock, wipe). `InMemoryStorage`. A reusable storage contract test
class for T20.

- [ ] Storage contract tests pass for `InMemoryStorage`

Files: `src/RaftMq.Core/Storage/{IRaftStorage,InMemoryStorage}.cs`, tests

### T08 Leader election in the Raft state machine
`feat:` · Deps: T03, T07 · Size M

`RaftStateMachine.Step(input, now) → StepResult` (state changes, persistence requests, outbound
messages). Follower / Candidate / Leader, randomized election timeout, RequestVote with log
up-to-dateness, term stepping down, empty heartbeats. Static configuration only.

- [ ] Unit tests for each election rule in the Raft paper §5.2 and §5.4.1
- [ ] A vote is never granted twice in one term (test)

Files: `src/RaftMq.Core/Engine/{RaftStateMachine,StepResult,RaftInput}.cs`, tests

### T09 PreVote and CheckQuorum
`feat:` · Deps: T08 · Size S

PreCandidate role; PreVote never changes receiver's term or vote; leader steps down after an election
timeout without hearing from a majority.

- [ ] A rejoining partitioned node does not bump the cluster term (test)
- [ ] Minority leader steps down within one election timeout (test)

Files: `Engine/RaftStateMachine.*.cs`, tests

### T10 Log replication and commit
`feat:` · Deps: T09 · Size M

AppendEntries with consistency check, conflict truncation, nextIndex backoff, commit only on majority
of current-term entries, election no-op, `MaxBatchBytes` batching and a pipelining limit. Leader
stamps entries with its clock, clamped to be non-decreasing.

- [ ] Figure 8 scenario of the Raft paper never commits an old-term entry by counting (test)
- [ ] Batches never exceed `MaxBatchBytes` (test)

Files: `Engine/RaftStateMachine.Replication.cs`, `Engine/LeaderState.cs`, tests

### T11 Node event loop and durable storage writer
`feat:` · Deps: T10 · Size M

`RaftNode` actor loop over a `Channel<T>` (messages, timer ticks, proposals), timers on
`TimeProvider`, storage writer off the loop with the durability barrier: replies that reveal a vote,
term or appended entries leave only after the write completes; leader counts its own match index only
when durable. `RaftNodeBuilder` (non-DI) with an internal static-configuration hook and
`BootstrapMode.Single`. In-memory storage forces a fresh NodeId per start.

- [ ] With a storage fake that delays writes, no vote grant or AppendEntries success is sent early
- [ ] Heartbeats keep flowing while storage is blocked
- [ ] Three nodes elect a leader over the InMemory transport with `FakeTimeProvider`

Files: `Engine/RaftNode.cs`, `Engine/StorageWriter.cs`, `RaftNodeBuilder.cs`, tests

### T12 Applier loop, IStateMachine and ProposeAsync
`feat:` · Deps: T11 · Size M

Applier loop separate from the engine loop; `IStateMachine.ApplyAsync`; leader-only `ProposeAsync`
returning the apply result; `LeaderChanged` / `RoleChanged` raised on the thread pool;
`GetStatus()`; shipped `KeyValueStateMachine`.

- [ ] A slow `ApplyAsync` does not delay heartbeats (test)
- [ ] An event handler calling `ProposeAsync` does not deadlock (test)
- [ ] Every node applies the same commands in the same order (3-node test)

Files: `Engine/Applier.cs`, `IStateMachine.cs`, `IRaftNode.cs`, `KeyValueStateMachine.cs`, tests

### T13 Deterministic simulation harness with Raft invariants
`test:` · Deps: T06, T12 · Size M

Harness that runs 3–7 nodes over the faulty InMemory transport with `FakeTimeProvider`, drives random
proposals, crashes and restarts, and checks after every step: one leader per term, log matching,
leader completeness, state machine safety, committed entries never lost. Prints and replays a failing
seed. CI runs a fixed seed list.

- [ ] 100 fixed seeds pass in under 2 minutes in CI
- [ ] A deliberately broken rule (e.g. commit by counting old-term entries) is caught (test of the harness)
- [ ] `RAFTMQ_SEED=<n>` replays one seed

Files: `tests/RaftMq.Core.Tests/Simulation/*`

---

## Phase 3: Engine features

### T14 Forward proposals from followers
`feat:` · Deps: T13 · Size S

`ForwardProposal` / `ForwardProposalResult`; `NotLeaderException` with leader id when forwarding is off
or no leader is known.

- [ ] Proposal on a follower applies once and returns the result
- [ ] Forwarding disabled → `NotLeaderException` with the leader id

### T15 Replicated client sessions (deduplication)
`feat:` · Deps: T14 · Size M

Replicated per-client floor and applied-seq result cache, skip rules before `ApplyAsync`, floor only
rises, `clusterTime` from leader stamps, session expiry after `ClientSessionTimeout`, session state in
the snapshot format (stub until T18).

- [ ] Duplicated and reordered `ForwardProposal` apply once (simulation invariant "no id applied twice")
- [ ] Every node expires the same sessions at the same log index (test)

### T16 Proposal settlement and retry-safe ProposalId
`feat:` · Deps: T15 · Size M

Fresh client id per process start, increasing seq, `ackedUpTo` advanced past settled seqs,
`ProposalRetryWindow`, timeout/cancel → `ProposalOutcomeUnknownException`, `ProposeAsync(command, id)`.
Startup fails unless `ProposalRetryWindow < ClientSessionTimeout`.

- [ ] Retry within the window returns the cached result without re-applying
- [ ] Abandoned proposal committing later is skipped (simulation invariant "none skipped wrongly")

### T17 ReadBarrierAsync using ReadIndex
`feat:` · Deps: T13 · Size S · Parallel with T14–T16

`ReadIndex` / `ReadIndexResult`; leader answers only after committing in its term; quorum heartbeat
round; caller waits for applied index.

- [ ] A deposed leader cannot complete a read barrier (test)
- [ ] Simulation checks linearizable reads after the barrier

### T18 Snapshots, compaction and InstallSnapshot
`feat:` · Deps: T15 · Size M

Size/count thresholds trigger `CreateSnapshotAsync` on the applier; compaction; chunked
`InstallSnapshot` with `SnapshotChunkBytes`; restore including sessions and configuration.

- [ ] A follower far behind catches up by snapshot (simulation scenario)
- [ ] Chunks never exceed `SnapshotChunkBytes`

### T19 Leadership transfer
`feat:` · Deps: T13 · Size S · Parallel with T14–T18

`TimeoutNow`, transfer to the most up-to-date voter, proposals paused during transfer, timeout
fallback. Used later by graceful leave.

- [ ] Transfer completes within one election timeout in a healthy cluster (test)

### T20 File storage
`feat:` · Deps: T07, T11 · Size M · Track C

Append-only segment files, metadata file, snapshot files, `fsync` on term/vote change and before
acknowledging, `FlushMode`, recovery that truncates a torn tail.

- [ ] Passes the storage contract tests from T07
- [ ] Corrupt or torn last record is truncated on open (test)
- [ ] Simulation runs crash/restart with FileStorage in temp dirs

Files: `src/RaftMq.Core/Storage/File/*`, tests

---

## Phase 4: Discovery and membership

### T21 Discovery announcements and heartbeats
`feat:` · Deps: T13 · Size M

`Announce` and `Heartbeat` on the control channel every `DiscoveryHeartbeatInterval`, discovered-node
table with last-seen and metadata, passive observer mode (receives, never announces) for the dashboard.

- [ ] Observer sees every node and is never counted as one (test)

### T22 Single-server membership changes and learners
`feat:` · Deps: T18 · Size M

Configuration entries take effect on append; one change at a time; no-op in the new term first;
learners replicate but do not vote; Manual mode `AddMemberAsync` (learner then promote) and
`RemoveMemberAsync`; `MembershipChanged` event.

- [ ] A second change is refused until the first commits (test)
- [ ] Simulation adds and removes members under faults with all invariants holding

### T23 Tombstones and wipe on removal
`feat:` · Deps: T22 · Size M

Replicated tombstone set; leader never re-adds; `Removed` sent once removal commits and to any later
message from a tombstoned id; on `Removed` the node wipes storage, takes a new NodeId, rediscovers.

- [ ] A removed node that comes back cannot disrupt elections (simulation scenario)
- [ ] A truncated (uncommitted) removal never makes a node wipe (test)

### T24 Automatic join and promotion
`feat:` · Deps: T21, T23 · Size S

Leader adds unknown, non-tombstoned announcers as learners; promotes after match index is within
`PromotionLag` for one election timeout. `AutoMembership` switch.

- [ ] 4th and 5th nodes become voters without configuration (simulation)

### T25 Stale demotion and removal above MinVoters
`feat:` · Deps: T24 · Size S

Last-seen per member (reset to election time on a new leader); silent voter → learner, silent learner
→ removed after `StaleNodeTimeout`; never below `MinVoters`; `Degraded` status.

- [ ] Slow broker outage never shrinks the cluster below `MinVoters` (simulation)

### T26 ExpectInitialMembers bootstrap handshake
`feat:` · Deps: T21, T23 · Size M · Highest-risk task

Proposed sets in heartbeats, `BootstrapLock` persisted and repeated, prefer-locked-sets tie break,
commit on all locks or a leader of matching incarnation, `BootstrapTimeout` abandons the identity,
incarnation hash in every envelope and drop on mismatch, join an existing leader instead of
bootstrapping. Removes the static-configuration hook from non-test code.

- [ ] Concurrent starts of n, n+1 and 2n nodes under loss and crashes: no two committed sets share a node, and they eventually commit (simulation)
- [ ] FileStorage node with a persisted configuration skips bootstrap

### T27 Split bootstrap detection and Dissolve
`feat:` · Deps: T26 · Size M

Leaders broadcast incarnation; `Dissolve` entry; decision at its log position (no application command
applied → wipe and rejoin; else `SplitBootstrap` record and `Unhealthy`); never re-dissolve for a
recorded incarnation; orphan rule for members that missed the committed `Dissolve`.

- [ ] Every disjoint split is detected and reported (simulation)
- [ ] Rejected `Dissolve` then partitioned member never gives up its identity (spec scenario)

### T28 Graceful leave
`feat:` · Deps: T19, T24 · Size S

`LeaveAsync`: broadcast `Leave`, transfer leadership if leader, wait for `Removed` up to `LeaveTimeout`.

- [ ] Leaving leader hands over and is removed; cluster keeps serving (simulation)

---

## Phase 5: Hosting and observability

### T29 DI registration, options validation and hosted service
`feat:` · Deps: T28, T20 · Size M

`AddRaftMq`, `UseInMemoryTransport`, `UseInMemoryStorage`, `UseFileStorage`, `UseStateMachine<T>`;
options validation (batch and chunk limits ≤ `MaxMessageSize`, `StaleNodeTimeout` ≫ election timeout,
retry window < session timeout); `IHostedService` running `LeaveAsync` on shutdown. Creates
`tests/RaftMq.IntegrationTests` (added to `RaftMq.CI.slnf`) with hosted-node tests: both bootstrap
modes, auto-join, graceful leave, stale removal, leader transfer, snapshot install.

- [ ] The spec's API sketch compiles as written (with InMemory transport)
- [ ] Invalid options fail at startup with a clear message
- [ ] Integration tests pass on all three OSes

### T30 Logging, metrics, tracing and health check
`feat:` · Deps: T29 · Size M

`ILogger` categories, `Meter("RaftMq")` instruments from the spec, `ActivitySource("RaftMq")` for
propose → commit → apply, `AddRaftMqHealthCheck()` (Healthy / Degraded / Unhealthy).

- [ ] Metrics and activities asserted with `MetricCollector` / `ActivityListener` in tests
- [ ] Health check reports Degraded below `MinVoters` and Unhealthy on `SplitBootstrap`

---

## Track B: RabbitMQ plugin

### T31 RabbitMQ transport
`feat:` · Deps: T05 · Size M · Needs owner OK for the CI change (approved in D-4)

Topology from the spec (exclusive auto-delete inbox with `x-message-ttl`, direct `rpc` and fanout
`control` exchanges), one connection with publish and consume channels, no confirms, auto-ack,
`MaxMessageSize`, `UseRabbitMq(...)`. Creates `tests/RaftMq.Transport.RabbitMQ.Tests` running the
conformance suite; it stays out of `RaftMq.CI.slnf` and gets a Linux-only CI step with a
`services: rabbitmq` container. CONTRIBUTING.md updated (D-4).

- [ ] Conformance suite passes against RabbitMQ in CI on Linux
- [ ] Second process with the same NodeId fails `StartAsync`

### T32 RabbitMQ reconnect with backoff
`feat:` · Deps: T31 · Size S

Automatic reconnect with backoff, topology re-declare, `State` / `StateChanged`, dropped-message metric
on back-pressure.

- [ ] Conformance "reconnect" test passes after forcing a connection close via the management API

---

## Phase 6: Sample, E2E and benchmarks

### T33 Sample node with control endpoint
`feat:` · Deps: T30, T32 · Size M

`samples/docker-compose.yml` (`rabbitmq:4-management`), `RaftMq.Samples.Node` with
`KeyValueStateMachine`, in-memory storage (file storage flag), HTTP endpoints: status, propose, leave,
pause/resume network.

- [ ] Three nodes started by hand form a cluster on the compose RabbitMQ (manual check, written in the PR)

### T34 Dashboard process manager
`feat:` · Deps: T33 · Size M

`RaftMq.Samples.Dashboard` (Blazor interactive server): start cluster (3 nodes), spawn, graceful stop,
kill, pause/resume per node; child processes cleaned up on exit.

- [ ] Process manager unit-tested with a fake process launcher
- [ ] No orphan node processes after the dashboard stops (manual check)

### T35 Live cluster view
`feat:` · Deps: T34 · Size M

Passive observer on the control channel plus status polling; SignalR updates; node table, membership
timeline, event log, key/value form, link to the RabbitMQ management UI.

- [ ] Killing the leader shows the new election live (manual check with a short recording in the PR)

### T36 RabbitMQ end-to-end tests
`test:` · Deps: T33 · Size M · Local only

Testcontainers RabbitMQ, 3–5 sample node processes: forms within 5 s, leader kill → new leader,
broker restart recovers, nodes added and removed under load with no acknowledged write lost, two
clusters on one vhost don't interfere. `[Trait("Category", "E2E")]`.

- [ ] Covers spec Success Criteria 1–4 (run locally, results in the PR)

### T37 Failover timing and throughput benchmark
`test:` · Deps: T36 · Size S

Median failover over 20 runs; proposals/s and p99 commit latency on 3 nodes; results in
`docs/benchmarks.md`.

- [ ] Median failover ≤ 3 s, or a spec change proposing tuned timings (ask first)

---

## Phase 7: Packaging, docs and release

### T38 Package metadata and content checks
`chore:` · Deps: T01 · Size S

Package icon, per-package README and description, CI step that inspects the nupkg (README, icon,
license, symbols, SourceLink, both TFMs).

- [ ] `dotnet pack` output passes the content check in CI

### T39 User docs
`docs:` · Deps: T29, T31 · Size M

`docs/getting-started.md` (copy-paste verified), `docs/configuration.md`, `docs/plugin-authoring.md`
(contract rules and conformance suite), `docs/protocol.md`, security notes (impersonation by anyone who
can publish). README updated.

- [ ] Getting started runs as written against the compose RabbitMQ

### T40 Nightly simulation and mutation testing
`ci:` · Deps: T13 · Size S · Needs owner OK (CI change)

Scheduled workflow: 10,000 random simulation seeds, failing seeds reported as an issue or artifact;
Stryker on `RaftMq.Core` on demand; coverage summary on PRs (85 % target, not a gate).

- [ ] Workflow runs green on `workflow_dispatch`

---

## Checkpoint 6: V1 release

- [ ] Success Criteria 1–4: T36 results
- [ ] Criterion 2 and 6: T37 results
- [ ] Criterion 5: nightly 10,000 seeds green, regression seeds committed
- [ ] Criterion 7: release-please PR merged by the owner, packages on nuget.org, getting started verified
- [ ] Criterion 8: T35 recording
- [ ] Criterion 9: CI green on Linux, Windows and macOS
