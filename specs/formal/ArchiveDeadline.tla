---- MODULE ArchiveDeadline ----
\* Formal model of REQ-213 per-fixture deadline vs user SIGINT/SIGTERM first-wins CAS.
\* Source map: src/ArchiveTests/ArchiveTestSuiteGenerator.cs (GenerateAsync)
EXTENDS Naturals

CONSTANTS UseFirstWinsCas

VARIABLES userCanceled, deadlineFired, firstCause, outcome

vars == <<userCanceled, deadlineFired, firstCause, outcome>>

Init ==
  /\ userCanceled = FALSE
  /\ deadlineFired = FALSE
  /\ firstCause = 0
  /\ outcome = "running"

UserCancel ==
  /\ outcome = "running"
  /\ ~userCanceled
  /\ userCanceled' = TRUE
  /\ firstCause' = IF firstCause = 0 THEN 1 ELSE firstCause
  /\ UNCHANGED <<deadlineFired, outcome>>

DeadlineFire ==
  /\ outcome = "running"
  /\ ~deadlineFired
  /\ deadlineFired' = TRUE
  /\ firstCause' = IF firstCause = 0 THEN 2 ELSE firstCause
  /\ UNCHANGED <<userCanceled, outcome>>

CatchCancel ==
  /\ outcome = "running"
  /\ (userCanceled \/ deadlineFired)
  /\ outcome' =
       IF UseFirstWinsCas THEN
         IF firstCause = 2 THEN "deadline" ELSE "user_cancel"
       ELSE
         IF deadlineFired THEN "deadline" ELSE "user_cancel"
  /\ UNCHANGED <<userCanceled, deadlineFired, firstCause>>

StraightLineFinish ==
  /\ outcome = "running"
  /\ outcome' =
       IF UseFirstWinsCas THEN
         IF firstCause = 2 THEN "deadline" ELSE "ok"
       ELSE
         IF deadlineFired THEN "deadline" ELSE "ok"
  /\ UNCHANGED <<userCanceled, deadlineFired, firstCause>>

Next == UserCancel \/ DeadlineFire \/ CatchCancel \/ StraightLineFinish
Spec == Init /\ [][Next]_vars

DeadlineNotMasked == (outcome /= "running" /\ firstCause = 2) => outcome = "deadline"
UserCancelNotMasked == (outcome /= "running" /\ firstCause = 1) => outcome /= "deadline"
====
