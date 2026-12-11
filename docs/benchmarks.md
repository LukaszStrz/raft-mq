# Benchmarks

How fast a three-node raft-mq cluster over a local RabbitMQ fails over and commits, measured with
the sample node. These numbers are a baseline for V1, not a target: there is no throughput goal for
V1 (see Success Criteria 2 and 6 in the [specification](../spec/SPEC.md#success-criteria-v1-release)). They
come from one machine, so treat them as an order of magnitude and measure on your own hardware.

## Setup

- Three `RaftMq.Samples.Node` processes on one machine, each with in-memory storage and the
  default timings (heartbeat 150 ms, election timeout 1–2 s; see [Configuration](configuration.md)).
- One `rabbitmq:4-management` container (RabbitMQ 4) on the same machine, started by Testcontainers.
- Clients write keys of the shipped `KeyValueStateMachine` with `PUT /kv/{key}` on a node's control
  endpoint. The node calls `ProposeAsync` and answers once the command is committed by a majority
  and applied on that node.
- Measured on 2026-12-11: 4 cores (Intel Xeon, 2.3 GHz), 15 GB RAM, Ubuntu 24.04, .NET 11.0.1. The
  nodes, the broker and the client share those 4 cores.

## Failover

A test starts three nodes, waits for a leader, kills the leader's process while a client keeps
writing, and times how long until both survivors follow the same new leader. It repeats this 20
times, each on a fresh cluster.

| Runs | Median | Min | Max |
| ---: | ---: | ---: | ---: |
| 20 | 1.34 s | 1.00 s | 1.80 s |

The median is well under the 3 s of Success Criterion 2, so the default timings stay as they are.
Most of the time is the election timeout: followers wait a random 1–2 s without a heartbeat before
they start an election, and the election itself takes a few broker round trips. No acknowledged
write was lost in any run.

## Throughput and commit latency

After a short warm-up, a client keeps a fixed number of writes in flight for 10 s per step, each
writing a new key with a 100-byte value. Latency is the time from sending the request to getting
the answer, so it includes the local HTTP hop to the node. Percentiles are nearest-rank over every
acknowledged write of the step.

| Sent to | In flight | Proposals/s | p50 | p90 | p99 | Max | Failed |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| leader | 1 | 601 | 1.5 ms | 2.3 ms | 4.4 ms | 33 ms | 0 |
| leader | 4 | 1,657 | 2.3 ms | 3.3 ms | 5.4 ms | 44 ms | 0 |
| leader | 16 | 4,226 | 3.4 ms | 5.4 ms | 9.2 ms | 113 ms | 0 |
| leader | 64 | 8,845 | 6.0 ms | 9.6 ms | 21.8 ms | 184 ms | 0 |
| follower | 16 | 2,120 | 6.6 ms | 10.4 ms | 17.4 ms | 218 ms | 0 |

What the numbers show:

- **One write at a time commits in about 1.5 ms.** A commit needs the leader to send the entry
  through the broker and a majority to answer through it, so it costs two broker hops plus the HTTP
  call.
- **Throughput grows with writes in flight.** The leader packs the entries that arrive together into
  one append and keeps several appends on their way, so concurrent writers share round trips. On this machine it was
  still rising at 64 in flight, where the CPU shared by all processes became the limit.
- **Writing through a follower costs about one more round trip.** The follower forwards each
  proposal to the leader and waits for the answer, so latency roughly doubles and throughput halves
  at the same concurrency. Send writes to the leader when you can (`IRaftNode.LeaderId` names it).
- **The maximum is much higher than p99.** Rare pauses (garbage collection, the broker, or the
  operating system scheduling seven busy processes on four cores) show up there.

## Running them

Both need Docker, like the other [end-to-end tests](../CONTRIBUTING.md). The failover test is part
of the normal end-to-end run. The throughput benchmark is an explicit test, so a normal run skips
it; ask for it by name:

```sh
# Failover: 20 leader kills (RAFTMQ_E2E_RUNS changes the count)
dotnet test --project tests/RaftMq.E2ETests --filter-class "*LeaderFailoverTests" --report-trx

# Throughput: about a minute (RAFTMQ_BENCH_SECONDS sets the seconds per step, default 10)
dotnet test --project tests/RaftMq.E2ETests --filter-class "*ThroughputBenchmark" --explicit only --report-trx
```

The results are in the test output, which `--report-trx` keeps in the `.trx` file under
`artifacts/test/RaftMq.E2ETests/`. The throughput test prints its table in the same format as above.
