---------------------------- MODULE TokenRotation ----------------------------
(***************************************************************************)
(* Refresh-token rotation and local DPAPI persistence in:                  *)
(*   GrokClient.cs / BuddyClient.cs   (TrackUnsaved = TRUE, LookupById = TRUE)  *)
(*   QingyanClient.cs + MainWindow    (TrackUnsaved = FALSE, LookupById = FALSE) *)
(*                                                                         *)
(* When an upstream refresh rotates the refresh token and local saving     *)
(* throws (transient disk/DPAPI failure):                                  *)
(* - GrokClient / BuddyClient keep `unsaved` and retry saving before using *)
(*   or refreshing again, looking up the account by stable `Account.Id`.   *)
(* - QingyanClient mutates `account.RefreshToken = next` before invoking   *)
(*   `rotated(old, next)`, keeps no `unsaved` field, and MainWindow looks  *)
(*   up by `RefreshToken == old`. On retry: if upstream does not rotate a  *)
(*   second time, `next != account.RefreshToken` is false so the client    *)
(*   silently runs on an unsaved rotated token; if upstream rotates again, *)
(*   MainWindow's `Single(... RefreshToken == old)` permanently fails.     *)
(***************************************************************************)
EXTENDS Naturals, TLC

CONSTANTS
    MaxVersion,   \* maximum refresh-token rotation version
    TrackUnsaved, \* TRUE: GrokClient / BuddyClient; FALSE: QingyanClient
    LookupById    \* TRUE: lookup by Account.Id; FALSE: MainWindow Qingyan lookup by old RefreshToken

None == 0

VARIABLES
    diskToken,       \* refresh token version saved in settings.dpapi
    memToken,        \* account.RefreshToken in memory
    unsaved,         \* pending unsaved rotated token version (None if none)
    accessToken,     \* live cached access token version (None if expired/unset)
    upstreamToken,   \* latest refresh token version upstream issued
    diskHealthy,     \* whether PrivateStorage.Save currently succeeds
    permanentDesync  \* ghost: save failed while diskHealthy = TRUE due to lost lookup key

vars == <<diskToken, memToken, unsaved, accessToken, upstreamToken, diskHealthy, permanentDesync>>

TypeOK ==
    /\ diskToken \in 1..MaxVersion
    /\ memToken \in 1..MaxVersion
    /\ unsaved \in 0..MaxVersion
    /\ accessToken \in 0..MaxVersion
    /\ upstreamToken \in 1..MaxVersion
    /\ diskHealthy \in BOOLEAN
    /\ permanentDesync \in BOOLEAN

Init ==
    /\ diskToken = 1
    /\ memToken = 1
    /\ unsaved = None
    /\ accessToken = None
    /\ upstreamToken = 1
    /\ diskHealthy = TRUE
    /\ permanentDesync = FALSE

\* Disk availability can fail transiently and recover at any time.
ToggleDisk ==
    /\ diskHealthy' = ~diskHealthy
    /\ UNCHANGED <<diskToken, memToken, unsaved, accessToken, upstreamToken, permanentDesync>>

\* Cached access token expires (forcing a refresh on the next request).
ExpireAccess ==
    /\ accessToken # None
    /\ accessToken' = None
    /\ UNCHANGED <<diskToken, memToken, unsaved, upstreamToken, diskHealthy, permanentDesync>>

\* EnsureAccessAsync / CheckAsync when accessToken = None.
EnsureAccess ==
    /\ accessToken = None
    /\ IF TrackUnsaved /\ unsaved # None
       THEN \* GrokClient / BuddyClient: retry saving `unsaved` before touching upstream.
            IF diskHealthy
            THEN /\ diskToken' = unsaved
                 /\ unsaved' = None
                 /\ accessToken' = unsaved
                 /\ UNCHANGED <<memToken, upstreamToken, diskHealthy, permanentDesync>>
            ELSE UNCHANGED vars
       ELSE \* Call upstream refresh endpoint. Upstream may keep current token or rotate to a newer one.
            \E rotated \in BOOLEAN :
                LET next == IF rotated /\ upstreamToken < MaxVersion THEN upstreamToken + 1 ELSE upstreamToken
                    old == memToken
                IN  /\ upstreamToken' = next
                    /\ IF next # old
                       THEN \* Upstream returned a rotated refresh token.
                            /\ memToken' = next
                            /\ IF diskHealthy /\ (LookupById \/ diskToken = old)
                               THEN /\ diskToken' = next
                                    /\ unsaved' = None
                                    /\ accessToken' = next
                                    /\ UNCHANGED permanentDesync
                               ELSE /\ unsaved' = IF TrackUnsaved THEN next ELSE None
                                    /\ accessToken' = None
                                    /\ permanentDesync' = (permanentDesync \/ (diskHealthy /\ ~LookupById /\ diskToken # old))
                                    /\ UNCHANGED diskToken
                       ELSE \* Upstream returned the same refresh token (no rotation on this call).
                            /\ accessToken' = next
                            /\ UNCHANGED <<diskToken, memToken, unsaved, permanentDesync>>
                    /\ UNCHANGED diskHealthy

Next == ToggleDisk \/ ExpireAccess \/ EnsureAccess

Spec == Init /\ [][Next]_vars

-----------------------------------------------------------------------------
(* Properties *)

\* Never use a live access token backed by an unsaved rotated refresh token.
NoUseOfUnsavedToken == accessToken # None => diskToken = memToken

\* Once disk health recovers, persisting a rotated token never fails from a lost lookup key.
NoPermanentDesync == ~permanentDesync

=============================================================================
