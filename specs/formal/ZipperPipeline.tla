---- MODULE ZipperPipeline ----
\* Formal model of ParallelFileGenerator + OrderingWindow + ZipArchiveSink.
\* Source map:
\*   - ProducerDequeue / ProducerDrainDone: src/ParallelFileGenerator.cs (ProcessFileWorkAsync)
\*   - ProducerAcquirePermit:               src/ParallelFileGenerator.cs (OrderingWindow.WaitForPermitAsync)
\*   - ProducerEmit / ProducerFault:        src/ParallelFileGenerator.cs (ProcessFileWorkAsync)
\*   - Consumer*:                           src/ZipArchiveSink.cs (DrainReaderAndOrderFilesAsync, ProcessFileData)
\*   - CoordinatorFinish:                   src/ParallelFileGenerator.cs (GenerateFilesAsync)
EXTENDS Naturals, FiniteSets

CONSTANTS N, WindowSize, AllowProducerFault, AllowConsumerWriteFault, PreserveProducerFirst

VARIABLES
  nextWork, pState, pItem, resultChan, workClosed, resultClosed, pipelineCanceled,
  committedIndex, nextExpected, oooBuf, writtenItems, committedItems,
  cState, firstFault, firstFaultTracker, consumerExitedEarly, surfacedError

vars == <<nextWork, pState, pItem, resultChan, workClosed, resultClosed, pipelineCanceled,
          committedIndex, nextExpected, oooBuf, writtenItems, committedItems,
          cState, firstFault, firstFaultTracker, consumerExitedEarly, surfacedError>>

Producers == {1, 2}
AllProducersDone == \A p \in Producers : pState[p] \in {"done", "faulted", "canceled"}
AnyProducerFaulted == \E p \in Producers : pState[p] = "faulted"

Init ==
  /\ nextWork = 1
  /\ pState = [p \in Producers |-> "idle"]
  /\ pItem = [p \in Producers |-> 0]
  /\ resultChan = {}
  /\ workClosed = FALSE
  /\ resultClosed = FALSE
  /\ pipelineCanceled = FALSE
  /\ committedIndex = 0
  /\ nextExpected = 1
  /\ oooBuf = {}
  /\ writtenItems = {}
  /\ committedItems = {}
  /\ cState = "running"
  /\ firstFault = "none"
  /\ firstFaultTracker = 0
  /\ consumerExitedEarly = FALSE
  /\ surfacedError = "none"

ProducerDequeue(p) ==
  /\ pState[p] = "idle" /\ ~pipelineCanceled /\ nextWork <= N
  /\ pItem' = [pItem EXCEPT ![p] = nextWork]
  /\ nextWork' = nextWork + 1
  /\ pState' = [pState EXCEPT ![p] = "waiting"]
  /\ UNCHANGED <<resultChan, workClosed, resultClosed, pipelineCanceled, committedIndex,
                 nextExpected, oooBuf, writtenItems, committedItems, cState, firstFault,
                 firstFaultTracker, consumerExitedEarly, surfacedError>>

ProducerDrainDone(p) ==
  /\ pState[p] = "idle" /\ nextWork > N
  /\ pState' = [pState EXCEPT ![p] = "done"]
  /\ UNCHANGED <<nextWork, pItem, resultChan, workClosed, resultClosed, pipelineCanceled,
                 committedIndex, nextExpected, oooBuf, writtenItems, committedItems,
                 cState, firstFault, firstFaultTracker, consumerExitedEarly, surfacedError>>

ProducerAcquirePermit(p) ==
  /\ pState[p] = "waiting" /\ ~pipelineCanceled /\ pItem[p] <= committedIndex + WindowSize
  /\ pState' = [pState EXCEPT ![p] = "gen"]
  /\ UNCHANGED <<nextWork, pItem, resultChan, workClosed, resultClosed, pipelineCanceled,
                 committedIndex, nextExpected, oooBuf, writtenItems, committedItems,
                 cState, firstFault, firstFaultTracker, consumerExitedEarly, surfacedError>>

ProducerEmit(p) ==
  /\ pState[p] = "gen" /\ ~pipelineCanceled
  /\ resultChan' = resultChan \cup {pItem[p]}
  /\ pState' = [pState EXCEPT ![p] = "idle"]
  /\ pItem' = [pItem EXCEPT ![p] = 0]
  /\ UNCHANGED <<nextWork, workClosed, resultClosed, pipelineCanceled, committedIndex,
                 nextExpected, oooBuf, writtenItems, committedItems, cState, firstFault,
                 firstFaultTracker, consumerExitedEarly, surfacedError>>

ProducerFault(p) ==
  /\ AllowProducerFault /\ pState[p] = "gen"
  /\ pState' = [pState EXCEPT ![p] = "faulted"]
  /\ pipelineCanceled' = TRUE
  /\ firstFault' = IF firstFault = "none" THEN "producer" ELSE firstFault
  /\ firstFaultTracker' = IF firstFaultTracker = 0 THEN 1 ELSE firstFaultTracker
  /\ UNCHANGED <<nextWork, pItem, resultChan, workClosed, resultClosed, committedIndex,
                 nextExpected, oooBuf, writtenItems, committedItems, cState,
                 consumerExitedEarly, surfacedError>>

ProducerObserveCancel(p) ==
  /\ pState[p] \in {"idle", "waiting", "gen"} /\ pipelineCanceled
  /\ pState' = [pState EXCEPT ![p] = "canceled"]
  /\ UNCHANGED <<nextWork, pItem, resultChan, workClosed, resultClosed, pipelineCanceled,
                 committedIndex, nextExpected, oooBuf, writtenItems, committedItems,
                 cState, firstFault, firstFaultTracker, consumerExitedEarly, surfacedError>>

ConsumerBufferOutOfOrder ==
  /\ cState = "running" /\ ~pipelineCanceled
  /\ \E idx \in resultChan :
       /\ idx /= nextExpected
       /\ resultChan' = resultChan \ {idx}
       /\ oooBuf' = oooBuf \cup {idx}
  /\ UNCHANGED <<nextWork, pState, pItem, workClosed, resultClosed, pipelineCanceled,
                 committedIndex, nextExpected, writtenItems, committedItems, cState,
                 firstFault, firstFaultTracker, consumerExitedEarly, surfacedError>>

ConsumerProcessOk ==
  /\ cState = "running" /\ ~pipelineCanceled /\ nextExpected \in (resultChan \cup oooBuf)
  /\ resultChan' = resultChan \ {nextExpected}
  /\ oooBuf' = oooBuf \ {nextExpected}
  /\ writtenItems' = writtenItems \cup {nextExpected}
  /\ committedItems' = committedItems \cup {nextExpected}
  /\ committedIndex' = IF nextExpected > committedIndex THEN nextExpected ELSE committedIndex
  /\ nextExpected' = nextExpected + 1
  /\ UNCHANGED <<nextWork, pState, pItem, workClosed, resultClosed, pipelineCanceled,
                 cState, firstFault, firstFaultTracker, consumerExitedEarly, surfacedError>>

ConsumerWriteFault ==
  /\ AllowConsumerWriteFault /\ cState = "running" /\ nextExpected \in (resultChan \cup oooBuf)
  /\ resultChan' = resultChan \ {nextExpected}
  /\ oooBuf' = oooBuf \ {nextExpected}
  /\ cState' = "faulted"
  /\ firstFault' = IF firstFault = "none" THEN "consumer" ELSE firstFault
  /\ firstFaultTracker' = IF firstFaultTracker = 0 THEN 2 ELSE firstFaultTracker
  /\ consumerExitedEarly' = IF ~AllProducersDone THEN TRUE ELSE consumerExitedEarly
  /\ pipelineCanceled' = IF ~AllProducersDone THEN TRUE ELSE pipelineCanceled
  /\ UNCHANGED <<nextWork, pState, pItem, workClosed, resultClosed,
                 committedIndex, nextExpected, writtenItems, committedItems, surfacedError>>

ConsumerObserveCancel ==
  /\ cState = "running" /\ pipelineCanceled
  /\ cState' = "canceled"
  /\ consumerExitedEarly' = IF ~AllProducersDone THEN TRUE ELSE consumerExitedEarly
  /\ UNCHANGED <<nextWork, pState, pItem, resultChan, workClosed, resultClosed, pipelineCanceled,
                 committedIndex, nextExpected, oooBuf, writtenItems, committedItems,
                 firstFault, firstFaultTracker, surfacedError>>

ConsumerCleanupFaultAfterCancel ==
  /\ AllowConsumerWriteFault /\ cState = "running" /\ pipelineCanceled
  /\ cState' = "faulted"
  /\ firstFaultTracker' = IF firstFaultTracker = 0 THEN 2 ELSE firstFaultTracker
  /\ consumerExitedEarly' = IF ~AllProducersDone THEN TRUE ELSE consumerExitedEarly
  /\ UNCHANGED <<nextWork, pState, pItem, resultChan, workClosed, resultClosed, pipelineCanceled,
                 committedIndex, nextExpected, oooBuf, writtenItems, committedItems,
                 firstFault, surfacedError>>

CloseResultChannel ==
  /\ AllProducersDone /\ ~resultClosed
  /\ resultClosed' = TRUE /\ workClosed' = TRUE
  /\ UNCHANGED <<nextWork, pState, pItem, resultChan, pipelineCanceled, committedIndex,
                 nextExpected, oooBuf, writtenItems, committedItems, cState, firstFault,
                 firstFaultTracker, consumerExitedEarly, surfacedError>>

ConsumerFinish ==
  /\ cState = "running" /\ resultClosed /\ resultChan = {} /\ ~pipelineCanceled
  /\ cState' = IF oooBuf = {} THEN "done" ELSE "faulted"
  /\ UNCHANGED <<nextWork, pState, pItem, resultChan, workClosed, resultClosed,
                 pipelineCanceled, committedIndex, nextExpected, oooBuf, writtenItems,
                 committedItems, firstFault, firstFaultTracker, consumerExitedEarly, surfacedError>>

CoordinatorFinish ==
  /\ AllProducersDone /\ cState \in {"done", "faulted", "canceled"} /\ surfacedError = "none"
  /\ surfacedError' =
       IF consumerExitedEarly /\ (~PreserveProducerFirst \/ firstFaultTracker /= 1) /\ cState = "faulted"
         THEN "consumer"
       ELSE IF AnyProducerFaulted THEN "producer"
       ELSE IF cState = "faulted" THEN "consumer"
       ELSE IF cState = "canceled" THEN "canceled"
       ELSE "ok"
  /\ UNCHANGED <<nextWork, pState, pItem, resultChan, workClosed, resultClosed,
                 pipelineCanceled, committedIndex, nextExpected, oooBuf, writtenItems,
                 committedItems, cState, firstFault, firstFaultTracker, consumerExitedEarly>>

Stutter == surfacedError /= "none" /\ UNCHANGED vars

Next ==
  \/ \E p \in Producers :
       \/ ProducerDequeue(p) \/ ProducerDrainDone(p) \/ ProducerAcquirePermit(p)
       \/ ProducerEmit(p) \/ ProducerFault(p) \/ ProducerObserveCancel(p)
  \/ ConsumerBufferOutOfOrder \/ ConsumerProcessOk \/ ConsumerWriteFault
  \/ ConsumerObserveCancel \/ ConsumerCleanupFaultAfterCancel
  \/ CloseResultChannel \/ ConsumerFinish \/ CoordinatorFinish \/ Stutter

Spec == Init /\ [][Next]_vars

CommittedImpliesWritten == committedItems \subseteq writtenItems
RootProducerFaultPreserved ==
  (surfacedError /= "none" /\ firstFault = "producer") => surfacedError = "producer"
CleanFinishComplete ==
  (surfacedError = "ok") => (writtenItems = 1..N /\ oooBuf = {})
====
