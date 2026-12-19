/-
  Unwritten domain and security invariants across channels, gateways, OAuth callbacks,
  cross-region Buddy credentials, log redaction and update redirect hops.

  Every concrete fact structure here is populated from C# sources by
  `verification/extract_architecture.py` into `EveProxy/Extracted.lean` and checked in
  `EveProxy/Conformance.lean`. The general theorems hold for every system satisfying
  the rules.
-/
namespace EveProxy.Domain

/-! ### Channel switching, channel ordering and credential isolation -/

structure ChannelFacts where
  /-- `Provider_SelectionChanged` clones settings, sets only `Provider`, and never mutates `Accounts`, `ApiKey`, or `Port`. -/
  switchOnlySetsProvider : Bool
  /-- `Provider_SelectionChanged` clears `startFailure` and cancels any pending automatic-start retry. -/
  switchClearsStartFailure : Bool
  /-- `EngineConfig.Render` filters `a.Enabled && a.Provider == Providers.DeepSeek`. -/
  engineRendersOnlyDeepSeek : Bool
  /-- `Providers.DefaultOrder` channels in order. -/
  defaultOrder : List String
  deriving Repr, DecidableEq

def expectedChannels : List String := ["deepseek", "qingyan", "grok", "codebuddy", "workbuddy", "deepai"]

def ChannelsWellConfigured (f : ChannelFacts) : Prop :=
  f.switchOnlySetsProvider = true ∧
  f.switchClearsStartFailure = true ∧
  f.engineRendersOnlyDeepSeek = true ∧
  f.defaultOrder.Nodup ∧
  f.defaultOrder.length = expectedChannels.length ∧
  ∀ c ∈ expectedChannels, c ∈ f.defaultOrder

instance (f : ChannelFacts) : Decidable (ChannelsWellConfigured f) := by
  unfold ChannelsWellConfigured; infer_instance

/-- Minimal settings state for channel-switching and config-rendering proofs. -/
structure SettingsState where
  provider : String
  apiKey : String
  port : Nat
  /-- `(provider, accountId)` pairs across all channels. -/
  accounts : List (String × String)
  deriving Repr, DecidableEq

/-- `Provider_SelectionChanged`: replaces only `provider`, leaving accounts, API key and port intact. -/
def switchChannel (s : SettingsState) (next : String) : SettingsState :=
  { s with provider := next }

theorem switch_preserves_accounts (s : SettingsState) (next : String) :
    (switchChannel s next).accounts = s.accounts := rfl

theorem switch_preserves_provider_accounts (s : SettingsState) (next p : String) :
    (switchChannel s next).accounts.filter (·.1 == p) = s.accounts.filter (·.1 == p) := rfl

theorem switch_preserves_key_and_port (s : SettingsState) (next : String) :
    (switchChannel s next).apiKey = s.apiKey ∧ (switchChannel s next).port = s.port := ⟨rfl, rfl⟩

theorem switch_roundtrip (s : SettingsState) (other : String) :
    switchChannel (switchChannel s other) s.provider = s := by
  cases s; rfl

/-- `EngineConfig.Render` writes only DeepSeek accounts to `config.toml`. -/
def engineRenderedAccounts (s : SettingsState) : List (String × String) :=
  s.accounts.filter (·.1 == "deepseek")

theorem non_deepseek_never_in_engine_config (s : SettingsState) {a : String × String}
    (ha : a ∈ engineRenderedAccounts s) : a.1 = "deepseek" := by
  unfold engineRenderedAccounts at ha
  have h := (List.mem_filter.mp ha).2
  simpa using h

/-- Insert an element at index `i` (clamped to the end of the list). -/
def insertAt : List α → Nat → α → List α
  | xs, 0, x => x :: xs
  | [], _ + 1, x => [x]
  | y :: ys, i + 1, x => y :: insertAt ys i x

theorem insertAt_length (xs : List α) (i : Nat) (x : α) :
    (insertAt xs i x).length = xs.length + 1 := by
  induction xs generalizing i with
  | nil => cases i <;> simp [insertAt]
  | cons y ys ih =>
    cases i with
    | zero => simp [insertAt]
    | succ i => simp [insertAt, ih]

theorem mem_insertAt {xs : List α} {i : Nat} {x z : α} :
    z ∈ insertAt xs i x ↔ z = x ∨ z ∈ xs := by
  induction xs generalizing i with
  | nil =>
    cases i <;> simp [insertAt]
  | cons y ys ih =>
    cases i with
    | zero => simp [insertAt]
    | succ i =>
      simp only [insertAt, List.mem_cons, ih]
      exact ⟨fun h => match h with
        | Or.inl hy => Or.inr (Or.inl hy)
        | Or.inr (Or.inl hx) => Or.inl hx
        | Or.inr (Or.inr hys) => Or.inr (Or.inr hys),
        fun h => match h with
        | Or.inl hx => Or.inr (Or.inl hx)
        | Or.inr (Or.inl hy) => Or.inl hy
        | Or.inr (Or.inr hys) => Or.inr (Or.inr hys)⟩

theorem mem_erase_of_nodup_local {α : Type _} [BEq α] [LawfulBEq α] {xs : List α} (hnd : xs.Nodup) {p x : α} :
    x ∈ xs.erase p ↔ x ≠ p ∧ x ∈ xs := by
  induction xs with
  | nil => simp
  | cons y ys ih =>
    rw [List.nodup_cons] at hnd
    rcases hnd with ⟨hynot, hys⟩
    by_cases hyp : y = p
    · subst hyp
      simp only [List.erase_cons_head, List.mem_cons]
      constructor
      · intro hx
        exact ⟨fun h => hynot (h ▸ hx), Or.inr hx⟩
      · rintro ⟨hne, rfl | hx⟩
        · exact absurd rfl hne
        · exact hx
    · have hbeq : (y == p) = false := beq_false_of_ne hyp
      simp only [List.erase_cons, hbeq, Bool.false_eq_true, ↓reduceIte, List.mem_cons, ih hys]
      constructor
      · rintro (rfl | ⟨hne, hx⟩)
        · exact ⟨hyp, Or.inl rfl⟩
        · exact ⟨hne, Or.inr hx⟩
      · rintro ⟨hne, rfl | hx⟩
        · exact Or.inl rfl
        · exact Or.inr ⟨hne, hx⟩

/-- Reorder one channel to `toIdx` (`Providers.Move` on a valid order). -/
def moveChannel (order : List String) (p : String) (toIdx : Nat) : List String :=
  if p ∈ order then insertAt (order.erase p) toIdx p else order

theorem moveChannel_preserves_length (order : List String) (p : String) (toIdx : Nat) :
    (moveChannel order p toIdx).length = order.length := by
  unfold moveChannel
  split
  · rename_i hp
    rw [insertAt_length, List.length_erase_of_mem hp]
    have hpos : 0 < order.length := List.length_pos_of_mem hp
    omega
  · rfl

theorem moveChannel_preserves_membership {order : List String} (hnd : order.Nodup)
    (p : String) (toIdx : Nat) (x : String) :
    x ∈ moveChannel order p toIdx ↔ x ∈ order := by
  unfold moveChannel
  split
  · rename_i hp
    rw [mem_insertAt, mem_erase_of_nodup_local hnd]
    constructor
    · rintro (rfl | ⟨_, hx⟩)
      · exact hp
      · exact hx
    · intro hx
      by_cases hxp : x = p
      · exact Or.inl hxp
      · exact Or.inr ⟨hxp, hx⟩
  · rfl

/-! ### Gateway HTTP, OAuth loopback callback and constant-time bearer checks -/

structure GatewaySecurityFacts where
  httpDisablesAutoRedirect : Bool
  httpDisablesCookies : Bool
  kestrelClearsLogging : Bool
  kestrelHidesServerHeader : Bool
  bearerUsesFixedTimeEquals : Bool
  oauthUsesLoopbackServer : Bool
  oauthZeroBodyLimit : Bool
  oauthNoStoreHeader : Bool
  oauthFrameAncestorsNone : Bool
  oauthChecksGetMethod : Bool
  oauthChecksExactPath : Bool
  oauthChecksStateFixedTime : Bool
  deriving Repr, DecidableEq

def GatewayHardened (g : GatewaySecurityFacts) : Prop :=
  g.httpDisablesAutoRedirect = true ∧
  g.httpDisablesCookies = true ∧
  g.kestrelClearsLogging = true ∧
  g.kestrelHidesServerHeader = true ∧
  g.bearerUsesFixedTimeEquals = true ∧
  g.oauthUsesLoopbackServer = true ∧
  g.oauthZeroBodyLimit = true ∧
  g.oauthNoStoreHeader = true ∧
  g.oauthFrameAncestorsNone = true ∧
  g.oauthChecksGetMethod = true ∧
  g.oauthChecksExactPath = true ∧
  g.oauthChecksStateFixedTime = true

instance (g : GatewaySecurityFacts) : Decidable (GatewayHardened g) := by
  unfold GatewayHardened; infer_instance

/-- Incoming HTTP request to `LoopbackOAuth.RunCallbackServerAsync`. -/
structure OAuthCallbackReq where
  method : String
  path : String
  state : String
  deriving Repr, DecidableEq

def oauthAdmit (expectedPath expectedState : String) (r : OAuthCallbackReq) : Bool :=
  (r.method == "GET") && (r.path == expectedPath) && (r.state == expectedState)

theorem oauth_admit_sound (ep es : String) (r : OAuthCallbackReq) :
    oauthAdmit ep es r = true ↔ r.method = "GET" ∧ r.path = ep ∧ r.state = es := by
  simp [oauthAdmit, Bool.and_eq_true, beq_iff_eq, and_assoc]

theorem oauth_wrong_state_rejected (ep es : String) (r : OAuthCallbackReq) (h : r.state ≠ es) :
    oauthAdmit ep es r = false := by
  cases ha : oauthAdmit ep es r with
  | false => rfl
  | true => exact absurd ((oauth_admit_sound ep es r).mp ha).2.2 h

theorem oauth_non_get_rejected (ep es : String) (r : OAuthCallbackReq) (h : r.method ≠ "GET") :
    oauthAdmit ep es r = false := by
  cases ha : oauthAdmit ep es r with
  | false => rfl
  | true => exact absurd ((oauth_admit_sound ep es r).mp ha).1 h

/-! ### Buddy cross-region host isolation and log redaction completeness -/

structure IsolationFacts where
  codeBuddyLoginHosts : List String
  workBuddyLoginHosts : List String
  workBuddyExtraDomains : List String
  redactedFields : List String
  redactorSortsLongestFirst : Bool
  redactorHidesUnknownAuthLines : Bool
  deriving Repr, DecidableEq

def requiredRedactedFields : List String :=
  ["Password", "DeviceId", "Login", "RefreshToken", "AccessToken",
   "BuddyUserId", "BuddyEnterpriseId", "ApiKey", "ProxyUrl", "adminSecret"]

def lowerAscii (c : Char) : Char :=
  if 65 ≤ c.toNat ∧ c.toNat ≤ 90 then Char.ofNat (c.toNat + 32) else c

def lowerHost (s : String) : List Char :=
  s.toList.map lowerAscii

def codeBuddyDomains (f : IsolationFacts) : List (List Char) :=
  f.codeBuddyLoginHosts.map lowerHost

def workBuddyDomains (f : IsolationFacts) : List (List Char) :=
  (f.workBuddyLoginHosts ++ f.workBuddyExtraDomains).map lowerHost

/-- Domestic CodeBuddy and international WorkBuddy realms are non-empty and strictly disjoint. -/
def BuddyRegionsDisjoint (f : IsolationFacts) : Prop :=
  f.codeBuddyLoginHosts ≠ [] ∧
  f.workBuddyLoginHosts ≠ [] ∧
  ∀ h ∈ codeBuddyDomains f, h ∉ workBuddyDomains f

def RedactorComplete (f : IsolationFacts) : Prop :=
  (∀ field ∈ requiredRedactedFields, field ∈ f.redactedFields) ∧
  f.redactorSortsLongestFirst = true ∧
  f.redactorHidesUnknownAuthLines = true

instance (f : IsolationFacts) : Decidable (BuddyRegionsDisjoint f) := by
  unfold BuddyRegionsDisjoint; infer_instance

instance (f : IsolationFacts) : Decidable (RedactorComplete f) := by
  unfold RedactorComplete; infer_instance

theorem buddy_no_shared_host {f : IsolationFacts} (hd : BuddyRegionsDisjoint f)
    {h : List Char} (hc : h ∈ codeBuddyDomains f) (hw : h ∈ workBuddyDomains f) : False :=
  hd.2.2 h hc hw

/-! ### UpdateLookup redirect SSRF and protocol-downgrade guard -/

structure UpdateLookupFacts where
  defaultOriginIsHttpsGitHub : Bool
  overrideRequiresLoopbackNoUserInfo : Bool
  redirectRejectsUserInfo : Bool
  redirectNonLoopbackRequiresHttpsNoLoopback : Bool
  deriving Repr, DecidableEq

def UpdateLookupHardened (u : UpdateLookupFacts) : Prop :=
  u.defaultOriginIsHttpsGitHub = true ∧
  u.overrideRequiresLoopbackNoUserInfo = true ∧
  u.redirectRejectsUserInfo = true ∧
  u.redirectNonLoopbackRequiresHttpsNoLoopback = true

instance (u : UpdateLookupFacts) : Decidable (UpdateLookupHardened u) := by
  unfold UpdateLookupHardened; infer_instance

structure RedirectUri where
  scheme : String
  isLoopback : Bool
  hasUserInfo : Bool
  deriving Repr, DecidableEq

/-- `UpdateLookup.SizeAsync` hop check. -/
def hopAllowed (loopbackOrigin : Bool) (u : RedirectUri) : Bool :=
  !u.hasUserInfo &&
    if loopbackOrigin then (u.scheme == "http" || u.scheme == "https") && u.isLoopback
    else (u.scheme == "https") && !u.isLoopback

/-- From `https://github.com/` (`loopbackOrigin = false`), every accepted redirect hop stays HTTPS,
    never targets loopback (no SSRF), and never embeds credentials in UserInfo. -/
theorem github_redirect_no_ssrf_no_downgrade (u : RedirectUri) (h : hopAllowed false u = true) :
    u.scheme = "https" ∧ u.isLoopback = false ∧ u.hasUserInfo = false := by
  simp only [hopAllowed, Bool.false_eq_true, ↓reduceIte, Bool.and_eq_true, Bool.not_eq_true',
    beq_iff_eq] at h
  exact ⟨h.2.1, h.2.2, h.1⟩

/-- Every URI in a validated redirect chain starting from `github.com` stays HTTPS, non-loopback and credential-free. -/
theorem github_redirect_chain_safe (chain : List RedirectUri)
    (hall : ∀ u ∈ chain, hopAllowed false u = true) :
    ∀ u ∈ chain, u.scheme = "https" ∧ u.isLoopback = false ∧ u.hasUserInfo = false :=
  fun u hu => github_redirect_no_ssrf_no_downgrade u (hall u hu)

/-! ### v1.5.1 / v1.5.2 Buddy account pool, header hygiene and 32 MB gateway body limit -/

structure BuddyPoolFacts where
  poolOffEnforcesSingleAcrossBothBuddy : Bool
  poolRejectsDuplicateBuddyUserId : Bool
  noLegacyVersionHeader : Bool
  gatewayRedactsLogAndErrors : Bool
  poolOffTurnsOffRoundRobinAndDisablesExtras : Bool
  grokAndQingyanUseMaxRequestBytes : Bool
  deriving Repr, DecidableEq

def BuddyPoolHardened (b : BuddyPoolFacts) : Prop :=
  b.poolOffEnforcesSingleAcrossBothBuddy = true ∧
  b.poolRejectsDuplicateBuddyUserId = true ∧
  b.noLegacyVersionHeader = true ∧
  b.gatewayRedactsLogAndErrors = true ∧
  b.poolOffTurnsOffRoundRobinAndDisablesExtras = true ∧
  b.grokAndQingyanUseMaxRequestBytes = true

instance (b : BuddyPoolFacts) : Decidable (BuddyPoolHardened b) := by
  unfold BuddyPoolHardened; infer_instance

/-- Turning `BuddyPool` off turns off `BuddyRoundRobin` and keeps at most one enabled account per Buddy platform. -/
def disablePool (cbEnabled wbEnabled : Nat) : Bool × Bool × Nat × Nat :=
  (false, false, min cbEnabled 1, min wbEnabled 1)

theorem disablePool_enforces_single_and_no_rr (cb wb : Nat) :
    let r := disablePool cb wb
    r.1 = false ∧ r.2.1 = false ∧ r.2.2.1 ≤ 1 ∧ r.2.2.2 ≤ 1 := by
  simp [disablePool]
  omega

/-! ### Guards for the 4 concurrency / persistence / protocol fixes -/

structure FixGuards where
  grokRechecksInvalidAfterGate : Bool
  grokStartDisposesOnFailure : Bool
  qingyanRetriesUnsavedRotation : Bool
  buddyEnvelopeUsesErrorDetail : Bool
  buddyPoolTracksTriedSlots : Bool
  deriving Repr, DecidableEq

def FixGuardsPresent (g : FixGuards) : Prop :=
  g.grokRechecksInvalidAfterGate = true ∧
  g.grokStartDisposesOnFailure = true ∧
  g.qingyanRetriesUnsavedRotation = true ∧
  g.buddyEnvelopeUsesErrorDetail = true ∧
  g.buddyPoolTracksTriedSlots = true

instance (g : FixGuards) : Decidable (FixGuardsPresent g) := by
  unfold FixGuardsPresent; infer_instance

end EveProxy.Domain
