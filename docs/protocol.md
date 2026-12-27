# Wire protocol

This page describes what raft-mq nodes say to each other: the envelope every message travels in,
how it is encoded, every message type, and the exchanges they take part in. Read it to debug a
cluster from the broker's management UI, to understand what a node logs, or to review the design.
You do not need it to use raft-mq or to [write a transport plugin](plugin-authoring.md): plugins
move payloads without looking inside.

This is protocol version **1.0**. The [V1 specification](../spec/SPEC.md) is the design reference,
and the types in the `RaftMq.Messages` namespace are the source of truth for field names.

## Channels

A transport gives every node two ways to send:

| Channel | Transport call | Carries |
| --- | --- | --- |
| Point-to-point | `SendAsync(recipient, payload)` | Raft messages and their answers, and `Removed` |
| Broadcast | `BroadcastAsync(payload)` | Discovery and control: `Announce`, `Heartbeat`, `Leave` and `BootstrapLock` |

A broadcast reaches every node of the cluster, the sender included; a node ignores its own
messages. Over RabbitMQ, point-to-point messages go through the direct exchange
`raftmq.{cluster}.rpc` and broadcasts through the fanout exchange `raftmq.{cluster}.control`, and
both land in the node's inbox queue `raftmq.{cluster}.node.{nodeId}` (see
[Concepts](concepts.md#the-broker-as-transport)).

The protocol assumes nothing about delivery. A message may be lost, duplicated, delayed or
reordered, and every exchange below is built to survive that: senders repeat what matters, and
receivers discard what is stale by its term, index or request id.

## The envelope

Every payload is one envelope:

| Field | JSON | Meaning |
| --- | --- | --- |
| `v` | string | Protocol version, `major.minor`, such as `"1.0"`. |
| `cluster` | string | Cluster name. |
| `from` | string | Sender's node id. |
| `to` | string | Recipient's node id. Left out for a broadcast. |
| `type` | string | Message type, such as `"AppendEntries"`. Selects the shape of `body`. |
| `term` | number | Sender's current Raft term. |
| `incarnation` | string | Id of the cluster instance the sender belongs to; empty while the sender is still discovering. |
| `body` | object | The type's fields, described [below](#message-reference). |

A heartbeat from a leader, as it appears in the broker:

```json
{
  "v": "1.0",
  "cluster": "orders",
  "from": "0c1f4a9e2b7d4e6f8a1b2c3d4e5f6071",
  "to": "5a7c9e1f3b5d4f60a2b4c6d8e0f21324",
  "type": "AppendEntries",
  "term": 7,
  "incarnation": "b4cc2ab96c6052dcd107476f780d59d1",
  "body": {
    "prevLogIndex": 41,
    "prevLogTerm": 6,
    "leaderCommit": 41,
    "entries": [],
    "readRound": 3
  }
}
```

On the wire the JSON has no whitespace. The examples on this page are indented for reading.

### Encoding

V1 encodes envelopes as UTF-8 JSON (`JsonMessageSerializer`), so messages stay readable in a
broker's management UI. Every node of a cluster must use the same encoding; V1 has no other.

- **Node ids** are 32 lowercase hex digits. The all-zero id is invalid.
- **Field names** in bodies are camelCase.
- **Enums** are member names, such as `"Command"` or `"Applied"`. Numbers are rejected.
- **Bytes** (commands, results, snapshot chunks, entry payloads) are base64 strings.
- **Times** are ISO 8601 with an offset, such as `"2026-12-11T09:30:00+00:00"`.
- **Sets of node ids** are arrays sorted in the ids' text order.
- **Ids of requests and clients** are GUIDs in the `8-4-4-4-12` form.

Reading is strict: every field must be present exactly once with the right JSON type, duplicate
keys and enum values that are not defined are errors, nesting deeper than 16 levels is refused, and
nothing may follow the envelope. Unknown fields are ignored. A payload that fails any of this is
dropped as malformed.

### Versions

The `v` field is checked before anything else, and a node drops every message whose version is not
its own, logging a warning once per sender. All nodes of a cluster must run the same major and minor
version of raft-mq, and V1 has no rolling upgrades.

A receiver reads `v`, `cluster` and `from` without parsing the rest, so it can report a node of
another version even if that version's bodies look different. Any future version keeps these three
fields as top-level strings.

### Incarnation

The incarnation names one cluster instance. It is the first 16 bytes of the SHA-256 hash of the
first configuration's voters (their ids in text order, joined by commas), written as 32 lowercase
hex digits. A node takes it when it forms or joins a cluster, and it never changes after that, even
as members come and go.

Raft messages carry it so that two clusters of the same name, formed apart from each other (see
[Split bootstrap](membership.md#split-bootstrap)), cannot mix their logs: a node drops every Raft
message whose incarnation differs from its own. Discovery messages are read whatever their
incarnation, because that is how nodes find a cluster to join and how split clusters notice each
other.

## How a node reads a message

A node runs each received payload through these steps, in order, and stops at the first that
drops it:

1. Read the header (`v`, `cluster`, `from`). Unreadable: drop as `malformed`.
2. Another protocol version: drop as `version_mismatch`.
3. Another cluster name: drop as `foreign_cluster`. The broker topology already keeps clusters
   apart; this check is a second line of defense.
4. Read the whole envelope. Invalid: drop as `malformed`.
5. Sent by this node, or addressed to another node: ignore.
6. Discovery and control messages (`Announce`, `Heartbeat`, `BootstrapLock`, `Leave`) are handled
   only as broadcasts, whatever their incarnation.
7. Raft messages: drop as `discovering` while the node has no incarnation yet, and as
   `other_incarnation` when the sender's differs from the node's own.
8. Queue the message for the node's loop. If 4,096 messages are already waiting, drop it as
   `queue_full`. Discovery and control messages that the loop must act on count too.

Steps 1 to 3 warn once per sender and reason (at most 10 warnings a minute) and log repeats at
debug level. Every drop is counted in the `raftmq.messages.dropped` metric with its reason (see
[Observability](observability.md#metrics)).

Within the loop, the usual Raft rules apply: a message with a higher term (other than a PreVote
request) makes the node adopt that term and step down, and a request with a lower term is answered
with the node's own term, which tells the sender it is stale.

## Message reference

The body shapes follow the Raft paper (Ongaro and Ousterhout, 2014) and Ongaro's dissertation where
those define them, with a few additions. In every body, the envelope's `from` and `term` are the
sender and its term, so they are not repeated.

### RequestVote

A candidate asks for a vote, or a pre-candidate asks whether it would get one (PreVote, dissertation
§9.6).

| Field | Type | Meaning |
| --- | --- | --- |
| `lastLogIndex` | number | Index of the candidate's last log entry, or 0. |
| `lastLogTerm` | number | Term of that entry, or 0. |
| `preVote` | boolean | A PreVote: the envelope's term is the term the candidate would move to, and the receiver changes neither its term nor its vote. |
| `leadershipTransfer` | boolean | The election follows a `TimeoutNow` (a leadership transfer). |

A voter grants a real vote when the candidate's log is at least as up to date as its own and it has
not voted for someone else in that term. It grants a PreVote on the same log condition, and only if
it has not heard from a leader within the shortest election timeout itself, so a node that rejoins
after a partition cannot disturb a healthy leader. V1 voters treat `leadershipTransfer` like any
other real vote, because they keep no leader lease for real votes; the flag marks the election for
diagnostics. Votes count only from voters of the candidate's configuration.

### RequestVoteResult

| Field | Type | Meaning |
| --- | --- | --- |
| `voteGranted` | boolean | Whether the vote was granted. |
| `preVote` | boolean | Whether this answers a PreVote. |

The envelope's term is the voter's term. A granted vote is sent only after the voter has stored it
durably.

### AppendEntries

The leader replicates log entries, or with no entries sends a heartbeat, every `HeartbeatInterval`
(150 ms by default).

| Field | Type | Meaning |
| --- | --- | --- |
| `prevLogIndex` | number | Index of the entry just before `entries`, or 0. |
| `prevLogTerm` | number | Term of that entry, or 0. |
| `entries` | array | [Log entries](#log-entries) to append, in index order. Empty for a heartbeat. |
| `leaderCommit` | number | The leader's commit index. |
| `readRound` | number | The leader's current read round, echoed in the answer and used to confirm leadership for reads. 0 before the first read. |

A batch holds at most `MaxBatchBytes` (256 KiB by default) of entries. The leader keeps up to 8
batches in flight per follower, and resends from the follower's match index when a batch goes
unanswered for a whole heartbeat round.

### AppendEntriesResult

| Field | Type | Meaning |
| --- | --- | --- |
| `success` | boolean | The receiver's log matched at `prevLogIndex` and the entries were appended. |
| `matchIndex` | number | On success, the last index the receiver's log holds from this request. The leader trusts it rather than its own bookkeeping, since answers may come reordered or twice. |
| `conflictIndex` | number | On failure, where the leader should retry: the first index of the conflicting term, or the receiver's last index + 1 if its log is too short. |
| `conflictTerm` | number | On failure, the term of the conflicting entry, or 0 if the log is too short. |
| `readRound` | number | The `readRound` of the request this answers. |

A successful answer is sent only after the appended entries are stored durably.

### InstallSnapshot

The leader sends a snapshot, one chunk at a time, to a member that needs entries the leader has
already compacted away.

| Field | Type | Meaning |
| --- | --- | --- |
| `lastIncludedIndex` | number | Last log index the snapshot covers. |
| `lastIncludedTerm` | number | Term of that entry. |
| `configuration` | object | The cluster configuration as of that entry: `{"voters": [...], "learners": [...], "tombstones": [...]}`. |
| `offset` | number | Byte offset of this chunk in the snapshot. |
| `data` | string | The chunk, base64, at most `SnapshotChunkBytes` (256 KiB by default) before encoding. |
| `done` | boolean | Whether this is the last chunk. |

The leader sends one chunk at a time and waits for its answer, and resends a chunk that has gone
unanswered for a whole heartbeat round. The receiver assembles chunks from one leader, term and
snapshot only, and starts over when any of them changes.

The snapshot bytes are the engine's format: the 4 ASCII bytes `RMQS`, a format version, the
replicated client sessions and split-bootstrap state, then the bytes your
`IStateMachine.CreateSnapshotAsync` wrote.

### InstallSnapshotResult

| Field | Type | Meaning |
| --- | --- | --- |
| `lastIncludedIndex` | number | The snapshot the answer is about. |
| `nextOffset` | number | The offset the receiver expects next. The leader continues, or resends, from there. |
| `done` | boolean | The receiver has stored and installed the whole snapshot. |

The answer to the last chunk is sent only after the snapshot is stored.

### TimeoutNow

The body is empty (`{}`). The leader hands over leadership, for example before it leaves: it picks
the voter with the highest match index, brings its log up to date, and sends `TimeoutNow`. The
target starts an election at once, without a PreVote, with `leadershipTransfer` set. The leader
repeats it every heartbeat and gives up after the shortest election timeout. The leader skips
voters it heard `Leave`, and a node that is leaving ignores `TimeoutNow`.

### ReadIndex

A follower or learner asks the leader for a read index, for `ReadBarrierAsync`.

| Field | Type | Meaning |
| --- | --- | --- |
| `requestId` | string | A GUID that matches the answer to the request. |

The asker repeats the request if no answer comes within the longest election timeout.

### ReadIndexResult

| Field | Type | Meaning |
| --- | --- | --- |
| `requestId` | string | The request this answers. |
| `success` | boolean | The sender is still the leader and confirmed it with a majority of voters. |
| `commitIndex` | number | On success, the commit index to wait for: the asker's read completes once it has applied up to it. |

The leader answers only after it has committed an entry of its own term and a majority of voters
has echoed a read round that started after the request arrived.

### ForwardProposal

A follower forwards a `ProposeAsync` call to the leader.

| Field | Type | Meaning |
| --- | --- | --- |
| `proposalId` | object | `{"clientId": "<guid>", "sequence": n}`. The client id is chosen at random when the node starts, and the sequence counts up from 1. |
| `ackedUpTo` | number | The client's floor: the highest sequence at or below which every proposal is settled. |
| `command` | string | The application's command, base64. |

The id and floor make proposals apply exactly once, however often they are delivered or retried
(see [Exactly-once retries](concepts.md#exactly-once-retries)). In the log, they travel in a 32-byte
header in front of the command.

### ForwardProposalResult

| Field | Type | Meaning |
| --- | --- | --- |
| `proposalId` | object | The proposal this answers. |
| `status` | string | `Applied`, `Failed`, `NotLeader` or `Rejected`. |
| `result` | string | Base64. With `Applied`, what the leader's state machine returned. With `Failed`, the UTF-8 text of the exception's full type name, a line feed, and its message. Otherwise empty. |
| `leaderId` | string or null | With `NotLeader`, the leader the sender knows of, if any. |

The leader answers once its own state machine has applied the entry. `Failed` makes the follower's
call throw `RemoteApplyException`, `NotLeader` throws `NotLeaderException`, and `Rejected` (the
leader is leaving, cannot take the command, or lost its entry) throws
`ProposalOutcomeUnknownException`. A follower that gets no answer within twice the longest election
timeout also throws `ProposalOutcomeUnknownException`.

### Announce

Broadcast once when a node starts, and again after it hears a node it did not know (at most once
per discovery heartbeat).

| Field | Type | Meaning |
| --- | --- | --- |
| `libraryVersion` | string | The raft-mq version the node runs, for diagnostics. At most 256 characters. |
| `startedAt` | string | When the node started. |
| `metadata` | object | Your `Metadata` key/values, such as host or zone. At most 64 entries and 8,192 characters. |
| `proposedSet` | array | While bootstrapping with `ExpectInitialMembers(n)`, the node's proposed initial set; otherwise empty. |

An `Announce` over the metadata or version limits is ignored.

### Heartbeat

Broadcast every `DiscoveryHeartbeatInterval` (1 second by default) by every node, whether or not
it is a member.

| Field | Type | Meaning |
| --- | --- | --- |
| `isLeader` | boolean | The sender leads its incarnation. |
| `proposedSet` | array | While bootstrapping, the node's proposed initial set; otherwise empty. |
| `lockedSet` | array | The bootstrap set the node has locked, repeated in every heartbeat for good; empty if it never locked one. |
| `incarnationSet` | array | The first configuration's voters, whose hash is the sender's incarnation; empty while discovering. |

Like Raft messages, discovery messages reveal the sender's term, so a node sends them only once
that term is stored.

### Leave

The body is empty. A node that is leaving broadcasts `Leave` and repeats it with every discovery
heartbeat until it is removed, so a lost message or a change of leader does not stall it.

### BootstrapLock

| Field | Type | Meaning |
| --- | --- | --- |
| `set` | array | The initial set the sender has locked. |

Broadcast once, after the lock is stored. Since a single message may be lost, the set is also
repeated as `lockedSet` in every heartbeat.

### Removed

The body is empty. Sent point-to-point to a node whose removal has committed: the node wipes its
storage and stops. Every node also answers any Raft message from a removed id with `Removed`, and
the leader answers a removed id's discovery heartbeats the same way, so a removed node that missed
the first one learns of its removal.

## Log entries

`AppendEntries` carries log entries as objects:

| Field | Type | Meaning |
| --- | --- | --- |
| `index` | number | Position in the log, from 1. |
| `term` | number | The leader term in which the entry was appended. |
| `kind` | string | What the entry holds: see below. |
| `timestamp` | string | The leader's clock when it appended the entry, never earlier than the entry before it. Expires client sessions; see [Exactly-once retries](concepts.md#exactly-once-retries). |
| `payload` | string | The entry's content, base64. |

| Kind | Payload |
| --- | --- |
| `Command` | A 32-byte header (the proposal's client id, sequence and floor, little-endian), then your command. Your state machine gets the command alone. |
| `Configuration` | A new configuration (voters, learners and tombstoned ids), in a compact binary form. Takes effect on each node as soon as that node appends it. |
| `NoOp` | Empty. A new leader appends one to commit the entries of earlier terms. |
| `Session` | Client session housekeeping for exactly-once apply. |
| `Dissolve` | A split-bootstrap decision naming the other incarnation; see [Split bootstrap](#split-bootstrap). |

Entry payloads other than commands are internal to the engine and versioned with the protocol.

## Exchanges

The sections below show how the messages fit together. [Membership](membership.md) explains the same
processes from the application's side.

### Discovery

Every node broadcasts an `Announce` when it starts and a `Heartbeat` every second after that. Each
node keeps a table of the nodes it hears (`IRaftNode.DiscoveredNodes`), members or not, and
forgets the one heard longest ago once the table holds 1,024. A node that hears an unknown node
announces itself again with its next heartbeat, so nodes that started later, or missed an
`Announce`, still learn each other's metadata. The table ignores messages over its size limits (see
[Security](concepts.md#security)).

### Bootstrap

With `ExpectInitialMembers(n)`, nodes that are still discovering form the first configuration in a
two-phase handshake:

```text
A, B, C discovering
  Heartbeat{proposedSet: [A,B,C]}    every node proposes the n lowest ids it hears
  BootstrapLock{set: [A,B,C]}        a node locks once every other member proposes the same set
  Heartbeat{lockedSet: [A,B,C]}      ...and repeats its lock in every heartbeat
commit                               a node commits once every member has locked the set
  incarnation = hash(A,B,C); Raft messages flow; an election follows
```

A node does not lock within one and a half discovery intervals of its start, nor while it hears
a `Heartbeat` from a member of an existing incarnation (any role, with an `incarnationSet` that
hashes to the sender's incarnation) within the peer expiry, unless it first heard one more than
`BootstrapTimeout` ago. This only delays a lock: it keeps new nodes from forming a rival cluster
while an existing one elects a leader, and needs no extra message field.

A node locks at most one set, ever. If it has not committed within `BootstrapTimeout` of locking,
it gives up its node id, wipes its storage and stops, and the host starts a new node. With
`Single`, a node forms a one-node cluster at once, without messages.

### Joining

A node that is not part of a bootstrap set waits until it hears a leader's `Heartbeat`. It stores
that leader's `incarnationSet` as its starting configuration and takes the leader's incarnation, so
it accepts the cluster's Raft messages from then on. The leader, on hearing a new node's
`Announce` or `Heartbeat`, appends a configuration entry that adds it as a learner, replicates the
log (or a snapshot) to it, and promotes it to voter once it has kept up for a full election timeout.

### Elections

```text
follower times out      ──► RequestVote{preVote: true}, term + 1 (own term unchanged)
majority would vote     ──► term + 1, RequestVote{preVote: false}
majority votes          ──► leader: AppendEntries heartbeats, then a NoOp entry
```

A leader that has not heard from a majority of voters within the shortest election timeout steps
down (CheckQuorum).

### Leaving

```text
leaving node   Leave (broadcast, repeated every discovery heartbeat)
leader         Configuration entry without the node, tombstoning its id
leader         Removed ──► leaving node, once that entry commits
leaving node   wipes its storage and stops
```

A leaving leader first hands over leadership with `TimeoutNow`. A node that is not removed within
`LeaveTimeout` gives up leaving and stays a member.

### Stale members

The leader notes when it last heard from each member, through discovery heartbeats or any Raft
answer. A voter silent for `StaleNodeTimeout` is demoted to learner, and a learner silent for that
long again is removed, one configuration entry at a time, never below `MinVoters`. A removed id is
tombstoned for good and answered with `Removed` whenever it speaks.

### Split bootstrap

Leaders send `isLeader` and their `incarnationSet` in every heartbeat, so two clusters of the same
name notice each other. The one whose set sorts last gives way: its leader holds new proposals and
appends a `Dissolve` entry naming the other incarnation. If no application command was applied
before that entry, every member that applies it gives up its identity and the host starts a new
node, which joins the other cluster. Otherwise the clusters keep running apart, and every node
reports `SplitBootstrap` for an operator to resolve.

## Message size

The largest messages are `AppendEntries` batches and `InstallSnapshot` chunks. When a node starts,
it checks that a full batch, and a full chunk once base64-encoded, each fit the transport's
`MaxMessageSize` with 4 KiB for the envelope and room for the cluster name. With the default 256 KiB
batches and chunks, a message is at most about 350 KiB. A single command larger than
`MaxBatchBytes` cannot be replicated, so `ProposeAsync` refuses it.

Control messages are small: a few hundred bytes, plus metadata in `Announce`.

## Security

Messages are neither signed nor encrypted by raft-mq in V1. Any client that can publish to a
cluster's exchanges can forge messages from any node id, so protect the broker with TLS,
credentials and permissions; see [Security](concepts.md#security).
