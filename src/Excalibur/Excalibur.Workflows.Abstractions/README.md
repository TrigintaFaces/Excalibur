# Excalibur.Workflows.Abstractions

Durable workflow execution abstractions for the Excalibur framework.

Durable workflows run business processes that survive process crashes, restarts, and long waits by
recording every non-deterministic decision to an append-only journal and deterministically replaying it.

## Contents

- **`IWorkflowContext`** — the determinism boundary. The only place a workflow body may perform a
  non-deterministic operation (time, identifiers, activity calls, timers, external signals). Every call is
  recorded to the journal and its result replayed deterministically.
- **`IActivity<TInput, TOutput>`** — the at-least-once unit of side-effecting work. Activities must be
  idempotent because a crash, a lost lease or a retry between execution and journaling runs them again;
  `WorkflowActivityContext.IdempotencyKey` (tenant, instance, step) is the key to make them so.
- **Workflow journal event schema** — `WorkflowJournalEvent` and its discriminators
  (`WorkflowStarted`, `ActivityScheduled`, `ActivityAttemptStarted`, `ActivityAttemptFailed`, `ActivityCompleted`,
  `ActivityFailed`, `TimerCreated`, `TimerFired`, `SignalAwaited`, `SignalReceived`, `WorkflowCompleted`,
  `WorkflowFailed`, `WorkflowTerminated`, `WorkflowContinuedAsNew`) — the append-only history replayed to
  reconstruct workflow state.
- **`IWorkflowExecutor`** — the replay-engine seam that starts workflows, delivers signals, terminates
  instances, and reports status.
- **`IWorkflowInstanceIndex`** and **`IWorkflowResumer`** — the durable schedule of unfinished instances
  (lease, fencing token, next wake time, wake sequence, all compared against the store's clock) and the loop
  that resumes due instances, from the hosted pump or a serverless timer.
- **`WorkflowAttribute`**, **`WorkflowStatus`**, **`WorkflowOptions`** — the marker, status enum, and
  options.

## Design

- **Deterministic replay.** All non-determinism flows through `IWorkflowContext`; the executor records each
  call and replays the recorded result, so re-executing a workflow body yields the same decisions.
- **At-least-once activities.** Activities are idempotent; journal-native deduplication short-circuits a
  re-execution when a completion is already recorded.
- **Provider → abstraction.** This package depends only on the Excalibur event-sourcing abstractions; the
  replay engine and persistence live in downstream packages.

## License

This project is multi-licensed under:
- [Excalibur License 1.1](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-EXCALIBUR.txt)
- [AGPL-3.0-or-later](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-AGPL-3.0.txt)
- [SSPL-1.0](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-SSPL-1.0.txt)

See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for details.
