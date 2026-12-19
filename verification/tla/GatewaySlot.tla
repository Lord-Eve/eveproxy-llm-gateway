---------------------------- MODULE GatewaySlot ----------------------------
(***************************************************************************)
(* Single-slot gateway admission, queue, hourly quota and auth-denial      *)
(* lockout in:                                                             *)
(*   BuddyGateway.cs   (PostGateAuthCheck = TRUE,  SupportsExitBlock = FALSE) *)
(*   DeepAiGateway.cs  (PostGateAuthCheck = TRUE,  SupportsExitBlock = TRUE)  *)
(*   GrokGateway.cs    (PostGateAuthCheck = FALSE, SupportsExitBlock = FALSE) *)
(*                                                                         *)
(* Concurrent requests check `state == 3` before acquiring `gate`          *)
(* (SemaphoreSlim(1,1)). When PostGateAuthCheck = FALSE (GrokGateway.cs    *)
(* lines 51-57), a request already queued behind a failing 401 request     *)
(* enters the gate after `state` became 3, overwrites `state` to 1, calls  *)
(* upstream again, and on cancellation or 502 overwrites `state` to 0 or 2 *)
(* — erasing the auth-invalid lockout.                                     *)
(***************************************************************************)
EXTENDS Naturals, FiniteSets, Sequences, TLC

CONSTANTS
    Requests,          \* concurrent client requests
    MaxWaiting,        \* queue capacity (8 in code, bounded smaller for TLC)
    Quota,             \* HourlyQuota per window
    Window,            \* quota window in ticks
    MaxTime,           \* time bound
    PostGateAuthCheck, \* TRUE: BuddyGateway & DeepAiGateway; FALSE: GrokGateway
    SupportsExitBlock  \* TRUE: DeepAiGateway (state = 4 on not_available)

None == "none"

VARIABLES
    now,
    pc,               \* r -> idle | queued | holding | sending | done | rejected | failed | aborted
    waiting,          \* count of queued requests (Interlocked waiting)
    gate,             \* request holding SemaphoreSlim(1,1), or None
    state,            \* 0 idle, 1 busy, 2 error, 3 invalid auth, 4 exit blocked
    starts,           \* sequence of ticks when upstream calls were started
    everInvalid,      \* ghost: upstream has returned 401/403 (state became 3)
    sentAfterInvalid, \* ghost: a request was sent upstream after everInvalid
    clearedInvalid    \* ghost: state left 3 after everInvalid

vars == <<now, pc, waiting, gate, state, starts, everInvalid, sentAfterInvalid, clearedInvalid>>

TypeOK ==
    /\ now \in 0..MaxTime
    /\ pc \in [Requests -> {"idle", "queued", "holding", "sending", "done", "rejected", "failed", "aborted"}]
    /\ waiting \in 0..MaxWaiting
    /\ gate \in Requests \cup {None}
    /\ state \in 0..4
    /\ everInvalid \in BOOLEAN
    /\ sentAfterInvalid \in BOOLEAN
    /\ clearedInvalid \in BOOLEAN

Init ==
    /\ now = 0
    /\ pc = [r \in Requests |-> "idle"]
    /\ waiting = 0
    /\ gate = None
    /\ state = 0
    /\ starts = <<>>
    /\ everInvalid = FALSE
    /\ sentAfterInvalid = FALSE
    /\ clearedInvalid = FALSE

RecentStarts == Cardinality({i \in DOMAIN starts : starts[i] + Window > now})

\* Pre-gate check (state == 3) and queue admission (Interlocked.Increment(ref waiting) > MaxWaiting).
Arrive(r) ==
    /\ pc[r] = "idle"
    /\ IF state = 3
       THEN /\ pc' = [pc EXCEPT ![r] = "rejected"]
            /\ UNCHANGED waiting
       ELSE IF waiting + 1 > MaxWaiting
       THEN /\ pc' = [pc EXCEPT ![r] = "rejected"]
            /\ UNCHANGED waiting
       ELSE /\ pc' = [pc EXCEPT ![r] = "queued"]
            /\ waiting' = waiting + 1
    /\ UNCHANGED <<now, gate, state, starts, everInvalid, sentAfterInvalid, clearedInvalid>>

\* Acquire SemaphoreSlim(1,1) and decrement waiting.
AcquireGate(r) ==
    /\ pc[r] = "queued" /\ gate = None
    /\ gate' = r
    /\ waiting' = waiting - 1
    /\ pc' = [pc EXCEPT ![r] = "holding"]
    /\ UNCHANGED <<now, state, starts, everInvalid, sentAfterInvalid, clearedInvalid>>

\* Inside gate: optional post-gate state==3 check, hourly quota check, then mark busy and call upstream.
Dispatch(r) ==
    /\ pc[r] = "holding" /\ gate = r
    /\ IF PostGateAuthCheck /\ state = 3
       THEN /\ pc' = [pc EXCEPT ![r] = "rejected"]
            /\ gate' = None
            /\ UNCHANGED <<state, starts, sentAfterInvalid, clearedInvalid>>
       ELSE IF RecentStarts >= Quota
       THEN /\ pc' = [pc EXCEPT ![r] = "rejected"]
            /\ gate' = None
            /\ UNCHANGED <<state, starts, sentAfterInvalid, clearedInvalid>>
       ELSE /\ pc' = [pc EXCEPT ![r] = "sending"]
            /\ starts' = Append(starts, now)
            /\ state' = 1
            /\ sentAfterInvalid' = (sentAfterInvalid \/ everInvalid)
            /\ clearedInvalid' = (clearedInvalid \/ everInvalid)
            /\ UNCHANGED gate
    /\ UNCHANGED <<now, waiting, everInvalid>>

\* Upstream completes: 200 OK (state 0), 401 auth invalid (state 3), 502 error (state 2),
\* or DeepAI 403 not_available exit-blocked (state 4).
UpstreamFinish(r) ==
    /\ pc[r] = "sending" /\ gate = r
    /\ \E nextState \in (IF SupportsExitBlock THEN {0, 2, 3, 4} ELSE {0, 2, 3}) :
        /\ state' = nextState
        /\ pc' = [pc EXCEPT ![r] = IF nextState = 0 THEN "done" ELSE "failed"]
        /\ everInvalid' = (everInvalid \/ nextState = 3)
        /\ clearedInvalid' = (clearedInvalid \/ (everInvalid /\ nextState # 3))
    /\ gate' = None
    /\ UNCHANGED <<now, waiting, starts, sentAfterInvalid>>

\* Client disconnects or request times out while queued or sending.
Abort(r) ==
    /\ pc[r] \in {"queued", "sending"}
    /\ IF pc[r] = "queued"
       THEN /\ waiting' = waiting - 1
            /\ UNCHANGED <<gate, state, clearedInvalid>>
       ELSE /\ gate' = None
            /\ state' = 0
            /\ clearedInvalid' = (clearedInvalid \/ everInvalid)
            /\ UNCHANGED waiting
    /\ pc' = [pc EXCEPT ![r] = "aborted"]
    /\ UNCHANGED <<now, starts, everInvalid, sentAfterInvalid>>

Tick ==
    /\ now < MaxTime
    /\ now' = now + 1
    /\ UNCHANGED <<pc, waiting, gate, state, starts, everInvalid, sentAfterInvalid, clearedInvalid>>

Next ==
    \/ Tick
    \/ \E r \in Requests : Arrive(r) \/ AcquireGate(r) \/ Dispatch(r) \/ UpstreamFinish(r) \/ Abort(r)

Spec == Init /\ [][Next]_vars

-----------------------------------------------------------------------------
(* Properties *)

MutualExclusion ==
    Cardinality({r \in Requests : pc[r] \in {"holding", "sending"}}) <= 1

QueueBounded ==
    waiting = Cardinality({r \in Requests : pc[r] = "queued"}) /\ waiting <= MaxWaiting

QuotaRespected ==
    \A t \in 0..now :
        Cardinality({i \in DOMAIN starts : starts[i] <= t /\ starts[i] + Window > t}) <= Quota

\* Once auth is invalidated (state = 3), no further upstream request is ever sent.
NoUpstreamAfterInvalid == ~sentAfterInvalid

\* Once auth is invalidated (state = 3), state never leaves 3 (never overwritten back to idle/busy/error).
InvalidAuthSticky == ~clearedInvalid

Symmetry == Permutations(Requests)

=============================================================================
