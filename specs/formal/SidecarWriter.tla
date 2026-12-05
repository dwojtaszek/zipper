---- MODULE SidecarWriter ----
\* Formal model of ZipArchiveSink's bounded sidecar Load File writer and
\* writer-fault cancellation protocol.
\* Source map:
\*   - DrainEnqueue / DrainComplete:     src/ZipArchiveSink.cs (ProcessFileDataAsync, loadFileQueue.Add)
\*   - DrainObserveCancel / DrainFault:  src/ZipArchiveSink.cs (CreateArchiveAsync drain try/catch/finally)
\*   - WriterConsume / WriterFault:      src/ZipArchiveSink.cs (loadFileTask Task.Run + drainCts.CancelAsync)
\*   - CoordinatorFinish:                src/ZipArchiveSink.cs (CreateArchiveAsync finally + await loadFileTask)
EXTENDS Naturals

CONSTANTS N, QueueCap, AllowDrainFault, AllowWriterFault, AllowExternalCancel, CancelDrainOnWriterFault

VARIABLES
  enqueued, queueLen, queueClosed, written,
  drainState, writerState, drainCanceled, extCanceled,
  drainError, writerError, surfacedError

vars == <<enqueued, queueLen, queueClosed, written,
          drainState, writerState, drainCanceled, extCanceled,
          drainError, writerError, surfacedError>>

Init ==
  /\ enqueued = 0
  /\ queueLen = 0
  /\ queueClosed = FALSE
  /\ written = 0
  /\ drainState = "running"
  /\ writerState = "running"
  /\ drainCanceled = FALSE
  /\ extCanceled = FALSE
  /\ drainError = FALSE
  /\ writerError = FALSE
  /\ surfacedError = "none"

\* External cancellationToken fires; linked drainCts cancels immediately.
ExternalCancel ==
  /\ AllowExternalCancel /\ ~extCanceled /\ surfacedError = "none"
  /\ extCanceled' = TRUE
  /\ drainCanceled' = TRUE
  /\ UNCHANGED <<enqueued, queueLen, queueClosed, written, drainState, writerState,
                 drainError, writerError, surfacedError>>

\* Drain commits an archive entry and enqueues its metadata into bounded loadFileQueue.
DrainEnqueue ==
  /\ drainState = "running" /\ ~drainCanceled /\ enqueued < N /\ queueLen < QueueCap
  /\ enqueued' = enqueued + 1
  /\ queueLen' = queueLen + 1
  /\ UNCHANGED <<queueClosed, written, drainState, writerState, drainCanceled, extCanceled,
                 drainError, writerError, surfacedError>>

\* Drain finishes reading all N entries and enters finally (CompleteAdding).
DrainComplete ==
  /\ drainState = "running" /\ ~drainCanceled /\ enqueued = N
  /\ drainState' = "done"
  /\ queueClosed' = TRUE
  /\ UNCHANGED <<enqueued, queueLen, written, writerState, drainCanceled, extCanceled,
                 drainError, writerError, surfacedError>>

\* Drain observes drainCts cancellation (either external cancel or writer fault) and closes queue in finally.
DrainObserveCancel ==
  /\ drainState = "running" /\ drainCanceled
  /\ drainState' = IF writerError /\ ~extCanceled THEN "canceled_by_writer" ELSE "canceled_ext"
  /\ drainError' = IF writerError /\ ~extCanceled THEN drainError ELSE TRUE
  /\ queueClosed' = TRUE
  /\ UNCHANGED <<enqueued, queueLen, written, writerState, drainCanceled, extCanceled,
                 writerError, surfacedError>>

\* Drain hits a non-cancellation archive/channel fault and closes queue in finally.
DrainFault ==
  /\ AllowDrainFault /\ drainState = "running" /\ ~drainCanceled
  /\ drainState' = "faulted"
  /\ drainError' = TRUE
  /\ queueClosed' = TRUE
  /\ UNCHANGED <<enqueued, queueLen, written, writerState, drainCanceled, extCanceled,
                 writerError, surfacedError>>

\* Sidecar writer dequeues one metadata item and emits it to the Load File stream.
WriterConsume ==
  /\ writerState = "running" /\ queueLen > 0
  /\ queueLen' = queueLen - 1
  /\ written' = written + 1
  /\ UNCHANGED <<enqueued, queueClosed, drainState, writerState, drainCanceled, extCanceled,
                 drainError, writerError, surfacedError>>

\* Sidecar writer finishes once loadFileQueue is closed and drained.
WriterFinish ==
  /\ writerState = "running" /\ queueClosed /\ queueLen = 0
  /\ writerState' = "done"
  /\ UNCHANGED <<enqueued, queueLen, queueClosed, written, drainState, drainCanceled,
                 extCanceled, drainError, writerError, surfacedError>>

\* Sidecar writer faults; records writerError and cancels drainCts so a blocked Drain unblocks.
WriterFault ==
  /\ AllowWriterFault /\ writerState = "running"
  /\ writerState' = "faulted"
  /\ writerError' = TRUE
  /\ drainCanceled' = IF CancelDrainOnWriterFault THEN TRUE ELSE drainCanceled
  /\ UNCHANGED <<enqueued, queueLen, queueClosed, written, drainState, extCanceled,
                 drainError, surfacedError>>

\* CreateArchiveAsync resolves final exception once both Drain and Writer reach terminal states.
CoordinatorFinish ==
  /\ drainState \in {"done", "canceled_by_writer", "canceled_ext", "faulted"}
  /\ writerState \in {"done", "faulted"}
  /\ surfacedError = "none"
  /\ surfacedError' =
       IF drainState = "faulted" THEN "drain"
       ELSE IF drainState = "canceled_ext" THEN "canceled"
       ELSE IF writerState = "faulted" THEN "writer"
       ELSE "ok"
  /\ UNCHANGED <<enqueued, queueLen, queueClosed, written, drainState, writerState,
                 drainCanceled, extCanceled, drainError, writerError>>

Stutter == surfacedError /= "none" /\ UNCHANGED vars

Next ==
  \/ ExternalCancel
  \/ DrainEnqueue \/ DrainComplete \/ DrainObserveCancel \/ DrainFault
  \/ WriterConsume \/ WriterFinish \/ WriterFault
  \/ CoordinatorFinish \/ Stutter

Spec == Init /\ [][Next]_vars

\* Bounded queue never overflows or underflows.
QueueBounds == queueLen >= 0 /\ queueLen <= QueueCap

\* Successful completion guarantees every item was written and the queue was closed and drained.
CleanFinishComplete ==
  (surfacedError = "ok") => (written = N /\ queueClosed /\ queueLen = 0)

\* When writer faults without a primary drain fault or external cancel, writer error surfaces.
WriterFaultSurfaces ==
  (surfacedError /= "none" /\ writerError /\ drainState /= "faulted" /\ drainState /= "canceled_ext")
    => surfacedError = "writer"

\* When drain fails with a non-writer error, that primary drain fault is preserved even if writer also faults.
PrimaryDrainFaultPreserved ==
  (surfacedError /= "none" /\ drainState = "faulted") => surfacedError = "drain"

\* If the sidecar writer faults while Drain is running on a full bounded queue, Drain must be signaled to cancel.
NoBlockedDrainAfterWriterFault ==
  ~(writerState = "faulted" /\ drainState = "running" /\ queueLen = QueueCap /\ ~drainCanceled)
====
