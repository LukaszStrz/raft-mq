# Changelog

## 0.1.0 (2026-12-11)


### Features

* add applier loop, IStateMachine and ProposeAsync ([#79](https://github.com/LukaszStrz/raft-mq/issues/79)) ([1e9f9bf](https://github.com/LukaszStrz/raft-mq/commit/1e9f9bf823b4487f2c6d1db22e7aa1b8ff25b1f7))
* add automatic join and promotion of learners ([#93](https://github.com/LukaszStrz/raft-mq/issues/93)) ([a1ac7e6](https://github.com/LukaszStrz/raft-mq/commit/a1ac7e640b2c89ace8adf6f0c58426b9e1e61300))
* add core identifiers, log entry and configuration types ([#56](https://github.com/LukaszStrz/raft-mq/issues/56)) ([29d61f2](https://github.com/LukaszStrz/raft-mq/commit/29d61f2dc09b108cc8994184b86748bda8297911))
* add dashboard process manager ([#107](https://github.com/LukaszStrz/raft-mq/issues/107)) ([9eb27b0](https://github.com/LukaszStrz/raft-mq/commit/9eb27b0792ca16d201c57a0f4305c2c3ffeefdd9))
* add DI registration, options validation and hosted service ([#98](https://github.com/LukaszStrz/raft-mq/issues/98)) ([73c9b7f](https://github.com/LukaszStrz/raft-mq/commit/73c9b7f608215b7ce1d7e59f2be3df84cde72815))
* add discovery announcements and heartbeats ([#83](https://github.com/LukaszStrz/raft-mq/issues/83)) ([1f2e428](https://github.com/LukaszStrz/raft-mq/commit/1f2e428715769c41f3ad3a57b38aab4f72684127))
* add ExpectInitialMembers bootstrap handshake ([#94](https://github.com/LukaszStrz/raft-mq/issues/94)) ([b975124](https://github.com/LukaszStrz/raft-mq/commit/b975124e8f403c176c69b8bbd6afb1ece171ed98))
* add fault injection to the InMemory transport ([#65](https://github.com/LukaszStrz/raft-mq/issues/65)) ([c3d8101](https://github.com/LukaszStrz/raft-mq/commit/c3d81012c5e7aba4b3c48c1a4d173ea57f4556c1))
* add file storage ([#80](https://github.com/LukaszStrz/raft-mq/issues/80)) ([6905d72](https://github.com/LukaszStrz/raft-mq/commit/6905d723976b82551aeb6351657954cdb1356bfd))
* add graceful leave ([#95](https://github.com/LukaszStrz/raft-mq/issues/95)) ([45497f3](https://github.com/LukaszStrz/raft-mq/commit/45497f35609d74108b98782d33c2f52e4aafcec8))
* add InMemory transport and transport conformance suite ([#64](https://github.com/LukaszStrz/raft-mq/issues/64)) ([a5eb4f2](https://github.com/LukaszStrz/raft-mq/commit/a5eb4f2cb67f4e9a7dc32bc831551a969cd9f89c))
* add leader election to the Raft state machine ([#71](https://github.com/LukaszStrz/raft-mq/issues/71)) ([9420c02](https://github.com/LukaszStrz/raft-mq/commit/9420c0270d40ede2f322e6f91f81b2eb7eed189d))
* add leadership transfer ([#84](https://github.com/LukaszStrz/raft-mq/issues/84)) ([b0255bc](https://github.com/LukaszStrz/raft-mq/commit/b0255bcfdb54769004b51286a0eb92ebccb3c103))
* add live cluster view to the dashboard ([#113](https://github.com/LukaszStrz/raft-mq/issues/113)) ([ecb7a58](https://github.com/LukaszStrz/raft-mq/commit/ecb7a58a8f244c0ec9ed66275e9c6971ea5281c3))
* add log replication and commit ([#76](https://github.com/LukaszStrz/raft-mq/issues/76)) ([40b34c8](https://github.com/LukaszStrz/raft-mq/commit/40b34c817f0821e6debb95a1817a60b22be3e1b9))
* add logging, metrics, tracing and health check ([#103](https://github.com/LukaszStrz/raft-mq/issues/103)) ([7c8154e](https://github.com/LukaszStrz/raft-mq/commit/7c8154ef792bc455bc6743bcde20211fb662498e))
* add node event loop and durable storage writer ([#78](https://github.com/LukaszStrz/raft-mq/issues/78)) ([94eba43](https://github.com/LukaszStrz/raft-mq/commit/94eba43c9444997e0bcc523be418caca70f99a9b))
* add PreVote and CheckQuorum ([#73](https://github.com/LukaszStrz/raft-mq/issues/73)) ([b7e7b55](https://github.com/LukaszStrz/raft-mq/commit/b7e7b557422ea7aa55b98327f28b8efd7c9c9a60))
* add RabbitMQ transport ([#68](https://github.com/LukaszStrz/raft-mq/issues/68)) ([d57d915](https://github.com/LukaszStrz/raft-mq/commit/d57d9158b892b3b71e90e40543f594ada19b642a))
* add ReadBarrierAsync using ReadIndex ([#85](https://github.com/LukaszStrz/raft-mq/issues/85)) ([433c6d8](https://github.com/LukaszStrz/raft-mq/commit/433c6d8bcb5a128834d462efc3707a2f3014506b))
* add sample node with control endpoint ([#106](https://github.com/LukaszStrz/raft-mq/issues/106)) ([aee01dd](https://github.com/LukaszStrz/raft-mq/commit/aee01dd69291d9f03d8fc9bcb16659b2d9e1fc39))
* add single-server membership changes and learners ([#91](https://github.com/LukaszStrz/raft-mq/issues/91)) ([af06eb0](https://github.com/LukaszStrz/raft-mq/commit/af06eb0e2c27c7ca8a7024027804b53627f4129d))
* add snapshots, log compaction and InstallSnapshot ([#88](https://github.com/LukaszStrz/raft-mq/issues/88)) ([5bd650e](https://github.com/LukaszStrz/raft-mq/commit/5bd650eeacb5cc3ebbf9b2b6197d0cd04317f53b))
* add storage abstraction and in-memory storage ([#67](https://github.com/LukaszStrz/raft-mq/issues/67)) ([b65cdad](https://github.com/LukaszStrz/raft-mq/commit/b65cdad3710a9eff6ecb45778558bda943a1738d))
* add System.Text.Json envelope serializer ([#62](https://github.com/LukaszStrz/raft-mq/issues/62)) ([e11622b](https://github.com/LukaszStrz/raft-mq/commit/e11622b3c673d1aed48ed97e48c559a64be8e520))
* add transport contract and wire message types ([#58](https://github.com/LukaszStrz/raft-mq/issues/58)) ([1813c37](https://github.com/LukaszStrz/raft-mq/commit/1813c37a2a7ef61e1d74fecf58b3d8a866189f60))
* deduplicate proposals with replicated client sessions ([#86](https://github.com/LukaszStrz/raft-mq/issues/86)) ([4dfa564](https://github.com/LukaszStrz/raft-mq/commit/4dfa5644e3273a58f08fcee960b9b5732a17ee9f))
* demote and remove stale members above MinVoters ([#97](https://github.com/LukaszStrz/raft-mq/issues/97)) ([abe931c](https://github.com/LukaszStrz/raft-mq/commit/abe931ce32b9b73724298dda894b248c3c0dd417))
* detect and resolve split bootstrap ([#96](https://github.com/LukaszStrz/raft-mq/issues/96)) ([7b9e819](https://github.com/LukaszStrz/raft-mq/commit/7b9e819694a3f906cb06fbcad74411e45b538ef3))
* forward proposals from followers to the leader ([#82](https://github.com/LukaszStrz/raft-mq/issues/82)) ([b16d89d](https://github.com/LukaszStrz/raft-mq/commit/b16d89d20adb4d733d3ae262aadc1ab734c054ae))
* reconnect RabbitMQ transport with backoff ([#74](https://github.com/LukaszStrz/raft-mq/issues/74)) ([9a43d00](https://github.com/LukaszStrz/raft-mq/commit/9a43d006fcd28f6118ae72d512e74d04c3b6dbf4))
* run the sample and dashboard with an Aspire AppHost ([#115](https://github.com/LukaszStrz/raft-mq/issues/115)) ([b7cce4e](https://github.com/LukaszStrz/raft-mq/commit/b7cce4e05329b4fb35e05850c8cd0c98cc13a3bd))
* settle proposals and retry safely with proposal ids ([#87](https://github.com/LukaszStrz/raft-mq/issues/87)) ([3dfa895](https://github.com/LukaszStrz/raft-mq/commit/3dfa8953837d788be12d44dd104c48cc0b8f6f8f))
* tombstone removed nodes and wipe on removal ([#92](https://github.com/LukaszStrz/raft-mq/issues/92)) ([5f997f8](https://github.com/LukaszStrz/raft-mq/commit/5f997f89724bdc3dbf4b50ed1aa0797388b09a43))


### Bug Fixes

* delete the RabbitMQ inbox before closing on dispose ([#75](https://github.com/LukaszStrz/raft-mq/issues/75)) ([a0bad88](https://github.com/LukaszStrz/raft-mq/commit/a0bad880f2539b8888f52f781aec97127efffc9a))
* keep file storage nodes as members across host restarts ([#104](https://github.com/LukaszStrz/raft-mq/issues/104)) ([ab4c842](https://github.com/LukaszStrz/raft-mq/commit/ab4c8429724c2988fde8a210b1bcd3c0a455af7e))
* keep identity of a split member holding an unapplied command ([#99](https://github.com/LukaszStrz/raft-mq/issues/99)) ([9276ad4](https://github.com/LukaszStrz/raft-mq/commit/9276ad4eb20ddb4d836e02fa1506042b344d15ee))
