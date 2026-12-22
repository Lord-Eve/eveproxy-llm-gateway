--------------------------- MODULE QingyanScheduler ---------------------------
(***************************************************************************)
(* Request scheduling and web-conversation reuse in the Qingyan gateway,   *)
(* QingyanGateway.HandleAsync (src/EveProxy.Gateway).                      *)
(*                                                                         *)
(* Requests run concurrently. One step of a request is the code between    *)
(* two awaits; the gateway-wide `gate` makes each scheduling attempt       *)
(* atomic. Queued requests sleep on `slotReleased.Task.WaitAsync(wait)`    *)
(* and wake on account release, earliest hourly-quota recovery (when       *)
(* FixQuotaWake = TRUE), or QueueTimeout.                                  *)
(*                                                                         *)
(* Reuse is on: a request whose history extends a kept reply takes that    *)
(* kept conversation (removing it from `kept`) and must either send it,    *)
(* store a new reply, or delete it. FixLeak = FALSE models the code before *)
(* the fix, where a request cancelled before its first turn, or a reply    *)
(* stored under an existing key, left a web conversation that nothing      *)
(* would ever delete.                                                      *)
(***************************************************************************)
EXTENDS Naturals, FiniteSets, Sequences, TLC

CONSTANTS
    Requests,      \* client requests
    Slots,         \* enabled accounts
    Convs,         \* conversation ids the upstream can hand out
    Keys,          \* history keys of kept replies (collisions are possible)
    MaxPending,    \* requests allowed to wait for an account (8 in the code)
    QueueTimeout,  \* ticks a request may wait for an account (60 s)
    Quota,         \* request starts per account per window (HourlyQuota)
    Window,        \* quota window in ticks (one hour)
    KeptLimit,     \* kept conversations (32)
    MaxTime,       \* model-checking bound on time
    FixLeak,       \* TRUE: the fixed conversation-cleanup code
    FixQuotaWake   \* TRUE: wake queued requests at earliest hourly-quota recovery

None == "none"
Fresh == "fresh"                          \* a turn whose conversation id is not known yet
Selected == {"spacing", "sending"}        \* holding the account's gate
Active == {"queue"} \cup Selected

VARIABLES
    now,
    pc,        \* request -> idle | queue | spacing | sending | done | failed | rejected | aborted
    resume,    \* request -> kept conversation taken for this request, or None
    turn,      \* request -> None (no turn yet), Fresh, or the turn's conversation
    attempt,   \* request -> 0 or 1 (a rejected continuation is retried once as a new conversation)
    slot,      \* request -> selected account, or None
    enq,       \* request -> tick when it started waiting
    woken,     \* request -> runnable to attempt scheduling (TRUE) or asleep on slotReleased/timer (FALSE)
    wakeAt,    \* request -> tick when its WaitAsync timeout fires while asleep in queue
    dispatched,\* request -> tick when it got an account
    stored,    \* request -> its reply conversation was stored in `kept`
    pending,   \* requests waiting for an account
    holder,    \* account -> request holding its gate, or None
    state,     \* account -> 0 ready, 1 busy, 2 error, 3 invalid authorization
    starts,    \* account -> ticks of request starts (for the quota)
    kept,      \* key -> conversation kept for reuse, or None
    keptAt,    \* key -> tick of last use (for eviction)
    live,      \* conversations created with Keep = true and not deleted upstream
    owner      \* conversation -> account it was created on, or None

vars == <<now, pc, resume, turn, attempt, slot, enq, woken, wakeAt, dispatched, stored, pending,
          holder, state, starts, kept, keptAt, live, owner>>

TypeOK ==
    /\ now \in 0..MaxTime
    /\ pc \in [Requests -> {"idle", "queue", "spacing", "sending", "done", "failed", "rejected", "aborted"}]
    /\ resume \in [Requests -> Convs \cup {None}]
    /\ turn \in [Requests -> Convs \cup {None, Fresh}]
    /\ attempt \in [Requests -> 0..1]
    /\ slot \in [Requests -> Slots \cup {None}]
    /\ woken \in [Requests -> BOOLEAN]
    /\ pending \in 0..MaxPending
    /\ holder \in [Slots -> Requests \cup {None}]
    /\ state \in [Slots -> 0..3]
    /\ kept \in [Keys -> Convs \cup {None}]
    /\ live \subseteq Convs
    /\ owner \in [Convs -> Slots \cup {None}]

Init ==
    /\ now = 0
    /\ pc = [r \in Requests |-> "idle"]
    /\ resume = [r \in Requests |-> None]
    /\ turn = [r \in Requests |-> None]
    /\ attempt = [r \in Requests |-> 0]
    /\ slot = [r \in Requests |-> None]
    /\ enq = [r \in Requests |-> 0]
    /\ woken = [r \in Requests |-> FALSE]
    /\ wakeAt = [r \in Requests |-> 0]
    /\ dispatched = [r \in Requests |-> 0]
    /\ stored = [r \in Requests |-> FALSE]
    /\ pending = 0
    /\ holder = [s \in Slots |-> None]
    /\ state = [s \in Slots |-> 0]
    /\ starts = [s \in Slots |-> <<>>]
    /\ kept = [k \in Keys |-> None]
    /\ keptAt = [k \in Keys |-> 0]
    /\ live = {}
    /\ owner = [c \in Convs |-> None]

MinOf(S) == CHOOSE x \in S : \A y \in S : x <= y

RecentStarts(s) == Cardinality({i \in DOMAIN starts[s] : starts[s][i] + Window > now})

\* Usable(slot) in the code: authorization not rejected and below the hourly quota.
Usable(s) == state[s] # 3 /\ RecentStarts(s) < Quota

QuotaFreeAt(s) ==
    MinOf({starts[s][i] + Window : i \in {i \in DOMAIN starts[s] : starts[s][i] + Window > now}})

KeptConvs == {kept[k] : k \in {k \in Keys : kept[k] # None}}

(***************************************************************************)
(* Arrival: local checks pass, the body is parsed, and with reuse on the   *)
(* request may continue any kept conversation its history extends. Then    *)
(* `pending` is incremented; above MaxPending the request gets 429 and the *)
(* taken conversation is deleted.                                          *)
(***************************************************************************)
Arrive(r) ==
    /\ pc[r] = "idle"
    /\ \E k \in {None} \cup {k \in Keys : kept[k] # None} :
        LET c == IF k = None THEN None ELSE kept[k]
            kept1 == IF k = None THEN kept ELSE [kept EXCEPT ![k] = None]
        IN  IF pending + 1 > MaxPending
            THEN /\ pc' = [pc EXCEPT ![r] = "rejected"]
                 /\ kept' = kept1
                 /\ live' = live \ {c}
                 /\ UNCHANGED <<resume, pending, enq, woken, wakeAt>>
            ELSE /\ pc' = [pc EXCEPT ![r] = "queue"]
                 /\ kept' = kept1
                 /\ resume' = [resume EXCEPT ![r] = c]
                 /\ pending' = pending + 1
                 /\ enq' = [enq EXCEPT ![r] = now]
                 /\ woken' = [woken EXCEPT ![r] = TRUE]
                 /\ wakeAt' = [wakeAt EXCEPT ![r] = 0]
                 /\ UNCHANGED live
    /\ UNCHANGED <<now, turn, attempt, slot, dispatched, stored, holder, state, starts, keptAt, owner>>

(***************************************************************************)
(* One scheduling attempt, under the gateway-wide gate. A taken kept       *)
(* conversation waits for its own account; if that account became unusable *)
(* the conversation is deleted and any account may be used. Without a      *)
(* usable account the request fails at once; after QueueTimeout it gives   *)
(* up (503). Otherwise it sleeps on slotReleased until the next release,   *)
(* the earliest hourly-quota recovery (when FixQuotaWake = TRUE), or       *)
(* QueueTimeout.                                                           *)
(***************************************************************************)
Poll(r) ==
    /\ pc[r] = "queue" /\ woken[r]
    /\ LET c0 == resume[r]
           drop == c0 # None /\ ~Usable(owner[c0])
           c == IF drop THEN None ELSE c0
           live1 == IF drop THEN live \ {c0} ELSE live
           candidates == IF c # None
                         THEN IF holder[owner[c]] = None THEN {owner[c]} ELSE {}
                         ELSE {s \in Slots : Usable(s) /\ holder[s] = None}
           available == c # None \/ \E s \in Slots : Usable(s)
           quotaWakes == IF FixQuotaWake /\ c = None
                         THEN {QuotaFreeAt(s) : s \in {s \in Slots : state[s] # 3 /\ RecentStarts(s) >= Quota}}
                         ELSE {}
           nextWake == MinOf(quotaWakes \cup {enq[r] + QueueTimeout + 1})
       IN  IF candidates # {}
           THEN \E s \in candidates :
                /\ holder' = [holder EXCEPT ![s] = r]
                /\ slot' = [slot EXCEPT ![r] = s]
                /\ starts' = [starts EXCEPT ![s] = Append(@, now)]
                /\ dispatched' = [dispatched EXCEPT ![r] = now]
                /\ pending' = pending - 1
                /\ pc' = [pc EXCEPT ![r] = "spacing"]
                /\ resume' = [resume EXCEPT ![r] = c]
                /\ live' = live1
                /\ woken' = [woken EXCEPT ![r] = FALSE]
                /\ wakeAt' = [wakeAt EXCEPT ![r] = 0]
           ELSE IF ~available
           THEN /\ pc' = [pc EXCEPT ![r] = "rejected"]
                /\ pending' = pending - 1
                /\ resume' = [resume EXCEPT ![r] = c]
                /\ live' = live1
                /\ woken' = [woken EXCEPT ![r] = FALSE]
                /\ wakeAt' = [wakeAt EXCEPT ![r] = 0]
                /\ UNCHANGED <<holder, slot, starts, dispatched>>
           ELSE IF now - enq[r] > QueueTimeout
           THEN /\ pc' = [pc EXCEPT ![r] = "rejected"]
                /\ pending' = pending - 1
                /\ resume' = [resume EXCEPT ![r] = None]
                /\ live' = live1 \ {c}
                /\ woken' = [woken EXCEPT ![r] = FALSE]
                /\ wakeAt' = [wakeAt EXCEPT ![r] = 0]
                /\ UNCHANGED <<holder, slot, starts, dispatched>>
           ELSE /\ woken' = [woken EXCEPT ![r] = FALSE]
                /\ wakeAt' = [wakeAt EXCEPT ![r] = nextWake]
                /\ resume' = [resume EXCEPT ![r] = c]
                /\ live' = live1
                /\ UNCHANGED <<pc, pending, holder, slot, starts, dispatched>>
    /\ UNCHANGED <<now, turn, attempt, enq, stored, state, kept, keptAt, owner>>

\* After the per-account spacing delay the first turn starts: a continuation of the taken
\* conversation, or a new conversation.
StartTurn(r) ==
    /\ pc[r] = "spacing"
    /\ pc' = [pc EXCEPT ![r] = "sending"]
    /\ state' = [state EXCEPT ![slot[r]] = 1]
    /\ turn' = [turn EXCEPT ![r] = IF resume[r] # None THEN resume[r] ELSE Fresh]
    /\ UNCHANGED <<now, resume, attempt, slot, enq, woken, wakeAt, dispatched, stored, pending, holder,
                   starts, kept, keptAt, live, owner>>

\* The first upstream frame names the new conversation.
NewConversation(r) ==
    /\ pc[r] = "sending" /\ turn[r] = Fresh
    /\ \E c \in Convs :
        /\ owner[c] = None
        /\ turn' = [turn EXCEPT ![r] = c]
        /\ live' = live \cup {c}
        /\ owner' = [owner EXCEPT ![c] = slot[r]]
    /\ UNCHANGED <<now, pc, resume, attempt, slot, enq, woken, wakeAt, dispatched, stored, pending, holder,
                   state, starts, kept, keptAt>>

\* The upstream rejects the continuation before any data: the kept conversation is deleted and the
\* full history is sent once more in a new conversation.
RejectContinuation(r) ==
    /\ pc[r] = "sending" /\ attempt[r] = 0 /\ resume[r] # None /\ turn[r] = resume[r]
    /\ live' = live \ {resume[r]}
    /\ attempt' = [attempt EXCEPT ![r] = 1]
    /\ turn' = [turn EXCEPT ![r] = Fresh]
    /\ UNCHANGED <<now, pc, resume, slot, enq, woken, wakeAt, dispatched, stored, pending, holder, state,
                   starts, kept, keptAt, owner>>

\* Release the account's gate and signal `slotReleased`, waking all queued requests.
Release(r) ==
    /\ holder' = [holder EXCEPT ![slot[r]] = None]
    /\ woken' = [q \in Requests |-> IF pc[q] = "queue" THEN TRUE ELSE woken[q]]

\* A complete reply: its conversation is kept under the reply's history key, evicting the oldest
\* other entry beyond KeptLimit. The fixed code deletes a different conversation already kept under
\* the same key instead of overwriting it.
Succeed(r) ==
    /\ pc[r] = "sending" /\ turn[r] # Fresh
    /\ \E k \in Keys :
        LET c == turn[r]
            replaced == IF FixLeak /\ kept[k] # None /\ kept[k] # c THEN {kept[k]} ELSE {}
            kept1 == [kept EXCEPT ![k] = c]
            others == {j \in Keys \ {k} : kept1[j] # None}
        IN  /\ IF Cardinality(others) + 1 > KeptLimit
               THEN \E j \in others :
                    /\ \A i \in others : keptAt[j] <= keptAt[i]
                    /\ kept' = [kept1 EXCEPT ![j] = None]
                    /\ live' = (live \ replaced) \ {kept1[j]}
               ELSE /\ kept' = kept1
                    /\ live' = live \ replaced
            /\ keptAt' = [keptAt EXCEPT ![k] = now]
            /\ stored' = [stored EXCEPT ![r] = TRUE]
    /\ pc' = [pc EXCEPT ![r] = "done"]
    /\ state' = [state EXCEPT ![slot[r]] = 0]
    /\ Release(r)
    /\ UNCHANGED <<now, resume, turn, attempt, slot, enq, wakeAt, dispatched, pending, starts, owner>>

\* What the catch block deletes: the current turn's conversation if it was not stored, and in the
\* fixed code a taken kept conversation for which no turn was ever started.
Cleanup(r) ==
    IF turn[r] \in Convs /\ ~stored[r] THEN {turn[r]}
    ELSE IF FixLeak /\ turn[r] = None /\ resume[r] # None THEN {resume[r]}
    ELSE {}

\* An upstream error: 401 marks the account invalid, other errors mark it as failing.
Fail(r) ==
    /\ pc[r] = "sending"
    /\ \E code \in {2, 3} : state' = [state EXCEPT ![slot[r]] = code]
    /\ live' = live \ Cleanup(r)
    /\ pc' = [pc EXCEPT ![r] = "failed"]
    /\ Release(r)
    /\ UNCHANGED <<now, resume, turn, attempt, slot, enq, wakeAt, dispatched, stored, pending, starts,
                   kept, keptAt, owner>>

\* The client disconnects (or its 3-minute request timeout fires) at any await.
Abort(r) ==
    /\ pc[r] \in Active
    /\ live' = live \ Cleanup(r)
    /\ pending' = IF pc[r] = "queue" THEN pending - 1 ELSE pending
    /\ holder' = IF pc[r] \in Selected THEN [holder EXCEPT ![slot[r]] = None] ELSE holder
    /\ state' = IF pc[r] \in Selected THEN [state EXCEPT ![slot[r]] = 0] ELSE state
    /\ woken' = IF pc[r] \in Selected
                THEN [q \in Requests |-> IF pc[q] = "queue" THEN TRUE ELSE woken[q]]
                ELSE [woken EXCEPT ![r] = FALSE]
    /\ wakeAt' = IF pc[r] = "queue" THEN [wakeAt EXCEPT ![r] = 0] ELSE wakeAt
    /\ pc' = [pc EXCEPT ![r] = "aborted"]
    /\ UNCHANGED <<now, resume, turn, attempt, slot, enq, dispatched, stored, starts, kept,
                   keptAt, owner>>

\* Time passes only when every waiting request is asleep on WaitAsync; advancing the clock wakes
\* those whose timeout (earliest quota recovery or QueueTimeout) has reached now'.
Tick ==
    /\ now < MaxTime
    /\ \A r \in Requests : pc[r] = "queue" => ~woken[r]
    /\ now' = now + 1
    /\ woken' = [r \in Requests |-> IF pc[r] = "queue" /\ wakeAt[r] <= now + 1 THEN TRUE ELSE FALSE]
    /\ UNCHANGED <<pc, resume, turn, attempt, slot, enq, wakeAt, dispatched, stored, pending, holder,
                   state, starts, kept, keptAt, live, owner>>

Next ==
    \/ Tick
    \/ \E r \in Requests :
        \/ Arrive(r) \/ Poll(r) \/ StartTurn(r) \/ NewConversation(r) \/ RejectContinuation(r)
        \/ Succeed(r) \/ Fail(r) \/ Abort(r)

Spec == Init /\ [][Next]_vars

-----------------------------------------------------------------------------
(* Properties *)

\* One request at a time per account (v0.6.4): different accounts answer in parallel.
OneRequestPerAccount ==
    \A s \in Slots : Cardinality({r \in Requests : pc[r] \in Selected /\ slot[r] = s}) <= 1

GateConsistent ==
    \A s \in Slots : holder[s] # None => pc[holder[s]] \in Selected /\ slot[holder[s]] = s

\* Admission control: at most MaxPending requests wait for an account.
QueueBounded ==
    pending = Cardinality({r \in Requests : pc[r] = "queue"}) /\ pending <= MaxPending

\* The local hourly limit holds in every window.
QuotaRespected ==
    \A s \in Slots : \A t \in 0..now :
        Cardinality({i \in DOMAIN starts[s] : starts[s][i] <= t /\ starts[s][i] + Window > t}) <= Quota

\* No stale replies (v0.6.7): a request is sent only if it waited at most QueueTimeout,
\* plus one tick granularity when waking at QueueTimeout.
NoStaleDispatch ==
    \A r \in Requests : slot[r] # None => dispatched[r] - enq[r] <= QueueTimeout + 1

\* No missed wakeup: a sleeping queued request is never left asleep while an eligible account is
\* free and usable (e.g. after another account's hourly quota window recovers).
NoMissedWakeup ==
    \A r \in Requests : (pc[r] = "queue" /\ ~woken[r]) =>
        LET c == IF resume[r] # None /\ ~Usable(owner[resume[r]]) THEN None ELSE resume[r]
            cands == IF c # None
                     THEN IF holder[owner[c]] = None THEN {owner[c]} ELSE {}
                     ELSE {s \in Slots : Usable(s) /\ holder[s] = None}
        IN  cands = {}

\* A continued conversation is only sent on the account that owns it.
ContinuationOnOwner ==
    \A r \in Requests :
        (pc[r] = "sending" /\ resume[r] # None /\ turn[r] = resume[r]) => slot[r] = owner[resume[r]]

\* Every kept web conversation is either still kept for reuse or held by a request that is still
\* running and will store or delete it. Otherwise it stays in the user's web history for good.
NoOrphanConversation ==
    \A c \in live :
        \/ c \in KeptConvs
        \/ \E r \in Requests : pc[r] \in Active /\ (resume[r] = c \/ turn[r] = c)

Symmetry == Permutations(Requests) \cup Permutations(Slots) \cup Permutations(Convs)

=============================================================================
