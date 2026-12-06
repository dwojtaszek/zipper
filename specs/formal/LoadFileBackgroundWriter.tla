---- MODULE LoadFileBackgroundWriter ----
\* Formal model of LoadFileEmitter's bounded SingleReader background write
\* channel, pooled buffer ownership, and fault/cancellation teardown protocol.
\* Source map:
\*   - ProducerEnqueue / ProducerComplete: src/LoadFiles/LoadFileEmitter.cs (FlushActiveBufferAsync, FlushBackgroundWriterAsync)
\*   - ProducerCancel / ProducerFault:     src/LoadFiles/LoadFileEmitter.cs (EmitStreamingSyncUtf8BodyAsync try/finally)
\*   - WriterConsume / WriterFault:        src/LoadFiles/LoadFileEmitter.cs (DrainWriteChannelAsync)
\*   - CoordinatorFinish:                  src/LoadFiles/LoadFileEmitter.cs (finally await writerTask)
EXTENDS Naturals

CONSTANTS N, QueueCap, AllowProducerFault, AllowWriterFault, AllowCancel, ProducerDrainsBeforeAwait

VARIABLES
  enqueued, queueLen, queueClosed, abortWrites,
  rented, returned, written,
  producerState, writerState, writerError,
  producerReadWhileWriterActive, surfacedError

vars == <<enqueued, queueLen, queueClosed, abortWrites,
          rented, returned, written,
          producerState, writerState, writerError,
          producerReadWhileWriterActive, surfacedError>>

Init ==
  /\ enqueued = 0
  /\ queueLen = 0
  /\ queueClosed = FALSE
  /\ abortWrites = FALSE
  /\ rented = 0
  /\ returned = 0
  /\ written = 0
  /\ producerState = "running"
  /\ writerState = "running"
  /\ writerError = FALSE
  /\ producerReadWhileWriterActive = FALSE
  /\ surfacedError = "none"

\* Producer rents a pooled buffer and enqueues it into the bounded SingleReader channel.
ProducerEnqueue ==
  /\ producerState = "running" /\ ~queueClosed /\ enqueued < N /\ queueLen < QueueCap
  /\ enqueued' = enqueued + 1
  /\ queueLen' = queueLen + 1
  /\ rented' = rented + 1
  /\ UNCHANGED <<queueClosed, abortWrites, returned, written,
                 producerState, writerState, writerError,
                 producerReadWhileWriterActive, surfacedError>>

\* Producer observes ChannelClosedException when writer already faulted, returns its rented buffer, and finishes.
ProducerObserveClosedChannel ==
  /\ producerState = "running" /\ queueClosed /\ writerError
  /\ producerState' = "done"
  /\ UNCHANGED <<enqueued, queueLen, queueClosed, abortWrites, rented, returned, written,
                 writerState, writerError, producerReadWhileWriterActive, surfacedError>>

\* Producer finishes all N chunks normally and closes the channel for DrainWriteChannelAsync to flush.
ProducerComplete ==
  /\ producerState = "running" /\ ~queueClosed /\ enqueued = N
  /\ producerState' = "done"
  /\ queueClosed' = TRUE
  /\ UNCHANGED <<enqueued, queueLen, abortWrites, rented, returned, written,
                 writerState, writerError, producerReadWhileWriterActive, surfacedError>>

\* Producer cancels or faults, marks abortWrites, and closes the channel in finally.
ProducerCancel ==
  /\ AllowCancel /\ producerState = "running"
  /\ producerState' = "canceled"
  /\ abortWrites' = TRUE
  /\ queueClosed' = TRUE
  /\ UNCHANGED <<enqueued, queueLen, rented, returned, written,
                 writerState, writerError, producerReadWhileWriterActive, surfacedError>>

ProducerFault ==
  /\ AllowProducerFault /\ producerState = "running"
  /\ producerState' = "faulted"
  /\ abortWrites' = TRUE
  /\ queueClosed' = TRUE
  /\ UNCHANGED <<enqueued, queueLen, rented, returned, written,
                 writerState, writerError, producerReadWhileWriterActive, surfacedError>>

\* Mutant action modeling pre-fix bug: producer drains channel.Reader.TryRead in finally
\* before awaiting writerTask, violating BoundedChannelOptions.SingleReader = TRUE.
ProducerDrainsReaderInFinally ==
  /\ ProducerDrainsBeforeAwait
  /\ producerState \in {"canceled", "faulted"}
  /\ queueLen > 0
  /\ queueLen' = queueLen - 1
  /\ returned' = returned + 1
  /\ producerReadWhileWriterActive' =
       IF writerState = "running" THEN TRUE ELSE producerReadWhileWriterActive
  /\ UNCHANGED <<enqueued, queueClosed, abortWrites, rented, written,
                 producerState, writerState, writerError, surfacedError>>

\* Sole background reader consumes one chunk, writes unless aborted, and returns its pooled buffer.
WriterConsume ==
  /\ writerState = "running" /\ queueLen > 0
  /\ queueLen' = queueLen - 1
  /\ returned' = returned + 1
  /\ written' = IF abortWrites THEN written ELSE written + 1
  /\ UNCHANGED <<enqueued, queueClosed, abortWrites, rented,
                 producerState, writerState, writerError,
                 producerReadWhileWriterActive, surfacedError>>

\* Sole background reader exits once the channel is closed and completely drained.
WriterFinish ==
  /\ writerState = "running" /\ queueClosed /\ queueLen = 0
  /\ writerState' = "done"
  /\ UNCHANGED <<enqueued, queueLen, queueClosed, abortWrites, rented, returned, written,
                 producerState, writerError, producerReadWhileWriterActive, surfacedError>>

\* Background reader faults on stream.Write: completes channel with ex and drains any queued buffers.
WriterFault ==
  /\ AllowWriterFault /\ writerState = "running" /\ queueLen > 0 /\ ~abortWrites
  /\ writerState' = "faulted"
  /\ writerError' = TRUE
  /\ queueClosed' = TRUE
  /\ returned' = returned + queueLen
  /\ queueLen' = 0
  /\ UNCHANGED <<enqueued, abortWrites, rented, written,
                 producerState, producerReadWhileWriterActive, surfacedError>>

\* EmitStreamingSyncUtf8BodyAsync exits after awaiting writerTask in finally.
CoordinatorFinish ==
  /\ producerState \in {"done", "canceled", "faulted"}
  /\ writerState \in {"done", "faulted"}
  /\ surfacedError = "none"
  /\ surfacedError' =
       IF producerState = "faulted" THEN "faulted"
       ELSE IF producerState = "canceled" THEN "canceled"
       ELSE IF writerState = "faulted" THEN "writer"
       ELSE "ok"
  /\ UNCHANGED <<enqueued, queueLen, queueClosed, abortWrites, rented, returned, written,
                 producerState, writerState, writerError, producerReadWhileWriterActive>>

Stutter == surfacedError /= "none" /\ UNCHANGED vars

Next ==
  \/ ProducerEnqueue \/ ProducerObserveClosedChannel \/ ProducerComplete
  \/ ProducerCancel \/ ProducerFault \/ ProducerDrainsReaderInFinally
  \/ WriterConsume \/ WriterFinish \/ WriterFault
  \/ CoordinatorFinish \/ Stutter

Spec == Init /\ [][Next]_vars

\* Bounded channel never overflows or underflows.
QueueBounds == queueLen >= 0 /\ queueLen <= QueueCap

\* BoundedChannelOptions.SingleReader = TRUE: producer must never read from channel.Reader while writerTask is active.
SingleReaderExclusivity == ~producerReadWhileWriterActive

\* Every rented pooled buffer is returned exactly once before EmitStreamingSyncUtf8BodyAsync finishes.
NoBufferLeakOrDoubleReturn ==
  /\ returned <= rented
  /\ (surfacedError /= "none") => (returned = rented /\ queueLen = 0)

\* Clean completion writes all N chunks and drains/closes the channel.
CleanFinishComplete ==
  (surfacedError = "ok") => (written = N /\ queueClosed /\ queueLen = 0)

\* Writer I/O failure surfaces when producer finished or saw the closed channel without its own fault.
WriterFaultSurfaces ==
  (surfacedError /= "none" /\ writerError /\ producerState = "done") => surfacedError = "writer"

\* Producer fault or cancellation is preserved even if writer also faults during teardown.
PrimaryProducerFaultPreserved ==
  (surfacedError /= "none" /\ producerState \in {"faulted", "canceled"}) => surfacedError = producerState
====
