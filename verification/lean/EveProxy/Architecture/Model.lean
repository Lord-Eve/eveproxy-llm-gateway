/-
  Architecture meta-model.

  One `Component` per .csproj file. The concrete architecture is generated from the repository by
  `verification/extract_architecture.py` into `EveProxy/Architecture/Extracted.lean`; the definitions and
  theorems in this file hold for any architecture, so they are independent of the current project list.
-/
namespace EveProxy.Architecture

/-- Product components ship in the release package (`src/`); harnesses are test projects (`tests/`). -/
inductive Role where
  | product
  | harness
  deriving Repr, DecidableEq

structure Component where
  name : String
  role : Role
  /-- `TargetFramework` ends with `-windows`: the project only builds and runs on Windows. -/
  windowsOnly : Bool
  /-- `UseWPF`, `UseWindowsForms`, or a WPF UI control library package. -/
  usesUi : Bool
  /-- `FrameworkReference Microsoft.AspNetCore.App`: the project can host HTTP listeners. -/
  hostsHttp : Bool
  /-- NuGet `PackageReference` ids. -/
  packages : List String
  /-- `ProjectReference` targets by project name, including build-order-only references. -/
  references : List String
  /-- Source files compiled in from another project with `<Compile Include="../.." />`. -/
  linkedSources : List String
  /-- `<Version>`, when the project declares one. -/
  version : Option String
  deriving Repr, DecidableEq

abbrev Architecture := List Component

/-- `AppHostDotNetSearch`: where the application host of a framework-dependent executable looks for .NET. -/
inductive DotnetSearch where
  /-- The executable's own folder. -/
  | appLocal
  /-- `AppHostRelativeDotNet`, relative to the executable. -/
  | appRelative
  /-- `DOTNET_ROOT` and its variants. -/
  | environmentVariable
  /-- The registered and default machine-wide installations. -/
  | global
  deriving Repr, DecidableEq

/-- How the release package publishes an executable project (`dotnet publish` in `tools/publish-windows.ps1`). -/
structure Deployment where
  project : String
  /-- `SelfContained`: the executable carries its own .NET runtime. -/
  selfContained : Bool
  /-- `PublishSingleFile`. -/
  singleFile : Bool
  /-- `AppHostDotNetSearch`; empty when not set (the SDK default searches the machine). -/
  search : List DotnetSearch
  /-- `AppHostRelativeDotNet`, split at `\` and `/`; empty when not set. -/
  relative : List String
  deriving Repr, DecidableEq

/-- The component with a given project name (the first one, if names were duplicated). -/
def Architecture.lookup (arch : Architecture) (name : String) : Option Component :=
  arch.find? (·.name == name)

/-- `Edge arch a b`: project `a` references project `b`. -/
def Edge (arch : Architecture) (a b : String) : Prop :=
  ∃ c, arch.lookup a = some c ∧ b ∈ c.references

/-- Transitive dependency: `a` depends on `b` through one or more references. -/
inductive Reaches (arch : Architecture) : String → String → Prop where
  | edge {a b : String} : Edge arch a b → Reaches arch a b
  | trans {a b c : String} : Edge arch a b → Reaches arch b c → Reaches arch a c

/-- A rank that strictly decreases along every reference also decreases along every dependency path. -/
theorem Reaches.rank_lt {arch : Architecture} {rank : String → Nat}
    (dec : ∀ a b, Edge arch a b → rank b < rank a) {a b : String} (r : Reaches arch a b) :
    rank b < rank a := by
  induction r with
  | edge e => exact dec _ _ e
  | trans e _ ih => exact Nat.lt_trans ih (dec _ _ e)

/-- Layering by a strictly decreasing rank makes the dependency graph acyclic. -/
theorem acyclic_of_rank {arch : Architecture} {rank : String → Nat}
    (dec : ∀ a b, Edge arch a b → rank b < rank a) (a : String) : ¬ Reaches arch a a :=
  fun r => Nat.lt_irrefl _ (Reaches.rank_lt dec r)

/-- A property that every reference preserves holds for every transitive dependency. -/
theorem Reaches.preserve {arch : Architecture} {P : String → Prop}
    (step : ∀ a b, Edge arch a b → P a → P b) {a b : String} (r : Reaches arch a b) : P a → P b := by
  induction r with
  | edge e => exact step _ _ e
  | trans e _ ih => exact fun pa => ih (step _ _ e pa)

theorem lookup_mem {arch : Architecture} {n : String} {c : Component}
    (h : arch.lookup n = some c) : c ∈ arch :=
  List.mem_of_find?_eq_some h

theorem lookup_name {arch : Architecture} {n : String} {c : Component}
    (h : arch.lookup n = some c) : c.name = n := by
  have := List.find?_some h
  simpa using this

end EveProxy.Architecture
