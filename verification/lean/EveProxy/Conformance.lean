import EveProxy.Extracted
import EveProxy.Architecture.Rules

/-
  The repository conforms to the design.

  Each `decide` theorem checks one rule against the facts that `verification/extract_architecture.py`
  read from the .csproj files and C# sources, so a violation fails the build with the rule's name. The other
  theorems instantiate the general results with those facts.
-/
namespace EveProxy.Conformance
open EveProxy.Architecture EveProxy.Security EveProxy.Update EveProxy.Domain

abbrev arch : Architecture := Extracted.architecture

/-! ### Module structure (docs/architecture.md, "工程分层") -/

theorem well_formed : Rules.WellFormed arch := by decide
theorem products_present : Rules.ProductsPresent arch := by decide
theorem layered : Rules.Layered arch := by decide
theorem product_isolated_from_tests : Rules.ProductIsolatedFromHarness arch := by decide
theorem core_and_gateway_portable : Rules.PortableCore arch := by decide
theorem ui_in_shell_only : Rules.UiInShellOnly arch := by decide
theorem http_in_gateway_only : Rules.HttpInGatewayOnly arch := by decide
theorem packages_allowed : Rules.PackagesAllowed arch := by decide
theorem updater_minimal : Rules.UpdaterMinimal arch := by decide
theorem windows_only_confined : Rules.WindowsOnlyConfined arch := by decide
theorem no_product_source_links : Rules.NoProductSourceLinks arch := by decide
theorem versions_agree : Rules.VersionsAgree arch := by decide

/-- The project graph has no dependency cycle. -/
theorem no_dependency_cycles (n : String) : ¬ Reaches arch n n := Rules.acyclic layered n

/-- The updater loads Core and nothing else, so it never depends on the files it replaces. -/
theorem updater_depends_only_on_core {n : String} (r : Reaches arch Rules.updater n) : n = Rules.core :=
  Rules.updater_closure layered updater_minimal r

/-- Everything Core and the Gateway depend on is portable, so their checks run on Linux. -/
theorem core_runs_anywhere {n : String} (r : Reaches arch Rules.core n) : Rules.isPortable arch n :=
  Rules.core_closure_portable core_and_gateway_portable r

theorem gateway_runs_anywhere {n : String} (r : Reaches arch Rules.gateway n) : Rules.isPortable arch n :=
  Rules.gateway_closure_portable core_and_gateway_portable r

/-- Shipped code never depends on a test harness, directly or transitively. -/
theorem shipped_code_never_reaches_tests {a b : String} (r : Reaches arch a b)
    (h : Rules.roleOf arch a = some .product) : Rules.roleOf arch b = some .product :=
  Rules.product_closure product_isolated_from_tests r h

/-! ### Deployment (tools/publish-windows.ps1) -/

theorem deployments_covered : Rules.DeploymentsCovered Extracted.deployments := by decide
theorem updater_self_contained : Rules.UpdaterSelfContained Extracted.deployments := by decide
theorem desktop_private_runtime : Rules.DesktopPrivateRuntime Extracted.deployments := by decide

/-! ### Trust boundary of the local API -/

theorem listeners_loopback : ListenersLoopback Extracted.listeners := by decide
theorem gateways_guarded : GatewaysGuarded Extracted.gatewayHandlers := by decide
theorem credential_separation : CredentialSeparation Extracted.engineRequests := by decide
theorem engine_hardened : EngineHardened Extracted.engineConfig := by decide

theorem admission_order :
    Extracted.admission.map Prod.fst = [.bearer, .origin, .ready] ∧
    ∀ p ∈ Extracted.admission, p.2 = p.1.status := by decide

/-- The order of checks in `CheckLocalAccessAsync`. -/
abbrev order : List Check := Extracted.admission.map Prod.fst

/-- A request that reaches any gateway handler carried the exact local API key, did not come from a
    browser page, and arrived after startup finished. -/
theorem admitted_requests_are_authorized {s : GatewayState} {r : Request}
    (h : admission order s r = .accept) :
    r.authorization = "Bearer " ++ s.apiKey ∧ r.hasOrigin = false ∧ s.ready = true :=
  admitted_sound (by decide) h

/-- A caller without the local API key gets the same 401 whatever the readiness or `Origin`. -/
theorem unauthenticated_callers_learn_nothing {s s' : GatewayState} {r r' : Request}
    (hk : s.apiKey = s'.apiKey) (ha : r.authorization = r'.authorization)
    (bad : r.authorization ≠ "Bearer " ++ s.apiKey) :
    admission order s r = .reject 401 ∧ admission order s' r' = .reject 401 := by
  rw [show order = .bearer :: [.origin, .ready] from admission_order.1]
  exact unauthenticated_indistinguishable hk ha bad

/-! ### In-app updates -/

theorem update_guards_present : Extracted.updateGuards.Present := by decide

/-- The data directory layout the code builds: `settings.dpapi`, `updates\<guid>`, `runtime\<guid>`. -/
def layout (install dataRoot : Path Char) : Layout Char where
  install := install
  dataRoot := dataRoot
  settingsFile := Extracted.updateGuards.settingsFile.toList
  updatesDir := Extracted.updateGuards.updatesDir.toList
  runtimeDir := Extracted.updateGuards.runtimeDir.toList

/-- **Updates never touch the encrypted settings.** The code runs the `PrepareAsync` guard
    (`update_guards_present`); for any installation and data directory that pass it, no update step and
    no runtime cleanup writes, replaces or removes `settings.dpapi`. -/
theorem settings_never_touched (fold : Char → Char) (hfold : ∀ c, fold c = fold '\\' → c = '\\')
    (install dataRoot : Path Char) (hroot : SepFree '\\' dataRoot) (hinst : SepFree '\\' install)
    (hne : install ≠ [])
    (passed : withinCode fold dataRoot install = false ∧ foldPath fold dataRoot ≠ foldPath fold install)
    (e : Effect Char) (he : e.Admissible) :
    ¬ AtOrUnder (foldPath fold (e.target (layout install dataRoot)))
      (foldPath fold (layout install dataRoot).settings) :=
  settings_untouched_by_code fold hfold (layout install dataRoot) hroot hinst hne passed.1 passed.2 e he

/-- The desktop's private runtime folder, relative to the installation (`AppHostRelativeDotNet`). -/
def privateRuntime : Path Char :=
  ((Extracted.deployments.find? (·.project == Rules.desktop)).map (·.relative.map String.toList)).getD []

theorem private_runtime_inside : privateRuntime ≠ [] ∧ SepFree '\\' privateRuntime := by
  refine ⟨by decide, ?_⟩
  unfold SepFree
  decide

/-- **Runtime updates never touch the encrypted settings.** Installing, deleting or rolling back any file of
    the private runtime is an installer effect strictly inside the installation, so the settings safety
    theorem covers it. -/
theorem runtime_updates_never_touch_settings (fold : Char → Char) (hfold : ∀ c, fold c = fold '\\' → c = '\\')
    (install dataRoot : Path Char) (hroot : SepFree '\\' dataRoot) (hinst : SepFree '\\' install)
    (hne : install ≠ [])
    (passed : withinCode fold dataRoot install = false ∧ foldPath fold dataRoot ≠ foldPath fold install)
    (file : Path Char) :
    ¬ AtOrUnder (foldPath fold ((Effect.install (privateRuntime ++ file)).target (layout install dataRoot)))
      (foldPath fold (layout install dataRoot).settings) :=
  settings_never_touched fold hfold install dataRoot hroot hinst hne passed _
    (by simp [Effect.Admissible, private_runtime_inside.1])

theorem zip_checks_present : Zip.ChecksPresent Extracted.zipRules := by decide
theorem zip_device_names_covered : Zip.DeviceNamesCovered Extracted.zipRules := by decide

/-- Every entry the package validation accepts is extracted strictly inside the staging directory. -/
theorem zip_entries_stay_inside (base : Path Char) (name : List Char)
    (h : ∀ p ∈ Zip.splitOn '/' (Zip.slashes name), Zip.Accepted Extracted.zipRules p) :
    Under base (Zip.extractTarget base (Zip.splitOn '/' (Zip.slashes name))) :=
  (Zip.accepted_entry_contained _ zip_checks_present base name h).2

/-- No documented Windows device name, in any case or with any extension, passes the package validation. -/
theorem device_names_never_extracted (p : List Char)
    (h : Zip.matchesDevice Zip.documentedDeviceNames p = true) : ¬ Zip.Accepted Extracted.zipRules p :=
  Zip.device_names_rejected _ zip_device_names_covered p h

/-! ### Implicit channel, gateway, isolation, redaction and update-redirect invariants -/

theorem channels_well_configured : ChannelsWellConfigured Extracted.channelFacts := by decide
theorem gateway_hardened : GatewayHardened Extracted.gatewaySecurity := by decide
theorem buddy_regions_disjoint : BuddyRegionsDisjoint Extracted.isolationFacts := by decide
theorem redactor_complete : RedactorComplete Extracted.isolationFacts := by decide
theorem update_lookup_hardened : UpdateLookupHardened Extracted.updateLookup := by decide
theorem buddy_pool_hardened : BuddyPoolHardened Extracted.buddyPool := by decide
theorem fix_guards_present : FixGuardsPresent Extracted.fixGuards := by decide

/-- Moving any channel in `Providers.DefaultOrder` preserves all 6 channels without losing or duplicating any. -/
theorem default_order_move_preserves_channels (p : String) (toIdx : Nat) (x : String) :
    (moveChannel Extracted.channelFacts.defaultOrder p toIdx).length = 6 ∧
    (x ∈ moveChannel Extracted.channelFacts.defaultOrder p toIdx ↔ x ∈ Extracted.channelFacts.defaultOrder) :=
  ⟨by rw [moveChannel_preserves_length]; decide,
   moveChannel_preserves_membership channels_well_configured.2.2.2.1 p toIdx x⟩

/-- No hostname is accepted by both CodeBuddy (domestic) and WorkBuddy (international). -/
theorem buddy_realms_never_overlap {h : List Char}
    (hc : h ∈ codeBuddyDomains Extracted.isolationFacts)
    (hw : h ∈ workBuddyDomains Extracted.isolationFacts) : False :=
  buddy_no_shared_host buddy_regions_disjoint hc hw

/-- Every redirect hop accepted by `UpdateLookup.SizeAsync` from `https://github.com/` stays HTTPS,
    never loops back to localhost, and carries no embedded UserInfo credentials. -/
theorem github_asset_redirects_safe (chain : List RedirectUri)
    (hall : ∀ u ∈ chain, hopAllowed false u = true) :
    ∀ u ∈ chain, u.scheme = "https" ∧ u.isLoopback = false ∧ u.hasUserInfo = false :=
  github_redirect_chain_safe chain hall

end EveProxy.Conformance
