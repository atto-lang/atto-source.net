# Checking actors against the supervisor state machines

With `ATTO_ACTOR_BOUNDARY=1` in its environment a program checks the life of its general
actors while it runs. The rules are the
[shared state machines](https://github.com/atto-lang/atto-common-source/tree/main/contracts/v1/supervisor-boundary)
of a supervisor and its child: when an actor starts, takes messages, waits, stops, fails,
restarts and changes its code. At the first step that they do not allow, the program says
what happened and aborts:

```text
atto: actor Bank 7: `Child.SwitchOk` cannot happen here: child=LiveUpgradingDrainingSuspended slot=PresentRunningUpgrading open=1
atto: before that: Slot.Spawn Child.InitOk Slot.Ready Child.Mail Child.Suspend Slot.Promote Child.Upgrade
```

The check is for tests, and off otherwise. It decides nothing. Saved actors are not
checked: their host loads them for one message. Neither are the actors of the older runtimes
beside `SourceMailActors.cs`.

```sh
ATTO_ACTOR_BOUNDARY=1 bash ci/test-general-actor-upgrade.sh
```

The runtime is the supervisor of these actors, so:

| In the machines | In `SourceMailActorRef` |
|---|---|
| `Stop` of the child | `stop!`. Mail that it has is still handled, and a failure meanwhile restarts it |
| `Stop` of the slot | the program ends, or was told to stop. The actor does not restart |
| `Mail` | a receive begins |
| `Suspend`, `Resume` | a receive waits and goes on. Output that the source did not await is part of the turn |
| `Promote`, `Upgrade` | an upgrade waits for the actor, and the mail that only the present code can read is handled or given up |
| `DrainCancel`, `DrainTimeout` | the time of that upgrade is over |
| `Failed` with `Budget` | the actor restarts |
| `Failed` with `Exhausted` | the actor ends with its failure |

Turns that an actor still has while it stops or after a failure count as settling what it owns.

`AttoSupervisorBoundaryV1.cs` is generated from the shared table:

```sh
cargo run --release --locked --manifest-path tools/supervisor-boundary/Cargo.toml -- \
  --csharp contracts/v1/supervisor-boundary/boundary-machine-v1.tsv   # in atto-common-source
```

atto-source.llvm and atto-source.java have the same check. atto-source.cranelift runs on the
runtime of atto-source.llvm.
