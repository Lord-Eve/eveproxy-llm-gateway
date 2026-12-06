/-
  Path containment for in-app updates.

  `UpdatePackage.Within(child, parent)` is a string test:

      GetFullPath(child).StartsWith(TrimEndingDirectorySeparator(GetFullPath(parent)) + separator,
                                    StringComparison.OrdinalIgnoreCase)

  Part 1 proves that, for normalized paths, this test is exactly "strictly inside, component by component,
  ignoring case", and that it would be wrong without the appended separator. Part 2 uses that meaning to
  show what the guards in `ValidateInstall` and `UpdateService.PrepareAsync` guarantee: no update or
  runtime cleanup step can write, replace or delete the user's settings file, and the installation and
  the update session never overlap.
-/
namespace EveProxy.Update

/-! ## Part 1: the string test means component containment -/

section StringTest
variable {α : Type} [DecidableEq α]

/-- `s.StartsWith(p)` on character sequences. -/
def startsWith : List α → List α → Bool
  | _, [] => true
  | [], _ :: _ => false
  | a :: s, b :: p => a == b && startsWith s p

theorem startsWith_iff : ∀ (s p : List α), startsWith s p = true ↔ ∃ t, s = p ++ t
  | s, [] => by simp [startsWith]
  | [], b :: p => by simp [startsWith]
  | a :: s, b :: p => by
    simp only [startsWith, Bool.and_eq_true, beq_iff_eq, List.cons_append, List.cons.injEq,
      startsWith_iff s p]
    constructor
    · rintro ⟨rfl, t, rfl⟩; exact ⟨t, rfl, rfl⟩
    · rintro ⟨t, rfl, rfl⟩; exact ⟨rfl, t, rfl⟩

/-- A string without the separator cannot start with anything that contains it. -/
theorem startsWith_false_of_sep {sep : α} {s p : List α} (hs : sep ∉ s) (hp : sep ∈ p) :
    startsWith s p = false := by
  cases h : startsWith s p
  · rfl
  · obtain ⟨t, rfl⟩ := (startsWith_iff s p).mp h
    exact absurd (List.mem_append_left t hp) hs

/-- Comparing two "component, separator, rest" strings compares the components exactly. -/
theorem startsWith_component {sep : α} :
    ∀ {x y : List α} (A B : List α), sep ∉ x → sep ∉ y →
      (startsWith (y ++ sep :: B) (x ++ sep :: A) = true ↔ x = y ∧ startsWith B A = true)
  | [], [], A, B, _, _ => by simp [startsWith]
  | [], b :: y, A, B, _, hy => by
    have hb : (b == sep) = false := by simpa using fun h : b = sep => hy (h ▸ List.mem_cons_self)
    simp [startsWith, hb]
  | a :: x, [], A, B, hx, _ => by
    have ha : (sep == a) = false := by simpa using fun h : sep = a => hx (h ▸ List.mem_cons_self)
    simp [startsWith, ha]
  | a :: x, b :: y, A, B, hx, hy => by
    have hx' : sep ∉ x := fun h => hx (List.mem_cons_of_mem a h)
    have hy' : sep ∉ y := fun h => hy (List.mem_cons_of_mem b h)
    simp only [List.cons_append, startsWith, Bool.and_eq_true, beq_iff_eq,
      startsWith_component A B hx' hy', List.cons.injEq]
    constructor
    · rintro ⟨rfl, rfl, h⟩; exact ⟨⟨rfl, rfl⟩, h⟩
    · rintro ⟨⟨rfl, rfl⟩, h⟩; exact ⟨rfl, rfl, h⟩

variable (sep : α)

/-- A normalized path: components joined by the separator, without a trailing separator. -/
def render : List (List α) → List α
  | [] => []
  | [c] => c
  | c :: d :: ds => c ++ sep :: render (d :: ds)

/-- No component contains the separator. -/
def SepFree (cs : List (List α)) : Prop := ∀ c ∈ cs, sep ∉ c

omit [DecidableEq α] in
theorem SepFree.tail {sep : α} {c : List α} {cs : List (List α)} (h : SepFree sep (c :: cs)) :
    SepFree sep cs := fun d hd => h d (List.mem_cons_of_mem c hd)

omit [DecidableEq α] in
theorem SepFree.head {sep : α} {c : List α} {cs : List (List α)} (h : SepFree sep (c :: cs)) :
    sep ∉ c := h c List.mem_cons_self

theorem startsWith_nil_left {p : List α} (hp : p ≠ []) : startsWith ([] : List α) p = false := by
  cases p with
  | nil => exact absurd rfl hp
  | cons _ _ => rfl

/-- **`Within` is containment.** For normalized paths, "child starts with parent plus a separator" holds
    exactly when the child has the parent's components followed by at least one more. -/
theorem within_iff : ∀ (parent child : List (List α)), SepFree sep parent → SepFree sep child →
    parent ≠ [] →
    (startsWith (render sep child) (render sep parent ++ [sep]) = true ↔ ∃ t, t ≠ [] ∧ child = parent ++ t)
  | [], _, _, _, h => absurd rfl h
  | [x], [], _, _, _ => by
    simp [render, startsWith_nil_left (p := x ++ [sep]) (by simp)]
  | [x], [y], _, hc, _ => by
    simp only [render, startsWith_false_of_sep hc.head (by simp : sep ∈ x ++ [sep])]
    simp
  | [x], y :: z :: zs, hp, hc, _ => by
    have h := startsWith_component (sep := sep) [] (render sep (z :: zs)) hp.head hc.head
    simp only [render] at h ⊢
    rw [h]
    simp only [startsWith, and_true]
    constructor
    · rintro rfl; exact ⟨z :: zs, by simp, rfl⟩
    · rintro ⟨t, _, h⟩; simp at h; exact h.1.symm
  | x :: q :: qs, [], _, _, _ => by
    simp only [render]
    rw [startsWith_nil_left (by simp)]
    simp
  | x :: q :: qs, [y], _, hc, _ => by
    simp only [render]
    rw [startsWith_false_of_sep hc.head (by simp)]
    simp
  | x :: q :: qs, y :: z :: zs, hp, hc, _ => by
    have ih := within_iff (q :: qs) (z :: zs) hp.tail hc.tail (by simp)
    have h := startsWith_component (sep := sep) (render sep (q :: qs) ++ [sep]) (render sep (z :: zs))
      hp.head hc.head
    simp only [render, List.append_assoc, List.cons_append] at h ih ⊢
    rw [h, ih]
    constructor
    · rintro ⟨hxy, t, ht, h⟩
      exact ⟨t, ht, by rw [hxy, h]⟩
    · rintro ⟨t, ht, h⟩
      exact ⟨(List.cons.inj h).1.symm, t, ht, (List.cons.inj h).2⟩

omit [DecidableEq α] in
theorem render_map {β : Type} (f : α → β) : ∀ cs : List (List α),
    (render sep cs).map f = render (f sep) (cs.map (·.map f))
  | [] => rfl
  | [_] => rfl
  | c :: d :: ds => by
    simp only [render, List.map_append, List.map_cons, render_map f (d :: ds)]

/-- **Case-insensitive `Within`.** `OrdinalIgnoreCase` compares characters after a case mapping `f`. As long
    as the mapping never turns another character into the separator, the test still means containment, now
    of the case-folded components (which is how Windows compares names). -/
theorem within_iff_folded (f : α → α) (hf : ∀ a, f a = f sep → a = sep)
    (parent child : List (List α)) (hp : SepFree sep parent) (hc : SepFree sep child) (hne : parent ≠ []) :
    startsWith ((render sep child).map f) ((render sep parent ++ [sep]).map f) = true ↔
      ∃ t, t ≠ [] ∧ child.map (·.map f) = parent.map (·.map f) ++ t := by
  have folded : ∀ cs : List (List α), SepFree sep cs → SepFree (f sep) (cs.map (·.map f)) := by
    intro cs h c hc hmem
    rw [List.mem_map] at hc
    obtain ⟨d, hd, rfl⟩ := hc
    rw [List.mem_map] at hmem
    obtain ⟨a, ha, hfa⟩ := hmem
    exact h d hd (hf a hfa ▸ ha)
  rw [List.map_append, render_map, render_map]
  exact within_iff (f sep) _ _ (folded _ hp) (folded _ hc) (by simpa using hne)

end StringTest

/-- Without the appended separator the test would be wrong: `C:\app2` would count as inside `C:\app`. -/
theorem naive_prefix_unsound :
    startsWith (render '\\' ["C:".toList, "app2".toList]) (render '\\' ["C:".toList, "app".toList]) = true ∧
    ¬ ∃ t, t ≠ [] ∧ ["C:".toList, "app2".toList] = ["C:".toList, "app".toList] ++ t := by
  refine ⟨by decide, ?_⟩
  rintro ⟨t, _, h⟩
  simp at h

/-- With the separator appended, as the code does, the same pair is correctly rejected. -/
theorem separator_prefix_rejects_sibling :
    startsWith (render '\\' ["C:".toList, "app2".toList]) (render '\\' ["C:".toList, "app".toList] ++ ['\\'])
      = false := by decide

/-! ## Part 2: what the guards guarantee -/

section Layout
variable {α : Type}

abbrev Path (α : Type) := List (List α)

/-- `Under p c`: `c` lies strictly inside directory `p`. This is what `Within(c, p)` tests. -/
def Under (p c : Path α) : Prop := ∃ t, t ≠ [] ∧ c = p ++ t

/-- `AtOrUnder p c`: `c` is `p` or lies inside it. Writing `p` changes `c` when `c = p`; removing the
    directory `p` removes every such `c`. -/
def AtOrUnder (p c : Path α) : Prop := ∃ t, c = p ++ t

/-- Two prefixes of the same path are comparable. -/
theorem prefixes_comparable {β : Type} :
    ∀ {p q t u : List β}, p ++ t = q ++ u → (∃ v, q = p ++ v) ∨ (∃ v, p = q ++ v)
  | [], q, _, _, _ => Or.inl ⟨q, rfl⟩
  | a :: p, [], _, _, _ => Or.inr ⟨a :: p, rfl⟩
  | a :: p, b :: q, t, u, h => by
    simp only [List.cons_append, List.cons.injEq] at h
    obtain ⟨rfl, h⟩ := h
    rcases prefixes_comparable h with ⟨v, rfl⟩ | ⟨v, rfl⟩
    · exact Or.inl ⟨v, rfl⟩
    · exact Or.inr ⟨v, rfl⟩

/-- Fixed entries of the per-user data directory (`%LOCALAPPDATA%\DeepSeekDesktop` or
    `DEEPSEEK_DESKTOP_DATA_DIR`): `settings.dpapi`, `updates\<session>`, `runtime\<id>`. -/
structure Layout (α : Type) where
  install : Path α
  dataRoot : Path α
  settingsFile : List α
  updatesDir : List α
  runtimeDir : List α

def Layout.settings (L : Layout α) : Path α := L.dataRoot ++ [L.settingsFile]
def Layout.session (L : Layout α) (g : List α) : Path α := L.dataRoot ++ [L.updatesDir, g]
def Layout.runtime (L : Layout α) (g : List α) : Path α := L.dataRoot ++ [L.runtimeDir, g]

/-- Every file system write, replacement or removal made by an update or by runtime cleanup. -/
inductive Effect (α : Type) where
  /-- In the installation: replacing or creating a package file, its `.update-<guid>` temporary, deleting
      a newly added file, a stale temporary or a private-runtime file the staged runtime lacks, or removing a
      directory the installer created or emptied. -/
  | install (rel : Path α)
  /-- In an update session: the download, `staged`, `backup`, `plan.json`, the `ready`, `failed` and
      `complete` markers, or removing the whole session (`rel = []`). -/
  | session (g : List α) (rel : Path α)
  /-- Removing a runtime directory that holds the engine's temporary TOML and log (`rel = []`). -/
  | runtime (g : List α) (rel : Path α)

def Effect.target (L : Layout α) : Effect α → Path α
  | .install rel => L.install ++ rel
  | .session g rel => L.session g ++ rel
  | .runtime g rel => L.runtime g ++ rel

/-- Installer paths are relative paths of package files, which are never empty. -/
def Effect.Admissible : Effect α → Prop
  | .install rel => rel ≠ []
  | .session _ _ => True
  | .runtime _ _ => True

/-- The guard in `UpdateService.PrepareAsync`: the data directory is neither the installation directory
    nor inside it (`Within(PrivateStorage.Root, install) || Root == install` is rejected). -/
def DataOutsideInstall (L : Layout α) : Prop := L.dataRoot ≠ L.install ∧ ¬ Under L.install L.dataRoot

/-- **Settings safety.** Under the `PrepareAsync` guard, no step of an update and no runtime cleanup can
    write, replace or delete `settings.dpapi`, or remove a directory that contains it. -/
theorem settings_untouched (L : Layout α) (hg : DataOutsideInstall L) (e : Effect α)
    (he : e.Admissible) : ¬ AtOrUnder (e.target L) L.settings := by
  rintro ⟨u, hu⟩
  cases e with
  | install rel =>
    have hrel : rel ≠ [] := he
    simp only [Effect.target, Layout.settings, List.append_assoc] at hu
    rcases prefixes_comparable hu with ⟨v, hv⟩ | ⟨v, hv⟩
    · -- the installation is inside the data directory: the remaining path must be the settings name
      rw [hv, List.append_assoc] at hu
      have hl := congrArg List.length (List.append_cancel_left hu)
      simp only [List.length_singleton, List.length_append] at hl
      have : rel.length ≠ 0 := by simpa using hrel
      have hv0 : v = [] := List.eq_nil_of_length_eq_zero (by omega)
      exact hg.1 (by simp [hv, hv0])
    · -- the data directory is the installation or inside it: both are rejected by the guard
      cases v with
      | nil => exact hg.1 (by simpa using hv)
      | cons w ws => exact hg.2 ⟨w :: ws, by simp, hv⟩
  | session g rel =>
    simp only [Effect.target, Layout.session, Layout.settings, List.append_assoc] at hu
    have hl := congrArg List.length (List.append_cancel_left hu)
    simp at hl
  | runtime g rel =>
    simp only [Effect.target, Layout.runtime, Layout.settings, List.append_assoc] at hu
    have hl := congrArg List.length (List.append_cancel_left hu)
    simp at hl

/-- The guard in `ValidateInstall`: the installation and the session differ and neither contains the
    other (`target.Equals(session) || Within(target, session) || Within(session, target)` is rejected). -/
def Separated (install session : Path α) : Prop :=
  install ≠ session ∧ ¬ Under install session ∧ ¬ Under session install

/-- **Install and session never overlap.** Replacing installed files cannot touch the staged package or the
    backup being read and written, and staging or backing up cannot touch an installed file. -/
theorem separated_disjoint {install session : Path α} (h : Separated install session) (r₁ r₂ : Path α) :
    install ++ r₁ ≠ session ++ r₂ := by
  intro heq
  rcases prefixes_comparable heq with ⟨v, hv⟩ | ⟨v, hv⟩
  · cases v with
    | nil => exact h.1 (by simpa using hv.symm)
    | cons w ws => exact h.2.1 ⟨w :: ws, by simp, hv⟩
  · cases v with
    | nil => exact h.1 (by simpa using hv)
    | cons w ws => exact h.2.2 ⟨w :: ws, by simp, hv⟩

/-- Inside a session, staged files and backups live in different subdirectories, so restoring a backup
    never reads a file the installer is still copying from, and vice versa. -/
theorem staged_backup_disjoint {session : Path α} {staged backup : List α} (hne : staged ≠ backup)
    (r₁ r₂ : Path α) : session ++ staged :: r₁ ≠ session ++ backup :: r₂ := by
  intro h
  have := List.append_cancel_left h
  simp only [List.cons.injEq] at this
  exact hne this.1

end Layout

end EveProxy.Update
