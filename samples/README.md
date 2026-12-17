# raft-mq samples

## Run it with Aspire

The quickest way to try the sample: one command starts RabbitMQ and the dashboard, and shows every
node's logs, metrics and traces in the [Aspire](https://aspire.dev) dashboard. You need Docker (or
Podman) running and the Aspire CLI:

```sh
# Linux and macOS
curl -sSL https://aspire.dev/install.sh | bash
# Windows (PowerShell)
irm https://aspire.dev/install.ps1 | iex
```

Then, from the repository root:

```sh
aspire run
```

`aspire.config.json` at the root points the CLI at `samples/RaftMq.Samples.AppHost`. The CLI prints
a link to the Aspire dashboard. There:

- **Resources** lists `rabbitmq` and `dashboard`. Open the `dashboard` resource's URL for the raft-mq
  dashboard and press **Start cluster**: the nodes find
  RabbitMQ through the connection string Aspire hands the dashboard, with no other setup.
- The `rabbitmq` resource's `management` URL opens the RabbitMQ management UI, as does the
  **RabbitMQ management** link in the raft-mq dashboard. Log in with user `guest` and the password
  Aspire generated: it is the `rabbitmq-password` parameter, under the resource's details.
- **Structured logs**, **Traces** and **Metrics** show the dashboard and every node. The nodes are
  not Aspire resources (the raft-mq dashboard starts them as child processes, so **Kill** and
  **Pause network** keep working), but each reports telemetry as its own service, `node-` and the
  first 8 characters of its id. Writing a key shows the whole path in one trace: the dashboard's
  request, the node's `PUT /kv/{key}` and its `raftmq.propose`. The `RaftMq` meter has each node's
  term, role, log indexes and election count; after you kill the leader, the survivors'
  `raftmq.elections` and `raftmq.node.term` go up.

RabbitMQ is a fresh container on every run, so nothing is left over from the last one. Stop
everything with Ctrl+C.

![A write traced from the raft-mq dashboard through a node's proposal, in the Aspire dashboard](../docs/images/aspire-trace.png)

## Run it in GitHub Codespaces

You can run the same Aspire stack on a private cloud machine instead of your own computer, from any
browser. The repository's dev container (`.devcontainer/devcontainer.json`) brings the .NET SDK, the
Aspire CLI and Docker, so there is nothing to install.

1. On GitHub, switch to the branch you want to try, then **Code** > **Codespaces** > **Create
   codespace on `<branch>`**. To pick a machine size, use **...** > **New with options**. The
   first start takes a few minutes (it builds the container and runs `dotnet restore`); later starts
   of the same codespace are quicker.
2. In the codespace's terminal, from the repository root:

   ```sh
   aspire run
   ```

3. Open the Aspire dashboard link the CLI prints. Codespaces forwards the ports and rewrites the
   links to `https://<codespace>-<port>.app.github.dev` addresses. From there, open the
   `dashboard` resource's URL and press **Start cluster**, as above. If a link doesn't open, find
   its port in the **Ports** tab and open it from there.
4. To try a newer commit of the branch, stop with Ctrl+C, run `git pull`, then `aspire run` again.

**Keep the ports private.** Forwarded ports are private by default: only your GitHub account can
open them. Never switch one to **Public** in the **Ports** tab: the raft-mq dashboard has no login,
and anyone who can reach it can kill nodes and write keys. RabbitMQ's own ports are not reachable
from outside the codespace unless you forward them, so don't.

**Save your quota.** A personal GitHub account includes free Codespaces hours each month (compute is
counted per core, so a 2-core machine uses them twice as fast as the hours on the clock, and a
4-core machine four times as fast), plus storage for stopped codespaces. A codespace stops on its
own after 30 idle minutes by default, but stop it yourself when you're done: **...** > **Stop
codespace** on <https://github.com/codespaces>. Delete codespaces you no longer need from the same
page, since a stopped codespace still uses storage. Without a payment method on file, Codespaces is
blocked once the free quota is used up, so it never costs anything; with one, set a budget for
Codespaces in your billing settings to cap what it can spend. See
[GitHub Codespaces billing](https://docs.github.com/en/billing/concepts/product-billing/github-codespaces)
for the current quota and prices.

The rest of this page runs the same apps by hand, without Aspire.

## RabbitMQ

```sh
docker compose -f samples/docker-compose.yml up -d
```

This starts `rabbitmq:4-management`: AMQP on `localhost:5672` and the management UI on
<http://localhost:15672> (user and password `guest`). Both ports listen on localhost only, so other
machines on your network cannot reach this broker. With the default `guest` account it is for local
trials only, not for shared or production use: see the
[security notes](../docs/concepts.md#security).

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
- **Raft log**: the replicated log one node holds, read from that node itself (`GET /log`), newest
  entry first: index, term, kind (command, configuration, no-op, session, dissolve), what the entry
  does (`set color = blue`, `delete color`, the voters and learners of a configuration) and whether
  the node has it committed and applied. Pick a node to compare what each one holds: a node that was
  paused or cut off shows a shorter log, or entries it has not committed yet, until it catches up.
  Page through older entries or follow the newest; entries compacted into a snapshot are gone and the
  panel says up to where. The page refreshes with every poll.
- A link to the RabbitMQ management UI, to see the queues and exchanges the cluster created.

![Killing the leader: the dashboard shows it go silent and the other two nodes elect a new leader](../docs/images/dashboard-leader-kill.gif)

| Option | Default | Meaning |
|---|---|---|
| `--cluster <name>` | `demo` | Cluster name passed to every node. |
| `--rabbitmq <uri>` | the `rabbitmq` connection string (Aspire), else the node's default | Broker connection string passed to every node. |
| `--node-assembly <path>` | `RaftMq.Samples.Node.dll` next to the dashboard | The node to start, as `dotnet <path> ...`. |
| `--stop-timeout <seconds>` | `30` | How long a graceful stop waits for a node to exit after it has left before killing it. |
| `--poll-interval <seconds>` | `1` | How often the live view polls every node's status. |
| `--rabbitmq-management <url>` | `http://<broker host>:15672` | The RabbitMQ management UI the dashboard links to. |
| `--urls <url>` | `http://localhost:5100` with `dotnet run` | Where the dashboard listens. |
| `--AllowedHosts <hosts>` | `localhost;*.localhost;127.0.0.1;[::1]`, plus `*.app.github.dev` in a codespace | Host names the dashboard answers, separated by `;`; any other `Host` header gets 400. Set it if you open the dashboard under another name; `*` turns the check off. |

The dashboard and the nodes are local demo tools with no login. Don't expose them to other machines
(for example with `--urls http://0.0.0.0:5100`): anyone who can reach them can kill nodes and write keys.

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
| `--AllowedHosts <hosts>` | `127.0.0.1;localhost;[::1]`, plus `*.app.github.dev` in a codespace | Host names the control endpoint answers, separated by `;`; any other `Host` header gets 400. |

### Control endpoint

The endpoint has no authentication and listens on `127.0.0.1` only. It is meant for the dashboard
and for trying things with `curl`. Against web pages that try to reach it from your browser, it
answers only `Host` headers on its allow-list (DNS rebinding), and refuses with 403 any change
(`PUT`, `DELETE`, `POST`) that a browser marks as coming from another site (`Sec-Fetch-Site`, or an
`Origin` that isn't the endpoint's own). `curl` and the dashboard send neither header.

| Request | What it does |
|---|---|
| `GET /status` | Node id, role, term, leader, voters, learners, log/commit/applied index, degraded state, network pause state. |
| `GET /kv` | All keys and values this node has applied. Add `?consistent=true` for a linearizable read (`ReadBarrierAsync`). |
| `GET /kv/{key}` | One value as text, or 404. Takes `?consistent=true` too. |
| `PUT /kv/{key}` | Sets the key to the request body (text, at most 64 KiB) through Raft; works on any node, followers forward to the leader. Returns the previous value. |
| `DELETE /kv/{key}` | Deletes the key through Raft. Returns the previous value. |
| `GET /log` | A page of this node's own Raft log, oldest entry first, with its snapshot, last, commit and applied index. Key/value commands are decoded; keys and values over 256 characters are cut (with the value's size in bytes). `?limit=` entries (default 50, at most 200) from `?from=`, or the newest ones without it. Read-only. |
| `POST /leave` | Leaves the cluster gracefully, then stops the process. |
| `POST /network/pause` | Chaos switch: drops every message in and out, as in a network partition. The process keeps running. |
| `POST /network/resume` | Lets messages through again. |
| `GET /health` | The node's health: `Healthy`, `Degraded` (no leader, or discovering) or `Unhealthy`, from the [raft-mq health check](../docs/observability.md#health-check). `GET /alive` only says the process is up. |

Failures come back as problem details: 503 with `leaderId` when there is no leader to take a
write, 504 when the outcome of a write is unknown, 409 when the node cannot do it now.

```sh
curl -X PUT localhost:5101/kv/color -d blue
curl "localhost:5103/kv?consistent=true"
curl -X POST localhost:5102/network/pause
curl localhost:5101/status
curl "localhost:5101/log?limit=10"
```
