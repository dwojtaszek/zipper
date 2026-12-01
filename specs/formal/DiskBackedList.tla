---- MODULE DiskBackedList ----
\* Formal model of DiskBackedFileDataList snapshot enumeration vs concurrent Add/Dispose.
\* Source map: src/DiskBackedFileDataList.cs (Add, GetEnumerator, SnapshotEnumerator, Dispose)
EXTENDS Naturals

CONSTANTS MaxAdds, EagerSnapshot

VARIABLES count, flushedCount, disposed, enumState, enumPos, snapshotCount

vars == <<count, flushedCount, disposed, enumState, enumPos, snapshotCount>>

Init ==
  /\ count = 0 /\ flushedCount = 0 /\ disposed = FALSE
  /\ enumState = "none" /\ enumPos = 0 /\ snapshotCount = 0

Add ==
  /\ ~disposed /\ count < MaxAdds
  /\ count' = count + 1
  /\ UNCHANGED <<flushedCount, disposed, enumState, enumPos, snapshotCount>>

GetEnumerator ==
  /\ ~disposed /\ enumState = "none"
  /\ flushedCount' = count
  /\ snapshotCount' = count
  /\ enumState' = IF EagerSnapshot THEN "open" ELSE "created"
  /\ UNCHANGED <<count, disposed, enumPos>>

EnumOpen ==
  /\ ~EagerSnapshot
  /\ enumState = "created"
  /\ enumState' = IF disposed THEN "err_fnf" ELSE "open"
  /\ UNCHANGED <<count, flushedCount, disposed, enumPos, snapshotCount>>

EnumStep ==
  /\ enumState = "open"
  /\ LET bound == IF EagerSnapshot THEN snapshotCount ELSE count IN
     IF enumPos < bound THEN
       IF enumPos < flushedCount THEN
         /\ enumPos' = enumPos + 1
         /\ UNCHANGED <<count, flushedCount, disposed, enumState, snapshotCount>>
       ELSE
         /\ enumState' = "err_eos"
         /\ UNCHANGED <<count, flushedCount, disposed, enumPos, snapshotCount>>
     ELSE
       /\ enumState' = "done"
       /\ UNCHANGED <<count, flushedCount, disposed, enumPos, snapshotCount>>

Dispose ==
  /\ ~disposed /\ disposed' = TRUE
  /\ UNCHANGED <<count, flushedCount, enumState, enumPos, snapshotCount>>

Next == Add \/ GetEnumerator \/ EnumOpen \/ EnumStep \/ Dispose
Spec == Init /\ [][Next]_vars

NoEndOfStream == enumState /= "err_eos"
NoFileNotFound == enumState /= "err_fnf"
====
