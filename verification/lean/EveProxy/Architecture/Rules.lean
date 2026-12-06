import EveProxy.Architecture.Model

/-
  Architecture rules from docs/architecture.md and AGENTS.md, stated as decidable propositions so that the
  generated facts can be checked by `decide`, together with what each rule guarantees for every
  architecture that satisfies it.
-/
namespace EveProxy.Architecture.Rules
open EveProxy.Architecture

def core : String := "DeepSeekDesktop.Core"
def gateway : String := "DeepSeekDesktop.Gateway"
def updater : String := "DeepSeekDesktop.Updater"
def desktop : String := "DeepSeekDesktop"

/-- Design layers. Core is the platform-free domain (settings, TOML, JWT, redaction, update plans). Gateway
    (protocol adapters and the loopback HTTP host) and Updater (standalone file replacement) build only on
    Core. The Desktop shell composes them. Test harnesses sit on top. A product project that is not listed
    here has no layer, so adding one fails conformance until this design is updated on purpose. -/
def layer (c : Component) : Option Nat :=
  match c.role with
  | .harness => some 3
  | .product =>
    if c.name = core then some 0
    else if c.name = gateway then some 1
    else if c.name = updater then some 1
    else if c.name = desktop then some 2
    else none

def rankOf (arch : Architecture) (n : String) : Nat := ((arch.lookup n).bind layer).getD 0

def below : Option Nat → Option Nat → Bool
  | some a, some b => a < b
  | _, _ => false

def roleOf (arch : Architecture) (n : String) : Option Role := (arch.lookup n).map (·.role)
def isPortable (arch : Architecture) (n : String) : Prop := (arch.lookup n).map (·.windowsOnly) = some false

instance (arch : Architecture) (n : String) : Decidable (isPortable arch n) :=
  inferInstanceAs (Decidable (_ = _))

/-- R1: project names are unique, every reference resolves, and every project has a declared layer. -/
def WellFormed (arch : Architecture) : Prop :=
  (arch.map (·.name)).Nodup ∧
  (∀ c ∈ arch, (layer c).isSome = true) ∧
  (∀ c ∈ arch, ∀ r ∈ c.references, (arch.lookup r).isSome = true)

/-- R2: every reference points to a strictly lower layer. -/
def Layered (arch : Architecture) : Prop :=
  ∀ c ∈ arch, ∀ r ∈ c.references, below ((arch.lookup r).bind layer) (layer c) = true

/-- R3: shipped code never depends on a test harness. -/
def ProductIsolatedFromHarness (arch : Architecture) : Prop :=
  ∀ c ∈ arch, c.role = .product → ∀ r ∈ c.references, roleOf arch r = some .product

/-- R4: Core and Gateway are portable (their checks run on Linux), and portable projects only reference
    portable projects. -/
def PortableCore (arch : Architecture) : Prop :=
  isPortable arch core ∧ isPortable arch gateway ∧
  ∀ c ∈ arch, c.windowsOnly = false → ∀ r ∈ c.references, isPortable arch r

/-- R5: among shipped projects only the Desktop shell uses a UI framework. -/
def UiInShellOnly (arch : Architecture) : Prop :=
  ∀ c ∈ arch, c.role = .product → c.usesUi = true → c.name = desktop

/-- R6: among shipped projects only the Gateway hosts HTTP (the loopback API and OAuth callbacks). -/
def HttpInGatewayOnly (arch : Architecture) : Prop :=
  ∀ c ∈ arch, c.role = .product → c.hostsHttp = true → c.name = gateway

/-- Third-party packages that shipped projects may use. -/
def allowedPackages : List (String × String) := [(desktop, "WPF-UI")]

/-- R7: shipped projects only use allow-listed NuGet packages. -/
def PackagesAllowed (arch : Architecture) : Prop :=
  ∀ c ∈ arch, c.role = .product → ∀ p ∈ c.packages, (c.name, p) ∈ allowedPackages

/-- R8: the standalone updater builds only on Core, and Core depends on no other project. -/
def UpdaterMinimal (arch : Architecture) : Prop :=
  (∀ c ∈ arch, c.name = updater → ∀ r ∈ c.references, r = core) ∧
  (∀ c ∈ arch, c.name = core → c.references = [])

/-- R9: among shipped projects only the Desktop shell and the updater are Windows-only. -/
def WindowsOnlyConfined (arch : Architecture) : Prop :=
  ∀ c ∈ arch, c.role = .product → c.windowsOnly = true → c.name = desktop ∨ c.name = updater

/-- R10: shipped projects do not compile in source files that belong to other projects. -/
def NoProductSourceLinks (arch : Architecture) : Prop :=
  ∀ c ∈ arch, c.role = .product → c.linkedSources = []

/-- R11: the desktop and the updater carry the same version: the staged updater of a release reads the
    plan.json written by the desktop of that release. -/
def VersionsAgree (arch : Architecture) : Prop :=
  ((arch.lookup desktop).bind (·.version)).isSome = true ∧
  (arch.lookup desktop).bind (·.version) = (arch.lookup updater).bind (·.version)

/-- R12: the four designed product components exist. -/
def ProductsPresent (arch : Architecture) : Prop :=
  ∀ n ∈ [core, gateway, updater, desktop], roleOf arch n = some .product

/-! ### Deployment (tools/publish-windows.ps1) -/

/-- A path segment that Windows keeps as written inside its parent: not empty, not `.` or `..`, and free of
    separators and of the `:` that starts a drive or a stream name. -/
def SafeSegment (s : String) : Prop :=
  s ≠ "" ∧ s ≠ "." ∧ s ≠ ".." ∧ '\\' ∉ s.toList ∧ '/' ∉ s.toList ∧ ':' ∉ s.toList

/-- D1: the release publishes the desktop and the updater, each exactly once. -/
def DeploymentsCovered (ds : List Deployment) : Prop :=
  (ds.map (·.project)).Nodup ∧ ∀ n ∈ [desktop, updater], n ∈ ds.map (·.project)

/-- D2: the updater is a single self-contained file. It runs from the update session on the runtime inside
    it, so replacing the installation's runtime never affects the program doing the replacing. -/
def UpdaterSelfContained (ds : List Deployment) : Prop :=
  ∀ d ∈ ds, d.project = updater → d.selfContained = true ∧ d.singleFile = true

/-- D3: the desktop runs only on its private runtime: framework-dependent, and its application host looks
    nowhere but a folder of safe segments relative to the executable, never at a machine-wide or
    `DOTNET_ROOT` installation. What the release checks is what users run. -/
def DesktopPrivateRuntime (ds : List Deployment) : Prop :=
  ∀ d ∈ ds, d.project = desktop →
    d.selfContained = false ∧ d.search = [.appRelative] ∧ d.relative ≠ [] ∧ ∀ s ∈ d.relative, SafeSegment s

/-! ### Decidability, so the rules can be checked by `decide` -/

instance (s : String) : Decidable (SafeSegment s) := by unfold SafeSegment; infer_instance
instance (x : List Deployment) : Decidable (DeploymentsCovered x) := by unfold DeploymentsCovered; infer_instance
instance (x : List Deployment) : Decidable (UpdaterSelfContained x) := by unfold UpdaterSelfContained; infer_instance
instance (x : List Deployment) : Decidable (DesktopPrivateRuntime x) := by unfold DesktopPrivateRuntime; infer_instance

instance (x : Architecture) : Decidable (WellFormed x) := by unfold WellFormed; infer_instance
instance (x : Architecture) : Decidable (Layered x) := by unfold Layered; infer_instance
instance (x : Architecture) : Decidable (ProductIsolatedFromHarness x) := by unfold ProductIsolatedFromHarness; infer_instance
instance (x : Architecture) : Decidable (PortableCore x) := by unfold PortableCore; infer_instance
instance (x : Architecture) : Decidable (UiInShellOnly x) := by unfold UiInShellOnly; infer_instance
instance (x : Architecture) : Decidable (HttpInGatewayOnly x) := by unfold HttpInGatewayOnly; infer_instance
instance (x : Architecture) : Decidable (PackagesAllowed x) := by unfold PackagesAllowed; infer_instance
instance (x : Architecture) : Decidable (UpdaterMinimal x) := by unfold UpdaterMinimal; infer_instance
instance (x : Architecture) : Decidable (WindowsOnlyConfined x) := by unfold WindowsOnlyConfined; infer_instance
instance (x : Architecture) : Decidable (NoProductSourceLinks x) := by unfold NoProductSourceLinks; infer_instance
instance (x : Architecture) : Decidable (VersionsAgree x) := by unfold VersionsAgree; infer_instance
instance (x : Architecture) : Decidable (ProductsPresent x) := by unfold ProductsPresent; infer_instance

/-! ### What the rules guarantee for any architecture -/

theorem rank_decreases {arch : Architecture} (h : Layered arch) :
    ∀ a b, Edge arch a b → rankOf arch b < rankOf arch a := by
  intro a b ⟨c, hc, hb⟩
  have hl := h c (lookup_mem hc) b hb
  unfold rankOf
  rw [hc]
  simp only [Option.bind_some]
  cases hx : (arch.lookup b).bind layer <;> cases hy : layer c <;> simp_all [below]

/-- Layering rules out dependency cycles. -/
theorem acyclic {arch : Architecture} (h : Layered arch) (n : String) : ¬ Reaches arch n n :=
  acyclic_of_rank (rank_decreases h) n

/-- Shipped code never reaches a test harness, directly or transitively. -/
theorem product_closure {arch : Architecture} (h : ProductIsolatedFromHarness arch) {a b : String}
    (r : Reaches arch a b) (ha : roleOf arch a = some .product) : roleOf arch b = some .product := by
  refine Reaches.preserve (P := fun n => roleOf arch n = some .product) ?_ r ha
  intro x y ⟨c, hc, hy⟩ hx
  have hrole : c.role = .product := by simpa [roleOf, hc] using hx
  exact h c (lookup_mem hc) hrole y hy

/-- Everything Core or Gateway depends on is portable, so their regression checks can run on Linux. -/
theorem portable_closure {arch : Architecture} (h : PortableCore arch) {a b : String}
    (r : Reaches arch a b) (ha : isPortable arch a) : isPortable arch b := by
  refine Reaches.preserve (P := fun n => isPortable arch n) ?_ r ha
  intro x y ⟨c, hc, hy⟩ hx
  have hw : c.windowsOnly = false := by simpa [isPortable, hc] using hx
  exact h.2.2 c (lookup_mem hc) hw y hy

theorem core_closure_portable {arch : Architecture} (h : PortableCore arch) {n : String}
    (r : Reaches arch core n) : isPortable arch n := portable_closure h r h.1

theorem gateway_closure_portable {arch : Architecture} (h : PortableCore arch) {n : String}
    (r : Reaches arch gateway n) : isPortable arch n := portable_closure h r h.2.1

/-- The updater, which replaces the installed files after the desktop exits, depends on Core and nothing
    else: it can never load the Gateway or the Desktop shell it is replacing. -/
theorem updater_closure {arch : Architecture} (hl : Layered arch) (hu : UpdaterMinimal arch) {n : String}
    (r : Reaches arch updater n) : n = core := by
  have hp : n = updater ∨ n = core := by
    refine Reaches.preserve (P := fun m => m = updater ∨ m = core) ?_ r (Or.inl rfl)
    intro x y ⟨c, hc, hy⟩ hx
    have hname := lookup_name hc
    rcases hx with rfl | rfl
    · exact Or.inr (hu.1 c (lookup_mem hc) hname y hy)
    · have := hu.2 c (lookup_mem hc) hname
      simp [this] at hy
  rcases hp with rfl | rfl
  · exact absurd r (acyclic hl _)
  · rfl

end EveProxy.Architecture.Rules
