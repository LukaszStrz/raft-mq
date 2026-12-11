# raft-mq samples

## RabbitMQ

```sh
docker compose -f samples/docker-compose.yml up -d
```

This starts `rabbitmq:4-management`: AMQP on `localhost:5672` and the management UI on
<http://localhost:15672> (user and password `guest`).

## Dashboard

`RaftMq.Samples.Dashboard` is a Blazor web app that starts and stops sample nodes for you, each as a
child process. With RabbitMQ running:

```sh
dotnet run --project samples/RaftMq.Samples.Dashboard
```

and open <http://localhost:5100>. **Start cluster** spawns the three nodes that form a cluster,
**Spawn node** adds one more, which joins the running cluster. Each node has buttons for a graceful
**Stop** (it leaves the cluster, then exits), **Kill** (a hard crash) and **Pause network** /
**Resume network** (the node's chaos switch). Each row also keeps the node's last 200 output lines.

Nodes never outlive the dashboard: it kills them when it stops, and each node watches the dashboard's
process (`--parent-pid`) and stops on its own if the dashboard crashes.

### Live cluster view

The dashboard watches the cluster as a **passive observer**: it listens to the nodes' discovery
heartbeats on the cluster's control channel but never sends anything, so no node sees it or counts it
as a member. Once a second (and at once when a node process changes) it also polls every node's
`GET /status` and `GET /kv`. The page updates live over Blazor's SignalR connection and shows:

- **Node table**: role, term, leader, commit / applied index, when the node was last heard, and its
  membership: `learner`, `voter`, `stale` (a voter not heard for 3 s: killed, paused or cut off) or
  `not a member`. Nodes started outside the dashboard, such as in a terminal, show up too (as
  `external`), if they announce a control endpoint on `127.0.0.1`.
- **Event log**: elections, joins, promotions, demotions and removals, nodes going silent and coming
  back, and the node processes starting, leaving, exiting, being killed or having their network paused.
- **Membership timeline**: each configuration the cluster had, with the change that led to it.
- **Key/value**: set or delete a key through any node (a follower forwards it to the leader), and see
  the value on every node once it has applied it.
- A link to the RabbitMQ management UI, to see the queues and exchanges the cluster created.

![Killing the leader: the dashboard shows it go silent and the other two nodes elect a new leader](../docs/images/dashboard-leader-kill.gif)

| Option | Default | Meaning |
|---|---|---|
| `--cluster <name>` | `demo` | Cluster name passed to every node. |
| `--rabbitmq <uri>` | the node's default | Broker connection string passed to every node. |
| `--node-assembly <path>` | `RaftMq.Samples.Node.dll` next to the dashboard | The node to start, as `dotnet <path> ...`. |
| `--stop-timeout <seconds>` | `30` | How long a graceful stop waits for a node to exit after it has left before killing it. |
| `--poll-interval <seconds>` | `1` | How often the live view polls every node's status. |
| `--rabbitmq-management <url>` | `http://<broker host>:15672` | The RabbitMQ management UI the dashboard links to. |
| `--urls <url>` | `http://localhost:5100` with `dotnet run` | Where the dashboard listens. |

## Sample node

`RaftMq.Samples.Node` runs one Raft node with `KeyValueStateMachine` over RabbitMQ, and a small HTTP
control endpoint on `127.0.0.1`. Start three of them, each in its own terminal, and they form a
cluster on their own: no peer list is needed.

```sh
dotnet run --project samples/RaftMq.Samples.Node -- --port 5101
dotnet run --project samples/RaftMq.Samples.Node -- --port 5102
dotnet run --project samples/RaftMq.Samples.Node -- --port 5103
```

A fourth or fifth node started the same way later joins the running cluster and becomes a voter.

### Options

| Option | Default | Meaning |
|---|---|---|
| `--cluster <name>` | `demo` | Cluster name. Nodes with other names on the same broker never see each other. |
| `--port <port>` | `0` (a free port) | Control endpoint port on `127.0.0.1`. The node logs `Control endpoint: <url>` once it listens. |
| `--rabbitmq <uri>` | `amqp://guest:guest@localhost:5672` | Broker connection string. |
| `--bootstrap <n>` or `single` | `3` | `ExpectInitialMembers(n)`, or `Single` for a one-node cluster. |
| `--node-id <id>` | new id | The node's id (32 hex characters). |
| `--storage <dir>` | none (in memory) | File storage in `<dir>`. The node keeps its id in `<dir>/node-id`, so it restarts as the same member. |
| `--leave-on-shutdown <bool>` | `true` in memory, `false` with `--storage` | Whether Ctrl+C or SIGTERM leaves the cluster before the node stops. A node with file storage stays a member by default, so it can restart with its state. |
| `--parent-pid <pid>` | none | Stop the node when that process exits. The dashboard passes its own id, so no node outlives it. |

### Control endpoint

The endpoint has no authentication and listens on `127.0.0.1` only. It is meant for the dashboard
and for trying things with `curl`.

| Request | What it does |
|---|---|
| `GET /status` | Node id, role, term, leader, voters, learners, log/commit/applied index, degraded state, network pause state. |
| `GET /kv` | All keys and values this node has applied. Add `?consistent=true` for a linearizable read (`ReadBarrierAsync`). |
| `GET /kv/{key}` | One value as text, or 404. Takes `?consistent=true` too. |
| `PUT /kv/{key}` | Sets the key to the request body (text, at most 64 KiB) through Raft; works on any node, followers forward to the leader. Returns the previous value. |
| `DELETE /kv/{key}` | Deletes the key through Raft. Returns the previous value. |
| `POST /leave` | Leaves the cluster gracefully, then stops the process. |
| `POST /network/pause` | Chaos switch: drops every message in and out, as in a network partition. The process keeps running. |
| `POST /network/resume` | Lets messages through again. |

Failures come back as problem details: 503 with `leaderId` when there is no leader to take a
write, 504 when the outcome of a write is unknown, 409 when the node cannot do it now.

```sh
curl -X PUT localhost:5101/kv/color -d blue
curl "localhost:5103/kv?consistent=true"
curl -X POST localhost:5102/network/pause
curl localhost:5101/status
```
