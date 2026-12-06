---------------------------- MODULE UpdateInstall ----------------------------
(***************************************************************************)
(* The in-app update across three processes.                               *)
(*                                                                         *)
(*   old desktop  MainWindow.Updates.cs: after UpdateService.PrepareAsync    *)
(*                verified and staged the package, it launches the staged  *)
(*                updater and quits (QuitAsync).                           *)
(*   updater      DeepSeekDesktop.Updater/Program.cs: waits up to 90 s for *)
(*                the old desktop, then UpdatePackage.InstallAsync backs up *)
(*                every file it will overwrite, replaces the package files *)
(*                one by one (atomic rename after lock retries), starts    *)
(*                the new desktop and waits up to 45 s for its `ready`     *)
(*                marker. On failure it rolls back in reverse order and    *)
(*                restarts the old desktop, unless the rollback itself     *)
(*                failed (AggregateException).                             *)
(*   new desktop  UpdateService.ConfirmRestart writes `ready` once the      *)
(*                plan matches its own version and directory.              *)
(*   updater      after `ready`, UpdatePackage.PruneRuntime deletes the     *)
(*                private-runtime files the new runtime does not have      *)
(*                (best effort), then writes `complete`.                   *)
(*                                                                         *)
(* Files are the files of the staged components: the app always, the       *)
(* private runtime and the engine only when their installed files differ   *)
(* from the release (UpdateManifest.Needed). Unchanged components are not  *)
(* staged and never touched, so they do not appear here. Stale files are   *)
(* the previous runtime's files that the new runtime lacks (an earlier     *)
(* .NET patch folder): the old desktop needs them, the new one does not.   *)
(* Files are abstracted to their version. Every file operation may fail    *)
(* (a lock that outlasts the retry window, a read-only file, a full disk). *)
(* With UserMayLaunch the user can start the program by hand while the     *)
(* updater works (see UpdateInstallUserLaunch.cfg); with PruneEarly the    *)
(* stale runtime is pruned while files are replaced instead of after the   *)
(* confirmation (see UpdateInstallEarlyPrune.cfg).                         *)
(***************************************************************************)
EXTENDS Naturals, Sequences, FiniteSets, TLC

CONSTANTS
    Existing,       \* staged files that the installed version already has
    Added,          \* staged files that only the new version has
    Stale,          \* installed runtime files that only the old version uses
    UserMayLaunch,  \* the user may start the installed program during the update
    PruneEarly      \* a design that prunes the stale runtime before the confirmation

Files == Existing \cup Added
Original(f) == IF f \in Existing THEN "old" ELSE "absent"

\* A fixed replacement order (the order of the staged directory scan).
RECURSIVE SeqOf(_)
SeqOf(S) == IF S = {} THEN <<>> ELSE LET x == CHOOSE x \in S : TRUE IN <<x>> \o SeqOf(S \ {x})

Reverse(s) == [i \in 1..Len(s) |-> s[Len(s) - i + 1]]

VARIABLES
    old,        \* old desktop: "running" | "exited" | "hung" | "restarted"
    newApp,     \* new desktop: "none" | "starting" | "ready" | "dead"
    manual,     \* a desktop the user started by hand: "none" | "running"
    upd,        \* updater: "waitParent" | "backup" | "replace" | "restart" | "waitReady"
                \*          | "rollback" | "done"
    disk,       \* file -> "old" | "new" | "absent" in the installation directory
    backup,     \* file -> "none" | "old" in session\backup
    pendingBackup,  \* files still to back up
    todo,       \* files still to replace, in order
    touched,    \* files replaced so far, in order
    undo,       \* files still to roll back, in reverse order
    rollbackFailed,
    markers,    \* session markers written: subset of {"ready", "complete", "failed"}
    mayRestart, \* the updater got past the wait for the old desktop
    stale,      \* stale runtime file -> "present" | "absent"
    pendingPrune \* stale files PruneRuntime has not visited yet

vars == <<old, newApp, manual, upd, disk, backup, pendingBackup, todo, touched, undo, rollbackFailed,
          markers, mayRestart, stale, pendingPrune>>
pruneVars == <<stale, pendingPrune>>

TypeOK ==
    /\ old \in {"running", "exited", "hung", "restarted"}
    /\ newApp \in {"none", "starting", "ready", "dead"}
    /\ manual \in {"none", "running"}
    /\ upd \in {"waitParent", "backup", "replace", "restart", "waitReady", "rollback", "prune", "done"}
    /\ disk \in [Files -> {"old", "new", "absent"}]
    /\ backup \in [Files -> {"none", "old"}]
    /\ markers \subseteq {"ready", "complete", "failed"}
    /\ stale \in [Stale -> {"present", "absent"}]
    /\ pendingPrune \subseteq Stale

Init ==
    /\ old = "running" /\ newApp = "none" /\ manual = "none" /\ upd = "waitParent"
    /\ disk = [f \in Files |-> Original(f)]
    /\ backup = [f \in Files |-> "none"]
    /\ pendingBackup = Existing
    /\ todo = SeqOf(Files)
    /\ touched = <<>> /\ undo = <<>>
    /\ rollbackFailed = FALSE /\ markers = {} /\ mayRestart = FALSE
    /\ stale = [s \in Stale |-> "present"] /\ pendingPrune = Stale

(***************************************************************************)
(* Old desktop                                                             *)
(***************************************************************************)

\* QuitAsync stops the service and the process exits; the Job object ends the engine with it.
OldExits ==
    /\ old = "running"
    /\ old' = "exited"
    /\ UNCHANGED <<newApp, manual, upd, disk, backup, pendingBackup, todo, touched, undo,
                   rollbackFailed, markers, mayRestart>>
    /\ UNCHANGED pruneVars

\* The old desktop does not exit within the updater's 90-second wait.
OldHangs ==
    /\ old = "running"
    /\ old' = "hung"
    /\ UNCHANGED <<newApp, manual, upd, disk, backup, pendingBackup, todo, touched, undo,
                   rollbackFailed, markers, mayRestart>>
    /\ UNCHANGED pruneVars

(***************************************************************************)
(* Updater                                                                 *)
(***************************************************************************)

Fail(restartOld) ==   \* the updater's catch block
    /\ markers' = markers \cup {"failed"}
    /\ old' = IF restartOld THEN "restarted" ELSE old
    /\ upd' = "done"

\* "A failed or slow shutdown must leave the installed files untouched."
ParentGone ==
    /\ upd = "waitParent" /\ old = "exited"
    /\ upd' = "backup" /\ mayRestart' = TRUE
    /\ UNCHANGED <<old, newApp, manual, disk, backup, pendingBackup, todo, touched, undo, rollbackFailed, markers>>
    /\ UNCHANGED pruneVars

ParentTimeout ==   \* OperationCanceledException: no restart, the old desktop is still there
    /\ upd = "waitParent" /\ old = "hung"
    /\ Fail(FALSE)
    /\ UNCHANGED <<newApp, manual, disk, backup, pendingBackup, todo, touched, undo, rollbackFailed, mayRestart>>
    /\ UNCHANGED pruneVars

\* Copy one file that will be overwritten into the backup. A failure here happens before any
\* replacement: nothing to roll back, and the unchanged old desktop is restarted.
BackupFile ==
    /\ upd = "backup" /\ pendingBackup # {}
    /\ \E f \in pendingBackup :
        \/ /\ backup' = [backup EXCEPT ![f] = disk[f]]
           /\ pendingBackup' = pendingBackup \ {f}
           /\ UNCHANGED <<old, upd, markers>>
        \/ /\ Fail(TRUE)
           /\ UNCHANGED <<backup, pendingBackup>>
    /\ UNCHANGED <<newApp, manual, disk, todo, touched, undo, rollbackFailed, mayRestart>>
    /\ UNCHANGED pruneVars

BackupDone ==
    /\ upd = "backup" /\ pendingBackup = {}
    /\ upd' = "replace"
    /\ UNCHANGED <<old, newApp, manual, disk, backup, pendingBackup, todo, touched, undo, rollbackFailed, markers, mayRestart>>
    /\ UNCHANGED pruneVars

StartRollback ==
    /\ upd' = "rollback" /\ undo' = Reverse(touched)

\* Replace the next file by renaming a fresh copy over it: the file is either old or new, never
\* partial. A program the user started by hand keeps its files open, so replacing them fails.
ReplaceFile ==
    /\ upd = "replace" /\ todo # <<>>
    /\ LET f == Head(todo) IN
        \/ /\ manual = "none"
           /\ disk' = [disk EXCEPT ![f] = "new"]
           /\ todo' = Tail(todo) /\ touched' = Append(touched, f)
           /\ UNCHANGED <<upd, undo>>
        \/ /\ StartRollback
           /\ UNCHANGED <<disk, todo, touched>>
    /\ UNCHANGED <<old, newApp, manual, backup, pendingBackup, rollbackFailed, markers, mayRestart>>
    /\ UNCHANGED pruneVars

ReplaceDone ==
    /\ upd = "replace" /\ todo = <<>>
    /\ upd' = "restart"
    /\ UNCHANGED <<old, newApp, manual, disk, backup, pendingBackup, todo, touched, undo, rollbackFailed, markers, mayRestart>>
    /\ UNCHANGED pruneVars

\* Start the new desktop with --update-session; Process.Start may fail.
Restart ==
    /\ upd = "restart"
    /\ \/ /\ newApp' = "starting" /\ upd' = "waitReady" /\ UNCHANGED undo
       \/ /\ StartRollback /\ UNCHANGED newApp
    /\ UNCHANGED <<old, manual, disk, backup, pendingBackup, todo, touched, rollbackFailed, markers, mayRestart>>
    /\ UNCHANGED pruneVars

\* Readiness confirmed: InstallAsync returns and the old version can no longer be restored.
Confirmed ==
    /\ upd = "waitReady" /\ "ready" \in markers
    /\ upd' = "prune"
    /\ UNCHANGED <<old, newApp, manual, disk, backup, pendingBackup, todo, touched, undo, rollbackFailed,
                   markers, mayRestart, stale, pendingPrune>>

\* PruneRuntime deletes one stale runtime file; a file that cannot be deleted stays. A design with
\* PruneEarly would already do this while the files are being replaced.
PruneFile ==
    /\ \/ upd = "prune"
       \/ PruneEarly /\ upd = "replace"
    /\ \E s \in pendingPrune :
        /\ pendingPrune' = pendingPrune \ {s}
        /\ \/ stale' = [stale EXCEPT ![s] = "absent"]
           \/ UNCHANGED stale
    /\ UNCHANGED <<old, newApp, manual, upd, disk, backup, pendingBackup, todo, touched, undo, rollbackFailed,
                   markers, mayRestart>>

\* Pruning is over: the update is complete; staged files and backups are deleted.
Complete ==
    /\ upd = "prune" /\ pendingPrune = {}
    /\ markers' = markers \cup {"complete"}
    /\ backup' = [f \in Files |-> "none"]
    /\ upd' = "done"
    /\ UNCHANGED <<old, newApp, manual, disk, pendingBackup, todo, touched, undo, rollbackFailed, mayRestart,
                   stale, pendingPrune>>

\* The new desktop exited, or did not confirm within 45 s and is killed: roll back.
NotReady ==
    /\ upd = "waitReady" /\ "ready" \notin markers /\ newApp \in {"starting", "dead"}
    /\ newApp' = "dead"
    /\ StartRollback
    /\ UNCHANGED <<old, manual, disk, backup, pendingBackup, todo, touched, rollbackFailed, markers, mayRestart>>
    /\ UNCHANGED pruneVars

\* Undo one replacement, newest first: restore the backup, or delete a file the update added.
RollbackFile ==
    /\ upd = "rollback" /\ undo # <<>>
    /\ LET f == Head(undo) IN
        \/ /\ manual = "none"
           /\ disk' = [disk EXCEPT ![f] = IF f \in Existing THEN backup[f] ELSE "absent"]
           /\ UNCHANGED rollbackFailed
        \/ /\ rollbackFailed' = TRUE
           /\ UNCHANGED disk
    /\ undo' = Tail(undo)
    /\ UNCHANGED <<old, newApp, manual, upd, backup, pendingBackup, todo, touched, markers, mayRestart>>
    /\ UNCHANGED pruneVars

\* The rollback is over. If every file was restored, the original exception is rethrown and the
\* old desktop restarted; if any restore failed, an AggregateException asks the user to recover
\* from the backup, without restarting.
RollbackDone ==
    /\ upd = "rollback" /\ undo = <<>>
    /\ Fail(mayRestart /\ ~rollbackFailed)
    /\ UNCHANGED <<newApp, manual, disk, backup, pendingBackup, todo, touched, undo, rollbackFailed, mayRestart>>
    /\ UNCHANGED pruneVars

(***************************************************************************)
(* New desktop                                                             *)
(***************************************************************************)

\* ConfirmRestart: plan version and directory match; `ready` is written. The single-instance mutex is
\* free unless the user started the program by hand.
NewReady ==
    /\ newApp = "starting" /\ manual = "none"
    /\ newApp' = "ready" /\ markers' = markers \cup {"ready"}
    /\ UNCHANGED <<old, manual, upd, disk, backup, pendingBackup, todo, touched, undo, rollbackFailed, mayRestart>>
    /\ UNCHANGED pruneVars

\* Initialization fails (settings unreadable, version mismatch, mutex held): the process exits.
NewDies ==
    /\ newApp = "starting"
    /\ newApp' = "dead"
    /\ UNCHANGED <<old, manual, upd, disk, backup, pendingBackup, todo, touched, undo, rollbackFailed, markers, mayRestart>>
    /\ UNCHANGED pruneVars

(***************************************************************************)
(* User                                                                    *)
(***************************************************************************)

\* Double-clicking DeepSeekDesktop.exe while no desktop runs: it starts from whatever is on disk.
UserLaunch ==
    /\ UserMayLaunch
    /\ manual = "none" /\ old = "exited" /\ newApp \in {"none", "dead"} /\ upd # "done"
    /\ manual' = "running"
    /\ UNCHANGED <<old, newApp, upd, disk, backup, pendingBackup, todo, touched, undo, rollbackFailed, markers, mayRestart>>
    /\ UNCHANGED pruneVars

Next ==
    \/ OldExits \/ OldHangs
    \/ ParentGone \/ ParentTimeout \/ BackupFile \/ BackupDone \/ ReplaceFile \/ ReplaceDone \/ Restart
    \/ Confirmed \/ PruneFile \/ Complete \/ NotReady \/ RollbackFile \/ RollbackDone
    \/ NewReady \/ NewDies \/ UserLaunch

Fairness ==
    /\ WF_vars(ParentGone) /\ WF_vars(ParentTimeout) /\ WF_vars(BackupFile) /\ WF_vars(BackupDone)
    /\ WF_vars(ReplaceFile) /\ WF_vars(ReplaceDone) /\ WF_vars(Restart) /\ WF_vars(Confirmed)
    /\ WF_vars(PruneFile) /\ WF_vars(Complete)
    /\ WF_vars(NotReady) /\ WF_vars(RollbackFile) /\ WF_vars(RollbackDone)
    /\ WF_vars(OldExits \/ OldHangs)

Spec == Init /\ [][Next]_vars /\ Fairness

-----------------------------------------------------------------------------
(* Properties *)

\* The new version needs every staged file new; the old version also needs its whole runtime.
AllNew == \A f \in Files : disk[f] = "new"
AllOriginal == (\A f \in Files : disk[f] = Original(f)) /\ \A s \in Stale : stale[s] = "present"

\* Nothing is touched while the old desktop may still be running.
UntouchedWhileOldRuns == old \in {"running", "hung"} => AllOriginal

\* Every original that has been overwritten is in the backup, until the update is confirmed.
OriginalsRecoverable ==
    "complete" \notin markers => \A f \in Existing : disk[f] # "old" => backup[f] = "old"

\* The updater only ever starts a desktop on a consistent installation: the new desktop on all-new
\* files, a restarted old desktop on all-original files.
ConsistentWhenStarted ==
    /\ newApp \in {"starting", "ready"} => AllNew
    /\ old = "restarted" => AllOriginal

\* The old runtime stays until the new version has confirmed its start.
StaleKeptUntilConfirmed == (\E s \in Stale : stale[s] = "absent") => "ready" \in markers

\* No two desktops of the update run at once.
OneDesktop == ~(old \in {"running", "hung", "restarted"} /\ newApp \in {"starting", "ready"})

\* `complete` means the new version confirmed it is running on a fully replaced installation.
CompleteMeansConfirmed == "complete" \in markers => "ready" \in markers /\ AllNew

\* When the updater finishes, the installation is all new (complete), all original, or, after a
\* failed rollback, every original that is not on disk is still in the backup.
Outcome ==
    upd = "done" =>
        \/ "complete" \in markers /\ AllNew
        \/ "failed" \in markers /\ AllOriginal
        \/ "failed" \in markers /\ rollbackFailed /\ \A f \in Existing : disk[f] = "old" \/ backup[f] = "old"

\* A hand-started program runs only on a consistent installation (violated when the user starts
\* the program while files are being replaced; see UpdateInstallUserLaunch.cfg).
HandStartConsistent == manual = "running" => AllNew \/ AllOriginal

UpdaterFinishes == <>(upd = "done")

=============================================================================
