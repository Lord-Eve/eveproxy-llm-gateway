--------------------------- MODULE BuddyPool ---------------------------
(*
  CodeBuddy / WorkBuddy account pool and upstream error-code state machine
  (v1.5.2+: src/EveProxy.Gateway/BuddyGateway.cs, Take/React/HandleAsync).

  Models two enabled pool accounts (a, b), two models (m1, m2), discrete
  wall-clock time `now`, pool-wide pause (`pausedUntil`), per-account
  invalid/restricted flags, per-(account, model) cooldowns, per-account
  hourly quota, per-request `tried` set, mid-stream vs pre-stream errors,
  and upstream error codes:
    - ok: request succeeds
    - 6004: cools (account, model) until resetAt (now + 1), records account in
      `tried`, and retries next account if !started
    - 14003: waits once on same account without extra hourly quota if !started
    - 11140_restricted: marks account restricted, pauses pool, never switches account
    - 11140_other / 11128: returns error without switching, cooling, or restricting
    - 401: marks account invalid, returns error

  Config flags:
    EnforcePauseGuard: models `if (pausedUntil > now) throw PoolRefusal(503)` in Take()
    EnforceTriedSet: models `HashSet<Slot>? tried` in HandleAsync()/Take(), preventing
      a single request from ping-ponging back to an account whose 6004 cooldown expired
      while another account was running.
*)
EXTENDS Naturals, FiniteSets

CONSTANTS
    Accounts,           \* e.g. {"a", "b"}
    Models,             \* e.g. {"m1", "m2"}
    MaxTime,            \* e.g. 2
    QuotaLimit,         \* e.g. 3
    EnforcePauseGuard,  \* TRUE for BuddyGateway.cs, FALSE for missing pause guard
    EnforceTriedSet     \* TRUE for fixed BuddyGateway.cs, FALSE for pre-fix code without `tried`

VARIABLES
    now,            \* 0..MaxTime
    pausedUntil,    \* 0..(MaxTime + 2)
    invalid,        \* [Accounts -> BOOLEAN]
    restricted,     \* [Accounts -> BOOLEAN]
    cooldowns,      \* [Accounts -> [Models -> 0..(MaxTime + 2)]]
    quotaUsed,      \* [Accounts -> 0..QuotaLimit]
    \* Active request state (serialized by `gate` in BuddyGateway.HandleAsync)
    reqState,       \* "none", "pick", "upstream"
    reqModel,       \* Models
    reqAccount,     \* Accounts \cup {"none"}
    reqPinned,      \* Accounts \cup {"none"}
    reqTried,       \* SUBSET Accounts
    reqStarted,     \* BOOLEAN (SSE chunk already sent)
    reqWaitedBusy,  \* BOOLEAN (already waited once on 14003)
    reqAttempts,    \* 0..(Cardinality(Accounts) + 2)
    reqFirstAcc,    \* Accounts \cup {"none"}
    \* Observability / violation latches
    calledWhilePaused,
    calledRestrictedOrInvalid,
    calledWhileCooling,
    switchedForbidden,
    retriedAfterStart,
    quotaDoubleCharged

vars == <<now, pausedUntil, invalid, restricted, cooldowns, quotaUsed,
          reqState, reqModel, reqAccount, reqPinned, reqTried, reqStarted,
          reqWaitedBusy, reqAttempts, reqFirstAcc,
          calledWhilePaused, calledRestrictedOrInvalid, calledWhileCooling,
          switchedForbidden, retriedAfterStart, quotaDoubleCharged>>

Init ==
    /\ now = 0
    /\ pausedUntil = 0
    /\ invalid = [a \in Accounts |-> FALSE]
    /\ restricted = [a \in Accounts |-> FALSE]
    /\ cooldowns = [a \in Accounts |-> [m \in Models |-> 0]]
    /\ quotaUsed = [a \in Accounts |-> 0]
    /\ reqState = "none"
    /\ reqModel = CHOOSE m \in Models : TRUE
    /\ reqAccount = "none"
    /\ reqPinned = "none"
    /\ reqTried = {}
    /\ reqStarted = FALSE
    /\ reqWaitedBusy = FALSE
    /\ reqAttempts = 0
    /\ reqFirstAcc = "none"
    /\ calledWhilePaused = FALSE
    /\ calledRestrictedOrInvalid = FALSE
    /\ calledWhileCooling = FALSE
    /\ switchedForbidden = FALSE
    /\ retriedAfterStart = FALSE
    /\ quotaDoubleCharged = FALSE

AllUnusable == \A a \in Accounts : invalid[a] \/ restricted[a]

ClearReq ==
    /\ reqState' = "none"
    /\ reqAccount' = "none"
    /\ reqPinned' = "none"
    /\ reqTried' = {}
    /\ reqStarted' = FALSE
    /\ reqWaitedBusy' = FALSE
    /\ reqAttempts' = 0
    /\ reqFirstAcc' = "none"

\* A new client request enters `gate` for some model m.
Arrive(m) ==
    /\ reqState = "none"
    /\ reqState' = "pick"
    /\ reqModel' = m
    /\ reqAccount' = "none"
    /\ reqPinned' = "none"
    /\ reqTried' = {}
    /\ reqStarted' = FALSE
    /\ reqWaitedBusy' = FALSE
    /\ reqAttempts' = 0
    /\ reqFirstAcc' = "none"
    /\ UNCHANGED <<now, pausedUntil, invalid, restricted, cooldowns, quotaUsed,
                   calledWhilePaused, calledRestrictedOrInvalid, calledWhileCooling,
                   switchedForbidden, retriedAfterStart, quotaDoubleCharged>>

\* Take() refuses when all accounts are unusable or pool is paused.
TakeRefuseAllOrPaused ==
    /\ reqState = "pick"
    /\ \/ AllUnusable
       \/ (EnforcePauseGuard /\ pausedUntil > now)
    /\ ClearReq
    /\ UNCHANGED <<now, pausedUntil, invalid, restricted, cooldowns, quotaUsed,
                   reqModel, calledWhilePaused, calledRestrictedOrInvalid,
                   calledWhileCooling, switchedForbidden, retriedAfterStart, quotaDoubleCharged>>

\* Candidate slots eligible for Take()
Eligible(a) ==
    /\ (reqPinned = "none" \/ reqPinned = a)
    /\ ~invalid[a]
    /\ ~restricted[a]
    /\ (~EnforceTriedSet \/ reqPinned # "none" \/ a \notin reqTried)
    /\ cooldowns[a][reqModel] <= now
    /\ (reqPinned # "none" \/ quotaUsed[a] < QuotaLimit)

\* Take() selects an eligible slot and dispatches to upstream.
TakeDispatch(a) ==
    /\ reqState = "pick"
    /\ ~AllUnusable
    /\ (~EnforcePauseGuard \/ pausedUntil <= now)
    /\ Eligible(a)
    /\ reqState' = "upstream"
    /\ reqAccount' = a
    /\ reqAttempts' = reqAttempts + 1
    /\ reqFirstAcc' = IF reqFirstAcc = "none" THEN a ELSE reqFirstAcc
    /\ cooldowns' = [cooldowns EXCEPT ![a][reqModel] = IF @ <= now THEN 0 ELSE @]
    /\ quotaUsed' = IF reqPinned = "none"
                    THEN [quotaUsed EXCEPT ![a] = @ + 1]
                    ELSE quotaUsed
    /\ calledWhilePaused' = (calledWhilePaused \/ (pausedUntil > now))
    /\ calledRestrictedOrInvalid' = (calledRestrictedOrInvalid \/ invalid[a] \/ restricted[a])
    /\ calledWhileCooling' = (calledWhileCooling \/ (cooldowns[a][reqModel] > now))
    /\ retriedAfterStart' = (retriedAfterStart \/ reqStarted)
    /\ UNCHANGED <<now, pausedUntil, invalid, restricted, reqModel, reqPinned, reqTried,
                   reqStarted, reqWaitedBusy, switchedForbidden, quotaDoubleCharged>>

\* Take() refuses with 429 when no eligible account exists.
TakeRefuseNone ==
    /\ reqState = "pick"
    /\ ~AllUnusable
    /\ (~EnforcePauseGuard \/ pausedUntil <= now)
    /\ ~\E a \in Accounts : Eligible(a)
    /\ ClearReq
    /\ UNCHANGED <<now, pausedUntil, invalid, restricted, cooldowns, quotaUsed,
                   reqModel, calledWhilePaused, calledRestrictedOrInvalid,
                   calledWhileCooling, switchedForbidden, retriedAfterStart, quotaDoubleCharged>>

\* Upstream emits first SSE chunk before completing or failing mid-stream.
StreamStarts ==
    /\ reqState = "upstream"
    /\ ~reqStarted
    /\ reqStarted' = TRUE
    /\ UNCHANGED <<now, pausedUntil, invalid, restricted, cooldowns, quotaUsed,
                   reqState, reqModel, reqAccount, reqPinned, reqTried, reqWaitedBusy,
                   reqAttempts, reqFirstAcc, calledWhilePaused, calledRestrictedOrInvalid,
                   calledWhileCooling, switchedForbidden, retriedAfterStart, quotaDoubleCharged>>

\* Upstream succeeds.
UpstreamOk ==
    /\ reqState = "upstream"
    /\ ClearReq
    /\ UNCHANGED <<now, pausedUntil, invalid, restricted, cooldowns, quotaUsed,
                   reqModel, calledWhilePaused, calledRestrictedOrInvalid,
                   calledWhileCooling, switchedForbidden, retriedAfterStart, quotaDoubleCharged>>

\* Upstream returns 6004 (rate limit for (reqAccount, reqModel)).
\* Note: React runs even if reqStarted = TRUE, but retry happens only if ~reqStarted.
Upstream6004 ==
    /\ reqState = "upstream"
    /\ cooldowns' = [cooldowns EXCEPT ![reqAccount][reqModel] = now + 1]
    /\ IF ~reqStarted
       THEN /\ reqState' = "pick"
            /\ reqPinned' = "none"
            /\ reqTried' = reqTried \cup {reqAccount}
            /\ reqAccount' = "none"
            /\ UNCHANGED <<reqStarted, reqWaitedBusy, reqAttempts, reqFirstAcc>>
       ELSE ClearReq
    /\ UNCHANGED <<now, pausedUntil, invalid, restricted, quotaUsed, reqModel,
                   calledWhilePaused, calledRestrictedOrInvalid, calledWhileCooling,
                   switchedForbidden, retriedAfterStart, quotaDoubleCharged>>

\* Upstream returns 14003 (model busy): wait once on same account if ~reqStarted /\ ~reqWaitedBusy.
Upstream14003 ==
    /\ reqState = "upstream"
    /\ IF ~reqStarted /\ ~reqWaitedBusy
       THEN /\ reqState' = "pick"
            /\ reqPinned' = reqAccount
            /\ reqWaitedBusy' = TRUE
            /\ reqAccount' = "none"
            /\ UNCHANGED <<reqTried, reqStarted, reqAttempts, reqFirstAcc>>
       ELSE ClearReq
    /\ UNCHANGED <<now, pausedUntil, invalid, restricted, cooldowns, quotaUsed,
                   reqModel, calledWhilePaused, calledRestrictedOrInvalid,
                   calledWhileCooling, switchedForbidden, retriedAfterStart, quotaDoubleCharged>>

\* Upstream returns 11140 (account restricted): disable account, pause whole pool, NEVER switch.
Upstream11140Restricted ==
    /\ reqState = "upstream"
    /\ restricted' = [restricted EXCEPT ![reqAccount] = TRUE]
    /\ pausedUntil' = now + 2
    /\ ClearReq
    /\ UNCHANGED <<now, invalid, cooldowns, quotaUsed, reqModel,
                   calledWhilePaused, calledRestrictedOrInvalid, calledWhileCooling,
                   switchedForbidden, retriedAfterStart, quotaDoubleCharged>>

\* Upstream returns 11128 or non-restricted 11140: neither switch nor disable nor cool.
Upstream11128OrOther11140 ==
    /\ reqState = "upstream"
    /\ ClearReq
    /\ UNCHANGED <<now, pausedUntil, invalid, restricted, cooldowns, quotaUsed,
                   reqModel, calledWhilePaused, calledRestrictedOrInvalid,
                   calledWhileCooling, switchedForbidden, retriedAfterStart, quotaDoubleCharged>>

\* Upstream returns 401: mark slot invalid and fail current request.
Upstream401 ==
    /\ reqState = "upstream"
    /\ invalid' = [invalid EXCEPT ![reqAccount] = TRUE]
    /\ ClearReq
    /\ UNCHANGED <<now, pausedUntil, restricted, cooldowns, quotaUsed, reqModel,
                   calledWhilePaused, calledRestrictedOrInvalid, calledWhileCooling,
                   switchedForbidden, retriedAfterStart, quotaDoubleCharged>>

\* Wall clock advances by 1 step (between requests or during upstream wait, not inside synchronous Take()).
Tick ==
    /\ reqState # "pick"
    /\ now < MaxTime
    /\ now' = now + 1
    /\ UNCHANGED <<pausedUntil, invalid, restricted, cooldowns, quotaUsed,
                   reqState, reqModel, reqAccount, reqPinned, reqTried, reqStarted,
                   reqWaitedBusy, reqAttempts, reqFirstAcc,
                   calledWhilePaused, calledRestrictedOrInvalid, calledWhileCooling,
                   switchedForbidden, retriedAfterStart, quotaDoubleCharged>>

Next ==
    \/ \E m \in Models : Arrive(m)
    \/ TakeRefuseAllOrPaused
    \/ \E a \in Accounts : TakeDispatch(a)
    \/ TakeRefuseNone
    \/ StreamStarts
    \/ UpstreamOk
    \/ Upstream6004
    \/ Upstream14003
    \/ Upstream11140Restricted
    \/ Upstream11128OrOther11140
    \/ Upstream401
    \/ Tick

Spec == Init /\ [][Next]_vars

\* --- Safety invariants ---

NoCallWhilePaused == ~calledWhilePaused
NoCallToRestrictedOrInvalid == ~calledRestrictedOrInvalid
NoCallWhileCooling == ~calledWhileCooling
NoRetryAfterStarted == ~retriedAfterStart
\* Each request makes at most |Accounts| + 1 upstream attempts (one per account plus at most one 14003 retry).
BoundedPerRequestAttempts == reqAttempts <= Cardinality(Accounts) + 1
\* Pinned 14003 retry never switches away from the account that got 14003.
PinnedRetrySameAccount == (reqPinned # "none" /\ reqAccount # "none") => (reqAccount = reqPinned)

=============================================================================
