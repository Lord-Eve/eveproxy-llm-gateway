import EveProxy.Update.Paths

/-
  From the guards the code runs to the safety theorems.

  `UpdateGuards` records which checks the extractor found in `UpdatePackage.cs`, `UpdateService.cs`,
  `EngineHost.cs` and the updater's `Program.cs`. When they are all present, an update proceeds only if the
  code's string tests passed. The theorem below starts from those string tests, as the code performs them,
  and concludes that `settings.dpapi` is never written, replaced or removed.
-/
namespace EveProxy.Update

structure UpdateGuards where
  /-- `Within` appends a separator to the trimmed full parent path before `StartsWith`. -/
  withinAppendsSeparator : Bool
  /-- `Within` compares with `StringComparison.OrdinalIgnoreCase`. -/
  withinIgnoresCase : Bool
  /-- `ValidateInstall` rejects a drive root. -/
  rejectsRoot : Bool
  /-- `ValidateInstall` rejects a Git workspace (`.git` directory or file). -/
  rejectsGit : Bool
  /-- `ValidateInstall` requires `EveProxy.exe` in the target. -/
  requiresExecutable : Bool
  /-- `ValidateInstall` rejects target = session, target inside session, and session inside target. -/
  rejectsSame : Bool
  rejectsTargetInSession : Bool
  rejectsSessionInTarget : Bool
  /-- `ValidateInstall` refuses directory links on both paths. -/
  refusesLinks : Bool
  /-- `PrepareAsync` rejects a data directory inside the installation or equal to it. -/
  rejectsDataInInstall : Bool
  rejectsDataIsInstall : Bool
  /-- `InstallAsync` and the updater validate before touching any file. -/
  installValidatesFirst : Bool
  updaterValidatesFirst : Bool
  /-- Fixed names under the data directory, as built by the code. -/
  settingsFile : String
  updatesDir : String
  runtimeDir : String
  /-- Sessions are `<data>\updates\<guid>` and runtime directories `<data>\runtime\<guid>`. -/
  sessionUnderData : Bool
  runtimeUnderData : Bool
  deriving Repr, DecidableEq

def UpdateGuards.Present (g : UpdateGuards) : Prop :=
  g.withinAppendsSeparator = true ∧ g.withinIgnoresCase = true ∧ g.rejectsRoot = true ∧
  g.rejectsGit = true ∧ g.requiresExecutable = true ∧ g.rejectsSame = true ∧
  g.rejectsTargetInSession = true ∧ g.rejectsSessionInTarget = true ∧ g.refusesLinks = true ∧
  g.rejectsDataInInstall = true ∧ g.rejectsDataIsInstall = true ∧ g.installValidatesFirst = true ∧
  g.updaterValidatesFirst = true ∧ g.sessionUnderData = true ∧ g.runtimeUnderData = true

instance (g : UpdateGuards) : Decidable g.Present := by unfold UpdateGuards.Present; infer_instance

/-- `UpdatePackage.Within(child, parent)` exactly as the code computes it, on normalized full paths (as
    produced by `GetFullPath`, components without separators) with the case mapping `fold` of
    `OrdinalIgnoreCase`. -/
def withinCode (fold : Char → Char) (child parent : Path Char) : Bool :=
  startsWith ((render '\\' child).map fold) ((render '\\' parent ++ ['\\']).map fold)

def foldPath (fold : Char → Char) (p : Path Char) : Path Char := p.map (·.map fold)

def Layout.fold (fold : Char → Char) (L : Layout Char) : Layout Char where
  install := foldPath fold L.install
  dataRoot := foldPath fold L.dataRoot
  settingsFile := L.settingsFile.map fold
  updatesDir := L.updatesDir.map fold
  runtimeDir := L.runtimeDir.map fold

def Effect.fold (fold : Char → Char) : Effect Char → Effect Char
  | .install rel => .install (foldPath fold rel)
  | .session g rel => .session (g.map fold) (foldPath fold rel)
  | .runtime g rel => .runtime (g.map fold) (foldPath fold rel)

theorem Effect.fold_target (fold : Char → Char) (L : Layout Char) (e : Effect Char) :
    (e.fold fold).target (L.fold fold) = foldPath fold (e.target L) := by
  cases e <;> simp [Effect.fold, Effect.target, Layout.fold, Layout.session, Layout.runtime, foldPath]

theorem Effect.fold_admissible (fold : Char → Char) {e : Effect Char} (h : e.Admissible) :
    (e.fold fold).Admissible := by
  cases e with
  | install rel => simpa [Effect.fold, Effect.Admissible, foldPath] using h
  | session _ _ => trivial
  | runtime _ _ => trivial

/-- **Settings safety, from the code's own test.** Suppose `PrepareAsync` let an update proceed: its test
    `Within(Root, install)` returned false and the paths differ ignoring case. Then no step of that update
    and no runtime cleanup writes, replaces or removes `settings.dpapi` (compared ignoring case, as Windows
    compares names). The only assumption about .NET is that the case mapping never turns another character
    into `\`. -/
theorem settings_untouched_by_code (fold : Char → Char) (hfold : ∀ c, fold c = fold '\\' → c = '\\')
    (L : Layout Char) (hroot : SepFree '\\' L.dataRoot) (hinst : SepFree '\\' L.install)
    (hne : L.install ≠ [])
    (notWithin : withinCode fold L.dataRoot L.install = false)
    (notSame : foldPath fold L.dataRoot ≠ foldPath fold L.install)
    (e : Effect Char) (he : e.Admissible) :
    ¬ AtOrUnder (foldPath fold (e.target L)) (foldPath fold L.settings) := by
  have guard : DataOutsideInstall (L.fold fold) := by
    refine ⟨notSame, ?_⟩
    rintro ⟨t, ht, h⟩
    have := (within_iff_folded '\\' fold hfold L.install L.dataRoot hinst hroot hne).mpr ⟨t, ht, h⟩
    unfold withinCode at notWithin
    rw [notWithin] at this
    exact Bool.false_ne_true this
  have := settings_untouched (L.fold fold) guard (e.fold fold) (Effect.fold_admissible fold he)
  rw [Effect.fold_target] at this
  simpa [Layout.settings, Layout.fold, foldPath] using this

/-- **Install and session never overlap, from the code's own tests.** If `ValidateInstall` passed, i.e.
    `Within(target, session)` and `Within(session, target)` returned false and the paths differ, then no
    file below the target is a file below the session (ignoring case). -/
theorem install_session_disjoint_by_code (fold : Char → Char) (hfold : ∀ c, fold c = fold '\\' → c = '\\')
    (target session : Path Char) (ht : SepFree '\\' target) (hs : SepFree '\\' session)
    (hte : target ≠ []) (hse : session ≠ [])
    (notTargetInSession : withinCode fold target session = false)
    (notSessionInTarget : withinCode fold session target = false)
    (notSame : foldPath fold target ≠ foldPath fold session) (r₁ r₂ : Path Char) :
    foldPath fold (target ++ r₁) ≠ foldPath fold (session ++ r₂) := by
  have sep : Separated (foldPath fold target) (foldPath fold session) := by
    refine ⟨notSame, ?_, ?_⟩
    · rintro ⟨t, htne, h⟩
      have := (within_iff_folded '\\' fold hfold target session ht hs hte).mpr ⟨t, htne, h⟩
      unfold withinCode at notSessionInTarget
      rw [notSessionInTarget] at this
      exact Bool.false_ne_true this
    · rintro ⟨t, htne, h⟩
      have := (within_iff_folded '\\' fold hfold session target hs ht hse).mpr ⟨t, htne, h⟩
      unfold withinCode at notTargetInSession
      rw [notTargetInSession] at this
      exact Bool.false_ne_true this
  simpa [foldPath] using separated_disjoint sep (foldPath fold r₁) (foldPath fold r₂)

end EveProxy.Update
