The best way to understand raft-mq is to watch a cluster and break it on purpose. The repository
comes with a **sample node** (a tiny key-value store built on raft-mq) and a **dashboard** web page
that starts, stops, kills and watches nodes for you. This page takes you from nothing to a running
cluster in a few minutes, then suggests experiments.

You don't need to write any code.

## What you need

- A clone of the repository: `git clone https://github.com/LukaszStrz/raft-mq.git`
- The [.NET 11 SDK](https://dotnet.microsoft.com/download).
- **Docker** (or Podman), running, to start RabbitMQ.
- For the quickest path, the [Aspire CLI](https://aspire.dev/get-started/install-cli/):

  ```sh
  # Linux and macOS
  curl -sSL https://aspire.dev/install.sh | bash
  # Windows (PowerShell)
  irm https://aspire.dev/install.ps1 | iex
  ```

## Start everything with one command (Aspire)

[Aspire](https://aspire.dev) is a .NET tool that starts a set of apps and services together and
shows their logs, metrics and traces in one place. From the root of your clone, run:

```sh
aspire run
```

The first run takes a while, because it downloads RabbitMQ and builds the apps. Then the command
prints a link to the **Aspire dashboard**. Open it:

- The **Resources** page lists `rabbitmq` and `dashboard`. Click the URL of the `dashboard` resource:
  that is the **raft-mq dashboard**, where the rest of this page happens.
- Keep the Aspire dashboard open in another tab. Its **Structured logs**, **Traces** and **Metrics**
  pages show what every node is doing (more on that [below](#watch-it-in-the-aspire-dashboard)).

Press Ctrl+C in the terminal to stop everything. RabbitMQ starts fresh on every run.

## Or start it by hand (Docker Compose)

If you'd rather not install Aspire, start RabbitMQ and the dashboard yourself, from the root of your
clone:

```sh
docker compose -f samples/docker-compose.yml up -d
dotnet run --project samples/RaftMq.Samples.Dashboard
```

Then open <http://localhost:5100>. When you're done, stop the dashboard with Ctrl+C (it stops its
nodes too), and RabbitMQ with `docker compose -f samples/docker-compose.yml down`.

## Your first cluster

In the raft-mq dashboard, press **Start cluster**. The dashboard starts three nodes, `node-1`,
`node-2` and `node-3`, each as its own process on your machine.

Within a few seconds you'll see:

- the **Event log** saying the cluster has 3 voters, then that one node was **elected leader in
  term 1**;
- the **node table** showing one `Leader` and two `Follower`s, all in term 1;
- the **Membership timeline** with the first configuration: three voters.

![The raft-mq dashboard with a fresh three-node cluster](https://raw.githubusercontent.com/LukaszStrz/raft-mq/main/wiki/images/dashboard-cluster-up.png)

How to read the node table:

| Column | Meaning |
| --- | --- |
| Role | `Leader`, `Follower`, or a role during an election (`PreCandidate`, `Candidate`), or `Learner` for a node still catching up. |
| Term | The election "chapter" this node is in. It goes up with every election. |
| Leader | Who this node thinks the leader is. |
| Commit / applied | How far the shared log is safe (committed), and how far this node has applied it. |
| Last heard | When the dashboard last heard this node's "hello". |
| Member | `voter`, `learner`, `stale` (a voter that has gone quiet) or `not a member`. |
| Network | `up`, or `paused` when you cut the node off (see below). |

The dashboard is only an **observer**: it listens to the nodes but never takes part, so it can't
change the outcome of anything.

## Experiments

Try these in order. Each one has a "what to look for".

### Write a value

In the **Key/value** box, type `color` and `blue`, keep "through any node" and press **Set**.

**Look for:** the table below the box shows `color = blue` under every node. The write went to the
leader (a follower would have forwarded it), was committed by a majority, and every node applied it.
The **Commit / applied** numbers go up by one on every node.

Now look at the **Raft log** panel. It shows the notebook itself: every entry the cluster agreed
on, newest first. Your write is there as `set color = blue`, next to the leader's first `no-op` entry
and the `config` entries that record who the members are. Each entry says whether the node has it
**committed** (a majority has it, so it is final) and **applied** (the node has acted on it).

### Kill the leader

In the leader's row, press **Kill**. This ends the process instantly, like a crash.

**Look for:**

- The event log says the leader **went silent** and there is **no leader**.
- One or two seconds later: another node is **elected leader in term 2**.
- `color` is still `blue` on the two survivors. Nothing committed was lost.
- The killed node shows as `stale`: it is still a voter on paper, because the cluster won't drop
  below three voters on its own.

![After killing the leader, node-3 is elected in term 2](https://raw.githubusercontent.com/LukaszStrz/raft-mq/main/wiki/images/dashboard-leader-killed.png)

Here's the same thing as a short recording:

![Killing the leader in the dashboard: it goes silent and the other two nodes elect a new leader](https://raw.githubusercontent.com/LukaszStrz/raft-mq/main/docs/images/dashboard-leader-kill.gif)

### Add a node

Press **Spawn node**. A fourth node starts and joins the running cluster.

**Look for:** in the event log, the new node **joined as a learner**, then a few seconds later was
**promoted to voter**. It has `color = blue` too, even though it wasn't there when you wrote it.

Then wait about a minute. Now that a replacement exists, the leader cleans up the node you killed:
it is **demoted to learner** 30 seconds after it went silent, and **removed from the cluster** 30
seconds after that. The **Membership timeline** shows each step.

![The membership timeline after a node joined and the dead node was removed](https://raw.githubusercontent.com/LukaszStrz/raft-mq/main/wiki/images/dashboard-node-replaced.png)

### Cut a node off from the network

Press **Pause network** on a follower. The process keeps running, but every message in and out is
dropped, as if its network cable were unplugged.

**Look for:** after 3 seconds it shows as `stale` and the event log says it **went silent**. The
cluster carries on, since the others are still a majority. Press **Resume network**: the node **is
heard again** and catches up on anything it missed.

While the follower is cut off, write a value or two, then pick that node in the **Raft log** panel.
Its log is **shorter** than the leader's: it simply never received the new entries. Resume its
network and, a moment later, its log matches the others again. Every node keeps its own copy of the
log, and the panel shows each copy as that node holds it.

![The cut-off node-1 holds entries 1 to 6, while the leader already has 8](https://raw.githubusercontent.com/LukaszStrz/raft-mq/main/wiki/images/dashboard-raft-log.png)

Now try it on the **leader**. The others elect a new leader in a new term. The cut-off node can't
reach anyone, so it can't win an election: it shows up as `PreCandidate`, checking whether it could
win, without disturbing anyone. Resume its network, and it rejoins as a follower of the new leader.

![The cut-off leader node-3 shows as PreCandidate and stale, while node-2 leads in term 3](https://raw.githubusercontent.com/LukaszStrz/raft-mq/main/wiki/images/dashboard-leader-paused.png)

### Stop a node gracefully

Press **Stop** on the leader. Unlike **Kill**, this asks the node to **leave** the cluster politely.

**Look for:** the node **is leaving the cluster**, another node is elected leader in the same second
(the leaving leader handed over), and the node is **removed from the cluster** and exits. There is
no gap without a leader this time.

![Stopping the leader: node-2 leaves and node-4 takes over in the same second](https://raw.githubusercontent.com/LukaszStrz/raft-mq/main/wiki/images/dashboard-leader-stopped.png)

### Lose the majority

Start a fresh cluster: **Kill** every running node, press **Clear exited**, then **Start cluster**.
Once it has a leader, kill **two** of the three nodes.

**Look for:** the last node is alone. One of three is not a majority, so it can't become leader: it
stays a `PreCandidate`, there is no leader, and **Set** fails with "the leader is unknown". That is
Raft refusing to guess rather than risk two versions of the truth. A cluster whose nodes keep their
data on disk would carry on as soon as a majority of its voters came back.

These sample nodes keep their data in memory, so the killed ones can't come back. If you now press
**Spawn node** three times, the newcomers hear no leader to join, so they found a **new, empty
cluster** of their own, and the lone survivor stays outside it. That's why real deployments should
keep data on disk and never lose a majority of their voters at once.

## Watch it in the Aspire dashboard

If you used `aspire run`, the Aspire dashboard shows the inside of every node. Each node appears as
its own service, named `node-` and the first 8 characters of its id.

- **Traces**: write a key in the raft-mq dashboard, then find the trace. You'll see the whole path:
  the dashboard's request, the node's `PUT /kv/{key}`, and the `raftmq.propose` step where raft-mq
  replicated the command.
- **Metrics**: the `RaftMq` meter has each node's term, role, log positions and number of elections.
  Kill the leader and watch `raftmq.elections` and `raftmq.node.term` go up on the survivors.
- **Structured logs**: every election, join and removal, as the nodes logged it.

![A write traced from the raft-mq dashboard through a node's proposal](https://raw.githubusercontent.com/LukaszStrz/raft-mq/main/docs/images/aspire-trace.png)

![raft-mq metrics in the Aspire dashboard](https://raw.githubusercontent.com/LukaszStrz/raft-mq/main/docs/images/aspire-metrics.png)

## Peek into RabbitMQ

The **RabbitMQ management** link at the top of the raft-mq dashboard opens RabbitMQ's own web UI.
With the Docker Compose path, log in with user `guest` and password `guest`. With Aspire, the user is
`guest` and the password is generated: find the `rabbitmq-password` parameter in the `rabbitmq`
resource's details. Under **Exchanges** and **Queues**, you'll find the objects described in
[Why a message queue?](Why-a-message-queue#in-rabbitmq-terms): one inbox per node, and two
exchanges for the cluster.

## Where next?

- [How the cluster behaves](How-the-cluster-behaves) explains each experiment in more depth.
- The [samples README](https://github.com/LukaszStrz/raft-mq/blob/main/samples/README.md) lists
  every option of the dashboard and the sample node, and the node's HTTP endpoints, if you want to
  run nodes from a terminal or poke them with `curl`.
- Ready to write code? The
  [Getting started](https://github.com/LukaszStrz/raft-mq/blob/main/docs/getting-started.md) guide
  builds your own three-node app.
