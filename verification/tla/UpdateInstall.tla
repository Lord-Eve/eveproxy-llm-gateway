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
(*                                                                         *)
(* The files are those of the staged components (the app always, the      *)
(* private runtime and the engine only when their installed files differ   *)
(* from the release, UpdateManifest.Needed); unchanged components are not  *)
(* staged and never touched. With a staged runtime, the installed runtime  *)
(* files it lacks (Stale: another .NET patch's folders, possibly a higher  *)
(* one that the application host would prefer) are backed up and deleted  *)
(* in the same transaction, before the new desktop starts.                 *)
(* Files are abstracted to their version. Every file operation may fail    *)
(* (a lock that outlasts the retry window, a read-only file, a full disk). *)
(* With UserMayLaunch the user can start the program by hand while the     *)
(* updater works (see UpdateInstallUserLaunch.cfg). PruneAfterConfirm is   *)
(* the rejected design that deletes the stale runtime only after `ready`   *)
(* (see UpdateInstallLatePrune.cfg).                                       *)
(***************************************************************************)
EXTENDS Naturals, Sequences, FiniteSets, TLC

CONSTANTS
    Existing,       \* staged files that the installed version already has
    Added,          \* staged files that only the new version has
    Stale,          \* installed runtime files that the staged runtime lacks
    UserMayLaunch,  \* the user may start the installed program during the update
    PruneAfterConfirm  \* rejected design: delete Stale only after the new desktop is ready

Files == Existing \cup Added \cup Stale
Original(f) == IF f \in Added THEN "absent" ELSE "old"
\* What the new version consists of: every staged file new, every stale runtime file gone.
Target(f) == IF f \in Stale THEN "absent" ELSE "new"
\* The files InstallAsync backs up and changes before the restart.
Transaction == IF PruneAfterConfirm THEN Existing \cup Added ELSE Files

\* A fixed replacement order (the order of the staged directory scan).
RECURSIVE SeqOf(_)
SeqOf(S) == IF S = {} THEN <<>> ELSE LET x == CHOOSE x \in S : TRUE IN <<x>> \o SeqOf(S \ {x})

Reverse(s) == [i \in 1..Len(s) |-> s[Len(s) - i + 1]]

VARIABLES
    old,        \* old desktop: "running" | "exited" | "hung" | "restarted"
    newApp,     \* new desktop: "none" | "starting" | "ready" | "dead"
    manual,     \* a desktop the user started by hand: "none" | "running"
    upd,        \* updater: "waitParent" | "backup" | "replace" | "restart" | "waitReady"
                \*          | "rollback" | "prune" | "done"
    disk,       \* file -> "old" | "new" | "absent" in the installation directory
    backup,     \* file -> "none" | "old" in session\backup
    pendingBackup,  \* files still to back up
    todo,       \* files still to replace or delete, in order
    touched,    \* files replaced so far, in order
    undo,       \* files still to roll back, in reverse order
    rollbackFailed,
    markers,    \* session markers written: subset of {"ready", "complete", "failed"}
    mayRestart, \* the updater got past the wait for the old desktop
    pendingPrune \* with PruneAfterConfirm: stale files not yet deleted after `ready`

vars == <<old, newApp, manual, upd, disk, backup, pendingBackup, todo, touched, undo, rollbackFailed,
          markers, mayRestart, pendingPrune>>

TypeOK ==
    /\ old \in {"running", "exited", "hung", "restarted"}
    /\ newApp \in {"none", "starting", "ready", "dead"}
    /\ manual \in {"none", "running"}
    /\ upd \in {"waitParent", "backup", "replace", "restart", "waitReady", "rollback", "prune", "done"}
    /\ disk \in [Files -> {"old", "new", "absent"}]
    /\ backup \in [Files -> {"none", "old"}]
    /\ markers \subseteq {"ready", "complete", "failed"}
    /\ pendingPrune \subseteq Stale

Init ==
    /\ old = "running" /\ newApp = "none" /\ manual = "none" /\ upd = "waitParent"
    /\ disk = [f \in Files |-> Original(f)]
    /\ backup = [f \in Files |-> "none"]
    /\ pendingBackup = Transaction \ Added
    /\ todo = SeqOf(Transaction)
    /\ touched = <<>> /\ undo = <<>>
    /\ rollbackFailed = FALSE /\ markers = {} /\ mayRestart = FALSE
    /\ pendingPrune = IF PruneAfterConfirm THEN Stale ELSE {}

(***************************************************************************)
(* Old desktop                                                             *)
(***************************************************************************)

\* QuitAsync stops the service and the process exits; the Job object ends the engine with it.
OldExits ==
    /\ old = "running"
    /\ old' = "exited"
    /\ UNCHANGED <<newApp, manual, upd, disk, backup, pendingBackup, todo, touched, undo,
                   rollbackFailed, markers, mayRestart>>
    /\ UNCHANGED pendingPrune

\* The old desktop does not exit within the updater's 90-second wait.
OldHangs ==
    /\ old = "running"
    /\ old' = "hung"
    /\ UNCHANGED <<newApp, manual, upd, disk, backup, pendingBackup, todo, touched, undo,
                   rollbackFailed, markers, mayRestart>>
    /\ UNCHANGED pendingPrune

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
    /\ UNCHANGED pendingPrune

ParentTimeout ==   \* OperationCanceledException: no restart, the old desktop is still there
    /\ upd = "waitParent" /\ old = "hung"
    /\ Fail(FALSE)
    /\ UNCHANGED <<newApp, manual, disk, backup, pendingBackup, todo, touched, undo, rollbackFailed, mayRestart>>
    /\ UNCHANGED pendingPrune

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
    /\ UNCHANGED pendingPrune

BackupDone ==
    /\ upd = "backup" /\ pendingBackup = {}
    /\ upd' = "replace"
    /\ UNCHANGED <<old, newApp, manual, disk, backup, pendingBackup, todo, touched, undo, rollbackFailed, markers, mayRestart>>
    /\ UNCHANGED pendingPrune

StartRollback ==
    /\ upd' = "rollback" /\ undo' = Reverse(touched)

\* Replace the next file by renaming a fresh copy over it, or delete the next stale runtime file: the
\* file is either as before or as in the new version, never partial. A program the user started by
\* hand keeps its files open, so replacing or deleting them fails.
ReplaceFile ==
    /\ upd = "replace" /\ todo # <<>>
    /\ LET f == Head(todo) IN
        \/ /\ manual = "none"
           /\ disk' = [disk EXCEPT ![f] = Target(f)]
           /\ todo' = Tail(todo) /\ touched' = Append(touched, f)
           /\ UNCHANGED <<upd, undo>>
        \/ /\ StartRollback
           /\ UNCHANGED <<disk, todo, touched>>
    /\ UNCHANGED <<old, newApp, manual, backup, pendingBackup, rollbackFailed, markers, mayRestart>>
    /\ UNCHANGED pendingPrune

ReplaceDone ==
    /\ upd = "replace" /\ todo = <<>>
    /\ upd' = "restart"
    /\ UNCHANGED <<old, newApp, manual, disk, backup, pendingBackup, todo, touched, undo, rollbackFailed, markers, mayRestart>>
    /\ UNCHANGED pendingPrune

\* Start the new desktop with --update-session; Process.Start may fail.
Restart ==
    /\ upd = "restart"
    /\ \/ /\ newApp' = "starting" /\ upd' = "waitReady" /\ UNCHANGED undo
       \/ /\ StartRollback /\ UNCHANGED newApp
    /\ UNCHANGED <<old, manual, disk, backup, pendingBackup, todo, touched, rollbackFailed, markers, mayRestart>>
    /\ UNCHANGED pendingPrune

\* Readiness confirmed: InstallAsync returns.
Confirmed ==
    /\ upd = "waitReady" /\ "ready" \in markers
    /\ upd' = "prune"
    /\ UNCHANGED <<old, newApp, manual, disk, backup, pendingBackup, todo, touched, undo, rollbackFailed,
                   markers, mayRestart, pendingPrune>>

\* Only with PruneAfterConfirm: delete a stale runtime file now, best effort.
PruneFile ==
    /\ upd = "prune"
    /\ \E s \in pendingPrune :
        /\ pendingPrune' = pendingPrune \ {s}
        /\ \/ disk' = [disk EXCEPT ![s] = "absent"]
           \/ UNCHANGED disk
    /\ UNCHANGED <<old, newApp, manual, upd, backup, pendingBackup, todo, touched, undo, rollbackFailed,
                   markers, mayRestart>>

\* The update is complete; staged files and backups are deleted.
Complete ==
    /\ upd = "prune" /\ pendingPrune = {}
    /\ markers' = markers \cup {"complete"}
    /\ backup' = [f \in Files |-> "none"]
    /\ upd' = "done"
    /\ UNCHANGED <<old, newApp, manual, disk, pendingBackup, todo, touched, undo, rollbackFailed, mayRestart,
                   pendingPrune>>

\* The new desktop exited, or did not confirm within 45 s and is killed: roll back.
NotReady ==
    /\ upd = "waitReady" /\ "ready" \notin markers /\ newApp \in {"starting", "dead"}
    /\ newApp' = "dead"
    /\ StartRollback
    /\ UNCHANGED <<old, manual, disk, backup, pendingBackup, todo, touched, rollbackFailed, markers, mayRestart>>
    /\ UNCHANGED pendingPrune

\* Undo one change, newest first: restore the backup (a replaced or deleted file), or delete a file the
\* update added.
RollbackFile ==
    /\ upd = "rollback" /\ undo # <<>>
    /\ LET f == Head(undo) IN
        \/ /\ manual = "none"
           /\ disk' = [disk EXCEPT ![f] = IF f \in Added THEN "absent" ELSE backup[f]]
           /\ UNCHANGED rollbackFailed
        \/ /\ rollbackFailed' = TRUE
           /\ UNCHANGED disk
    /\ undo' = Tail(undo)
    /\ UNCHANGED <<old, newApp, manual, upd, backup, pendingBackup, todo, touched, markers, mayRestart>>
    /\ UNCHANGED pendingPrune

\* The rollback is over. If every file was restored, the original exception is rethrown and the
\* old desktop restarted; if any restore failed, an AggregateException asks the user to recover
\* from the backup, without restarting.
RollbackDone ==
    /\ upd = "rollback" /\ undo = <<>>
    /\ Fail(mayRestart /\ ~rollbackFailed)
    /\ UNCHANGED <<newApp, manual, disk, backup, pendingBackup, todo, touched, undo, rollbackFailed, mayRestart>>
    /\ UNCHANGED pendingPrune

(***************************************************************************)
(* New desktop                                                             *)
(***************************************************************************)

\* ConfirmRestart: plan version and directory match; `ready` is written. The single-instance mutex is
\* free unless the user started the program by hand.
NewReady ==
    /\ newApp = "starting" /\ manual = "none"
    /\ newApp' = "ready" /\ markers' = markers \cup {"ready"}
    /\ UNCHANGED <<old, manual, upd, disk, backup, pendingBackup, todo, touched, undo, rollbackFailed, mayRestart>>
    /\ UNCHANGED pendingPrune

\* Initialization fails (settings unreadable, version mismatch, mutex held): the process exits.
NewDies ==
    /\ newApp = "starting"
    /\ newApp' = "dead"
    /\ UNCHANGED <<old, manual, upd, disk, backup, pendingBackup, todo, touched, undo, rollbackFailed, markers, mayRestart>>
    /\ UNCHANGED pendingPrune

(***************************************************************************)
(* User                                                                    *)
(***************************************************************************)

\* Double-clicking DeepSeekDesktop.exe while no desktop runs: it starts from whatever is on disk.
UserLaunch ==
    /\ UserMayLaunch
    /\ manual = "none" /\ old = "exited" /\ newApp \in {"none", "dead"} /\ upd # "done"
    /\ manual' = "running"
    /\ UNCHANGED <<old, newApp, upd, disk, backup, pendingBackup, todo, touched, undo, rollbackFailed, markers, mayRestart>>
    /\ UNCHANGED pendingPrune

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

\* The new version: every staged file new and no stale runtime file left, so the application host can
\* only pick the staged runtime. The old version: every file as before, its runtime complete.
AllNew == \A f \in Files : disk[f] = Target(f)
AllOriginal == \A f \in Files : disk[f] = Original(f)

\* Nothing is touched while the old desktop may still be running.
UntouchedWhileOldRuns == old \in {"running", "hung"} => AllOriginal

\* Every original that has been overwritten or deleted is in the backup, until the update is confirmed.
OriginalsRecoverable ==
    "complete" \notin markers => \A f \in Existing \cup Stale : disk[f] # "old" => backup[f] = "old"

\* The updater only ever starts a desktop on a consistent installation: the new desktop on exactly
\* the new files (so `ready` confirms the staged runtime), a restarted old desktop on all-original files.
ConsistentWhenStarted ==
    /\ newApp \in {"starting", "ready"} => AllNew
    /\ old = "restarted" => AllOriginal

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
        \/ "failed" \in markers /\ rollbackFailed /\ \A f \in Existing \cup Stale : disk[f] = "old" \/ backup[f] = "old"

\* A hand-started program runs only on a consistent installation (violated when the user starts
\* the program while files are being replaced; see UpdateInstallUserLaunch.cfg).
HandStartConsistent == manual = "running" => AllNew \/ AllOriginal

UpdaterFinishes == <>(upd = "done")

=============================================================================
