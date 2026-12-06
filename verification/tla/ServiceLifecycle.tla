--------------------------- MODULE ServiceLifecycle ---------------------------
(***************************************************************************)
(* Starting, stopping and remembering the local service in the desktop     *)
(* shell:                                                                  *)
(*   MainWindow.Service.cs  StartServiceAsync, StopServiceAsync,           *)
(*                          StartRequested (--start-service), RefreshAsync *)
(*   MainWindow.xaml.cs     Initialize (launch decision), QuitAsync,       *)
(*                          Provider_SelectionChanged (clears a failure)   *)
(*   EngineHost.cs          StartAsync / StopAsync, their SemaphoreSlim    *)
(*                          gate and the `starting` cancellation source    *)
(*   ServiceLaunch.cs       ShouldStart, AfterUpdateResume                 *)
(*                                                                         *)
(* All of this runs on the WPF dispatcher thread, so the code between two  *)
(* awaits is one atomic step. Calling an async method runs its synchronous *)
(* prefix in the caller's step: the UI actions below include it. The user, *)
(* the operating system and the engine act at any time and get no fairness.*)
(***************************************************************************)
EXTENDS Naturals, Sequences, TLC

CONSTANTS
    MaxLaunches,   \* model-checking bound on launches
    MaxStops,      \* model-checking bound on stop requests per launch
    StopGuard,     \* TRUE as in the code; FALSE drops `stops == stopRequests` (mutation check)
    QuitGuard      \* TRUE as in the code; FALSE drops `!quitting` (mutation check)

Callers == {"stop", "quit", "crash"}       \* callers of EngineHost.StopAsync
Users == {"start"} \cup Callers            \* EngineHost operations that take the gate
None == "none"

VARIABLES
    desired,          \* ServiceDesired in settings.dpapi: "unset" (null) | "on" (true) | "off" (false)
    launches,         \* number of launches so far
    app,              \* "down" | "up"
    busy, stopInProgress, quitting, stopRequests, failed,   \* MainWindow fields (failed: startFailure)
    startPc,          \* StartServiceAsync: "idle" | "awaiting" | "dialog" (modal error of a manual start)
    startManual, startStops,                               \* its `manual` argument and `stops` snapshot
    stopPc, quitPc, crashPc,                                \* StopServiceAsync, QuitAsync, RefreshAsync cleanup
    gate, waiting,    \* EngineHost gate owner (None if free) and its FIFO waiters
    host,             \* Users -> "idle" | "wait" | "booting" | "disposing" | "done"
    hostOk,           \* outcome of the last EngineHost.StartAsync
    token,            \* the `starting` source: None | "live" | "cancelled"
    running, ready,   \* EngineHost.IsRunning, EngineHost.IsReady
    intent,           \* ghost: the user's latest explicit choice, "none" | "run" | "stop"
    exitedRunning     \* ghost: QuitAsync finished while the engine was still running

vars == <<desired, launches, app, busy, stopInProgress, quitting, stopRequests, failed, startPc,
          startManual, startStops, stopPc, quitPc, crashPc, gate, waiting, host, hostOk, token,
          running, ready, intent, exitedRunning>>

TypeOK ==
    /\ desired \in {"unset", "on", "off"}
    /\ launches \in 0..MaxLaunches /\ app \in {"down", "up"}
    /\ startPc \in {"idle", "awaiting", "dialog"}
    /\ stopPc \in {"idle", "awaiting"} /\ quitPc \in {"idle", "awaiting"} /\ crashPc \in {"idle", "awaiting"}
    /\ gate \in Users \cup {None}
    /\ host \in [Users -> {"idle", "wait", "booting", "disposing", "done"}]
    /\ token \in {None, "live", "cancelled"}
    /\ stopRequests \in 0..MaxStops
    /\ intent \in {"none", "run", "stop"}

Init ==
    /\ desired = "unset" /\ launches = 0 /\ app = "down"
    /\ busy = FALSE /\ stopInProgress = FALSE /\ quitting = FALSE /\ stopRequests = 0 /\ failed = FALSE
    /\ startPc = "idle" /\ startManual = FALSE /\ startStops = 0
    /\ stopPc = "idle" /\ quitPc = "idle" /\ crashPc = "idle"
    /\ gate = None /\ waiting = <<>> /\ host = [u \in Users |-> "idle"] /\ hostOk = FALSE
    /\ token = None /\ running = FALSE /\ ready = FALSE
    /\ intent = "none" /\ exitedRunning = FALSE

\* SemaphoreSlim.Release: the slot passes to the first waiter, whose continuation runs later.
Release ==
    /\ gate' = IF waiting = <<>> THEN None ELSE Head(waiting)
    /\ waiting' = IF waiting = <<>> THEN waiting ELSE Tail(waiting)

(***************************************************************************)
(* EngineHost.StartAsync and StopAsync, from the point where the operation *)
(* holds the gate.                                                         *)
(***************************************************************************)

\* Already running, or the settings are invalid: nothing starts and the gate is released.
StartRefused ==
    /\ hostOk' = FALSE /\ host' = [host EXCEPT !["start"] = "done"]
    /\ Release
    /\ UNCHANGED <<token, running, ready>>

\* Not running and valid: create the `starting` source and begin the gateway (its listener exists
\* at once) or spawn the engine process, then await its startup.
StartBegins ==
    /\ ~running
    /\ token' = "live" /\ running' = TRUE
    /\ host' = [host EXCEPT !["start"] = "booting"]
    /\ gate' = "start" /\ UNCHANGED <<waiting, hostOk, ready>>

StartWithGate == StartRefused \/ StartBegins

\* The synchronous prefix of `await engine.StartAsync(settings)`.
CallStart ==
    IF gate = None /\ waiting = <<>>
    THEN StartRefused \/ StartBegins
    ELSE /\ waiting' = Append(waiting, "start") /\ host' = [host EXCEPT !["start"] = "wait"]
         /\ UNCHANGED <<gate, hostOk, token, running, ready>>

\* CleanupAsync with the gate: IsReady drops at once; a running gateway or process is disposed
\* asynchronously, otherwise the cleanup finishes in the same step.
StopWithGate(c) ==
    /\ ready' = FALSE
    /\ IF running
       THEN /\ running' = FALSE /\ host' = [host EXCEPT ![c] = "disposing"]
            /\ gate' = c /\ waiting' = waiting
       ELSE /\ host' = [host EXCEPT ![c] = "done"]
            /\ Release
            /\ UNCHANGED running

\* The synchronous prefix of `await engine.StopAsync()`: cancel a startup in progress, then take
\* the gate if it is free.
CallStop(c) ==
    /\ token' = IF token = "live" THEN "cancelled" ELSE token
    /\ IF gate = None /\ waiting = <<>>
       THEN StopWithGate(c)
       ELSE /\ waiting' = Append(waiting, c) /\ host' = [host EXCEPT ![c] = "wait"]
            /\ UNCHANGED <<gate, running, ready>>
    /\ UNCHANGED hostOk

UiFields == <<busy, stopInProgress, quitting, stopRequests, failed, startPc, startManual, startStops,
              stopPc, quitPc, crashPc>>
Rest == <<desired, launches, app, intent, exitedRunning>>

HostStartResume ==
    /\ host["start"] = "wait" /\ gate = "start"
    /\ StartWithGate
    /\ UNCHANGED <<UiFields, Rest>>

\* The awaited startup finishes: ready, failed (port in use, login error, the engine exited, the
\* 3-minute limit), or cancelled by StopAsync.
HostBooted ==
    /\ host["start"] = "booting"
    /\ \/ /\ token = "live" /\ running
          /\ ready' = TRUE /\ hostOk' = TRUE /\ token' = None
          /\ host' = [host EXCEPT !["start"] = "done"]
          /\ Release
          /\ UNCHANGED running
       \/ /\ ready' = FALSE /\ running' = FALSE /\ hostOk' = FALSE
          /\ host' = [host EXCEPT !["start"] = "disposing"]
          /\ UNCHANGED <<gate, waiting, token>>
    /\ UNCHANGED <<UiFields, Rest>>

HostStartDisposed ==
    /\ host["start"] = "disposing"
    /\ token' = None /\ host' = [host EXCEPT !["start"] = "done"]
    /\ Release
    /\ UNCHANGED <<hostOk, running, ready, UiFields, Rest>>

HostStopResume(c) ==
    /\ host[c] = "wait" /\ gate = c
    /\ StopWithGate(c)
    /\ UNCHANGED <<token, hostOk, UiFields, Rest>>

HostStopDisposed(c) ==
    /\ host[c] = "disposing"
    /\ host' = [host EXCEPT ![c] = "done"]
    /\ Release
    /\ UNCHANGED <<token, hostOk, running, ready, UiFields, Rest>>

(***************************************************************************)
(* MainWindow                                                              *)
(***************************************************************************)

CanStart == app = "up" /\ ~quitting /\ ~running /\ ~busy /\ ~stopInProgress /\ host["start"] = "idle"

StartFields(manual) ==
    /\ failed' = FALSE /\ startStops' = stopRequests /\ startManual' = manual
    /\ busy' = TRUE /\ startPc' = "awaiting"

\* "启动服务": the user asks for the service.
ClickStart ==
    /\ CanStart
    /\ StartFields(TRUE) /\ CallStart /\ intent' = "run"
    /\ UNCHANGED <<desired, launches, app, stopInProgress, quitting, stopRequests, stopPc, quitPc,
                   crashPc, exitedRunning>>

\* StartRequested: a later launch with --start-service signalled the running instance.
SignalStart ==
    /\ CanStart
    /\ StartFields(FALSE) /\ CallStart
    /\ UNCHANGED <<desired, launches, app, stopInProgress, quitting, stopRequests, stopPc, quitPc,
                   crashPc, intent, exitedRunning>>

\* The continuation after `await engine.StartAsync`. A manual success is remembered only if no stop
\* was requested meanwhile and the program is not quitting; failures of automatic starts show no dialog.
StartContinue ==
    /\ startPc = "awaiting" /\ host["start"] = "done"
    /\ host' = [host EXCEPT !["start"] = "idle"]
    /\ IF hostOk
       THEN /\ desired' = IF startManual /\ (startStops = stopRequests \/ ~StopGuard) /\ (~quitting \/ ~QuitGuard)
                            THEN "on" ELSE desired
            /\ busy' = FALSE /\ startPc' = "idle" /\ UNCHANGED failed
       ELSE IF ~quitting /\ ~stopInProgress /\ startStops = stopRequests
            THEN IF startManual
                 THEN /\ startPc' = "dialog" /\ UNCHANGED <<busy, failed, desired>>
                 ELSE /\ failed' = TRUE /\ busy' = FALSE /\ startPc' = "idle" /\ UNCHANGED desired
            ELSE /\ busy' = FALSE /\ startPc' = "idle" /\ UNCHANGED <<failed, desired>>
    /\ UNCHANGED <<launches, app, stopInProgress, quitting, stopRequests, startManual, startStops,
                   stopPc, quitPc, crashPc, gate, waiting, hostOk, token, running, ready, intent,
                   exitedRunning>>

\* The user dismisses the modal error of a failed manual start.
CloseDialog ==
    /\ startPc = "dialog"
    /\ busy' = FALSE /\ startPc' = "idle"
    /\ UNCHANGED <<desired, launches, app, stopInProgress, quitting, stopRequests, failed, startManual,
                   startStops, stopPc, quitPc, crashPc, gate, waiting, host, hostOk, token, running,
                   ready, intent, exitedRunning>>

\* "停止服务" from the command bar, the lock bar or the tray menu: remembered at once.
ClickStop ==
    /\ app = "up" /\ ~stopInProgress /\ stopRequests < MaxStops
    /\ stopInProgress' = TRUE /\ stopRequests' = stopRequests + 1 /\ failed' = FALSE
    /\ desired' = "off" /\ intent' = "stop" /\ stopPc' = "awaiting"
    /\ CallStop("stop")
    /\ UNCHANGED <<launches, app, busy, quitting, startPc, startManual, startStops, quitPc, crashPc,
                   exitedRunning>>

StopContinue ==
    /\ stopPc = "awaiting" /\ host["stop"] = "done"
    /\ host' = [host EXCEPT !["stop"] = "idle"] /\ stopInProgress' = FALSE /\ stopPc' = "idle"
    /\ UNCHANGED <<desired, launches, app, busy, quitting, stopRequests, failed, startPc, startManual,
                   startStops, quitPc, crashPc, gate, waiting, hostOk, token, running, ready, intent,
                   exitedRunning>>

\* Choosing another channel (Save refuses while the engine runs or a start or stop is in progress):
\* a failed start belonged to the previous channel, so the window shows stopped again.
SwitchChannel ==
    /\ app = "up" /\ ~running /\ ~busy /\ ~stopInProgress
    /\ failed' = FALSE
    /\ UNCHANGED <<desired, launches, app, busy, stopInProgress, quitting, stopRequests, startPc,
                   startManual, startStops, stopPc, quitPc, crashPc, gate, waiting, host, hostOk, token,
                   running, ready, intent, exitedRunning>>

\* "退出程序" from the sidebar or tray, or a prepared update: stop the service, then exit.
Quit ==
    /\ app = "up" /\ ~quitting
    /\ quitting' = TRUE /\ quitPc' = "awaiting"
    /\ CallStop("quit")
    /\ UNCHANGED <<desired, launches, app, busy, stopInProgress, stopRequests, failed, startPc,
                   startManual, startStops, stopPc, crashPc, intent, exitedRunning>>

Down ==   \* the process is gone; nothing volatile survives
    /\ app' = "down" /\ busy' = FALSE /\ stopInProgress' = FALSE /\ quitting' = FALSE
    /\ stopRequests' = 0 /\ failed' = FALSE /\ startPc' = "idle" /\ stopPc' = "idle"
    /\ quitPc' = "idle" /\ crashPc' = "idle" /\ gate' = None /\ waiting' = <<>>
    /\ host' = [u \in Users |-> "idle"] /\ hostOk' = FALSE /\ token' = None
    /\ running' = FALSE /\ ready' = FALSE

QuitContinue ==   \* tray and engine disposed, Application.Shutdown
    /\ quitPc = "awaiting" /\ host["quit"] = "done"
    /\ exitedRunning' = (exitedRunning \/ running)
    /\ Down
    /\ UNCHANGED <<desired, launches, startManual, startStops, intent>>

\* RefreshAsync (2-second timer): the engine exited on its own; clean up its runtime directory.
RefreshCleanup ==
    /\ app = "up" /\ ~quitting /\ crashPc = "idle" /\ ~busy /\ ~stopInProgress /\ ready /\ ~running
    /\ crashPc' = "awaiting"
    /\ CallStop("crash")
    /\ UNCHANGED <<desired, launches, app, busy, stopInProgress, quitting, stopRequests, failed,
                   startPc, startManual, startStops, stopPc, quitPc, intent, exitedRunning>>

CrashContinue ==
    /\ crashPc = "awaiting" /\ host["crash"] = "done"
    /\ crashPc' = "idle" /\ host' = [host EXCEPT !["crash"] = "idle"]
    /\ UNCHANGED <<desired, launches, app, busy, stopInProgress, quitting, stopRequests, failed,
                   startPc, startManual, startStops, stopPc, quitPc, gate, waiting, hostOk, token,
                   running, ready, intent, exitedRunning>>

(***************************************************************************)
(* Environment                                                             *)
(***************************************************************************)

\* The engine process exits on its own (crash, upstream login failure after startup).
EngineExits ==
    /\ app = "up" /\ running
    /\ running' = FALSE
    /\ UNCHANGED <<desired, launches, app, UiFields, gate, waiting, host, hostOk, token, ready, intent,
                   exitedRunning>>

\* Forced termination, logoff or shutdown. The Windows Job object ends the engine process with it.
Kill ==
    /\ app = "up"
    /\ Down
    /\ UNCHANGED <<desired, launches, startManual, startStops, intent, exitedRunning>>

\* A launch: Initialize records an update's resume for settings without a remembered state, then
\* starts automatically when asked to (--start-service), after an update of a running service, or
\* when the service was left running.
Launch ==
    /\ app = "down" /\ launches < MaxLaunches
    /\ app' = "up" /\ launches' = launches + 1
    /\ stopInProgress' = FALSE /\ quitting' = FALSE /\ stopRequests' = 0 /\ failed' = FALSE
    /\ stopPc' = "idle" /\ quitPc' = "idle" /\ crashPc' = "idle"
    /\ gate' = None /\ waiting' = <<>> /\ hostOk' = FALSE /\ ready' = FALSE
    /\ startManual' = FALSE /\ startStops' = 0
    /\ \E startArg, resume \in BOOLEAN :
        LET d == IF desired = "unset" /\ resume THEN "on" ELSE desired   \* AfterUpdateResume
            auto == startArg \/ resume \/ d = "on"                         \* ShouldStart
        IN  /\ desired' = d
            /\ busy' = auto
            /\ startPc' = IF auto THEN "awaiting" ELSE "idle"
            /\ host' = [u \in Users |-> IF u = "start" /\ auto THEN "booting" ELSE "idle"]
            /\ token' = IF auto THEN "live" ELSE None
            /\ running' = auto
            /\ gate' = IF auto THEN "start" ELSE None
    /\ UNCHANGED <<intent, exitedRunning>>

Internal ==
    \/ HostStartResume \/ HostBooted \/ HostStartDisposed
    \/ \E c \in Callers : HostStopResume(c) \/ HostStopDisposed(c)
    \/ StartContinue \/ StopContinue \/ QuitContinue \/ CrashContinue

External ==
    \/ ClickStart \/ SignalStart \/ CloseDialog \/ ClickStop \/ SwitchChannel \/ Quit \/ RefreshCleanup
    \/ EngineExits \/ Kill \/ Launch

Next == Internal \/ External

Fairness ==
    /\ WF_vars(HostStartResume) /\ WF_vars(HostBooted) /\ WF_vars(HostStartDisposed)
    /\ \A c \in Callers : WF_vars(HostStopResume(c)) /\ WF_vars(HostStopDisposed(c))
    /\ WF_vars(StartContinue) /\ WF_vars(StopContinue) /\ WF_vars(QuitContinue) /\ WF_vars(CrashContinue)

Spec == Init /\ [][Next]_vars /\ Fairness

-----------------------------------------------------------------------------
(* Properties *)

\* The gate is held exactly by the operation in its critical section, and waiters queue in order.
GateConsistent ==
    /\ \A u \in Users : host[u] \in {"booting", "disposing"} => gate = u
    /\ gate # None => host[gate] \in {"wait", "booting", "disposing"}
    /\ \A i \in DOMAIN waiting : host[waiting[i]] = "wait" /\ waiting[i] # gate

\* At most one EngineHost operation runs its body at a time.
OneEngineOperation ==
    \A u, v \in Users : (host[u] \in {"booting", "disposing"} /\ host[v] \in {"booting", "disposing"}) => u = v

BusyWhileStarting == busy <=> startPc # "idle"

\* "主动点击停止服务后下次不再自动拉起": a stop is remembered, and no start that overlapped it,
\* automatic start, update or relaunch overwrites it.
StopRemembered == intent = "stop" => desired = "off"

\* Quitting stops the service: the program never exits while the engine still runs.
NoEngineAfterQuit == ~exitedRunning

\* Automatic starts never interrupt with a dialog.
NoDialogForAutomaticStart == startPc = "dialog" => startManual

\* Quitting is not stopping: while quitting, the remembered state changes only by an explicit stop.
QuitKeepsDesired == [][quitting /\ desired' # desired => intent' = "stop"]_vars

\* The remembered state changes only by a stop, a manual start's continuation, or at launch.
OnlyDesignedWrites ==
    [][desired' # desired => (intent' = "stop" \/ (startPc = "awaiting" /\ startManual) \/ app = "down")]_vars

\* Every stop, start and quit finishes.
StopFinishes == stopPc = "awaiting" ~> stopPc = "idle"
StartFinishes == startPc = "awaiting" ~> startPc # "awaiting"
QuitFinishes == quitting ~> app = "down"

=============================================================================
