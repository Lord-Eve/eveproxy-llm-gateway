import EveProxy.Update.Paths

/-
  ZIP entries of an update package cannot escape the staging directory.

  `UpdatePackage.ReadEntries`, which reads the full package (`ExtractVerified`) and every component package
  (`ExtractComponent`), replaces `\` by `/` in each entry name, strips the release prefix, splits the rest on
  `/`, checks every part (`CheckRelative`, which also checks every path of the release manifest), and the
  entry is extracted to `Path.Combine(destination, relative)`. The part checks
  are a mirror of the C# code whose constants (forbidden characters, control threshold, device names) are
  extracted from the source. We model how Windows resolves the combined path (rooted second argument,
  `.`/`..`, trailing dots and spaces) and prove that every accepted entry lands strictly inside the
  destination with its name unchanged, and that every documented device name is rejected.
-/
namespace EveProxy.Update.Zip
open EveProxy.Update

/-- The checks and constants of `CheckRelative` and `ReadEntries`, as found in the C# source. -/
structure ZipRules where
  /-- Characters rejected in any part: `":<>\"|?*".Contains(c)`. -/
  forbidden : List Char
  /-- Parts with a character below this code point are rejected: `c < 32`. -/
  controlBelow : Nat
  /-- Device names rejected, case-insensitively, before the first dot (expanded regex alternatives). -/
  reserved : List String
  rejectsEmpty : Bool
  rejectsDotNames : Bool
  rejectsTrailingDot : Bool
  rejectsTrailingSpace : Bool
  /-- `entry.FullName.Replace('\\', '/')` happens before splitting on `/`. -/
  normalizesBackslash : Bool
  deriving Repr, DecidableEq

def lastChar (p : List Char) : Option Char := p.reverse.head?

/-- The name before the first dot: Windows maps `NUL.txt` and `NUL.tar.gz` to `NUL`. -/
def baseName (p : List Char) : List Char := p.takeWhile (· ≠ '.')

def upperAscii (c : Char) : Char := if 97 ≤ c.toNat ∧ c.toNat ≤ 122 then Char.ofNat (c.toNat - 32) else c

def matchesDevice (names : List String) (p : List Char) : Bool :=
  names.any fun n => (baseName p).map upperAscii == n.toList

/-- A path part that the C# code accepts. -/
def Accepted (z : ZipRules) (p : List Char) : Prop :=
  (z.rejectsEmpty = true → p ≠ []) ∧
  (z.rejectsDotNames = true → p ≠ ['.'] ∧ p ≠ ['.', '.']) ∧
  (z.rejectsTrailingDot = true → lastChar p ≠ some '.') ∧
  (z.rejectsTrailingSpace = true → lastChar p ≠ some ' ') ∧
  (∀ c ∈ p, z.controlBelow ≤ c.toNat ∧ c ∉ z.forbidden) ∧
  matchesDevice z.reserved p = false

/-- The checks that must be present for the containment theorem. -/
def ChecksPresent (z : ZipRules) : Prop :=
  z.rejectsEmpty = true ∧ z.rejectsDotNames = true ∧ z.rejectsTrailingDot = true ∧
  z.rejectsTrailingSpace = true ∧ z.normalizesBackslash = true ∧ ':' ∈ z.forbidden

/-! ### Splitting an entry name -/

/-- `string.Split(d)`. -/
def splitOn (d : Char) : List Char → List (List Char)
  | [] => [[]]
  | c :: s =>
    if c = d then [] :: splitOn d s
    else match splitOn d s with
      | [] => [[c]]
      | p :: ps => (c :: p) :: ps

theorem splitOn_ne_nil (d : Char) : ∀ s, splitOn d s ≠ []
  | [] => by simp [splitOn]
  | c :: s => by
    unfold splitOn
    split
    · simp
    · split <;> simp

/-- Every part of a split is free of the delimiter and made of characters from the input. -/
theorem splitOn_parts (d : Char) : ∀ (s : List Char), ∀ p ∈ splitOn d s, d ∉ p ∧ ∀ x ∈ p, x ∈ s
  | [], p, hp => by simp [splitOn] at hp; subst hp; simp
  | c :: s, p, hp => by
    unfold splitOn at hp
    split at hp
    · simp only [List.mem_cons] at hp
      rcases hp with rfl | hp
      · simp
      · have := splitOn_parts d s p hp
        exact ⟨this.1, fun x hx => List.mem_cons_of_mem c (this.2 x hx)⟩
    · rename_i hcd
      split at hp
      · simp only [List.mem_singleton] at hp; subst hp
        simp [Ne.symm hcd]
      · rename_i q qs hsplit
        simp only [List.mem_cons] at hp
        have ih := fun r hr => splitOn_parts d s r (by rw [hsplit]; exact hr)
        rcases hp with rfl | hp
        · have hq := ih q (by simp)
          refine ⟨?_, ?_⟩
          · simp only [List.mem_cons, not_or]; exact ⟨Ne.symm hcd, hq.1⟩
          · intro x hx
            simp only [List.mem_cons] at hx
            rcases hx with rfl | hx
            · exact List.mem_cons_self
            · exact List.mem_cons_of_mem c (hq.2 x hx)
        · have := ih p (by simp [hp])
          exact ⟨this.1, fun x hx => List.mem_cons_of_mem c (this.2 x hx)⟩

def slashes (s : List Char) : List Char := s.map fun c => if c = '\\' then '/' else c

/-- Parts of `name.Replace('\\', '/').Split('/')` contain neither separator. -/
theorem parts_separator_free (s : List Char) : ∀ p ∈ splitOn '/' (slashes s), '/' ∉ p ∧ '\\' ∉ p := by
  intro p hp
  have h := splitOn_parts '/' (slashes s) p hp
  refine ⟨h.1, fun hb => ?_⟩
  have := h.2 '\\' hb
  simp only [slashes, List.mem_map] at this
  obtain ⟨c, _, hc⟩ := this
  split at hc <;> simp_all

/-! ### How Windows resolves the extraction target -/

def trailingJunk (c : Char) : Bool := c == '.' || c == ' '

/-- Win32 drops trailing dots and spaces of a name. -/
def stripTrailing (p : List Char) : List Char := (p.reverse.dropWhile trailingJunk).reverse

/-- Relative components resolved against a base directory: `.` is skipped, `..` goes up (never above the
    volume), other names lose trailing dots and spaces, and names that become empty are skipped. -/
def resolve : Path Char → List (List Char) → Path Char
  | base, [] => base
  | base, p :: ps =>
    if p = ['.'] then resolve base ps
    else if p = ['.', '.'] then resolve (if base.length > 1 then base.dropLast else base) ps
    else if stripTrailing p = [] then resolve base ps
    else resolve (base ++ [stripTrailing p]) ps

/-- `Path.IsPathRooted` on Windows: a leading separator or a drive letter. -/
def isRooted : List Char → Bool
  | c :: rest => c == '\\' || c == '/' || rest.head? == some ':'
  | [] => false

/-- `Path.Combine(destination, relative)` followed by Win32 resolution. A rooted relative path replaces the
    destination entirely, which is how a crafted entry would escape. -/
def extractTarget (base : Path Char) (parts : List (List Char)) : Path Char :=
  if isRooted (render '\\' parts) then [render '\\' parts] else resolve base parts

/-- Unchecked entries do escape: `..` leaves the directory and a drive-qualified name replaces it. -/
theorem unchecked_entries_escape :
    extractTarget ["C:".toList, "stage".toList] [['.', '.'], "evil".toList] = ["C:".toList, "evil".toList] ∧
    extractTarget ["C:".toList, "stage".toList] ["D:evil".toList] = ["D:evil".toList] := by
  decide

theorem stripTrailing_of_last {p : List Char} (hne : p ≠ []) (hd : lastChar p ≠ some '.')
    (hs : lastChar p ≠ some ' ') : stripTrailing p = p := by
  unfold stripTrailing lastChar at *
  cases h : p.reverse with
  | nil => simp_all
  | cons c r =>
    rw [h] at hd hs
    have hj : trailingJunk c = false := by
      simp only [List.head?_cons, ne_eq, Option.some.injEq] at hd hs
      simp [trailingJunk, hd, hs]
    rw [List.dropWhile_cons_of_neg (by simp [hj]), ← h, List.reverse_reverse]

theorem resolve_accepted (z : ZipRules) (hz : ChecksPresent z) :
    ∀ (base : Path Char) (parts : List (List Char)), (∀ p ∈ parts, Accepted z p) →
      resolve base parts = base ++ parts
  | base, [], _ => by simp [resolve]
  | base, p :: ps, h => by
    have hp := h p List.mem_cons_self
    have hne := hp.1 hz.1
    have hdots := hp.2.1 hz.2.1
    have hstrip := stripTrailing_of_last hne (hp.2.2.1 hz.2.2.1) (hp.2.2.2.1 hz.2.2.2.1)
    have rest := resolve_accepted z hz (base ++ [p]) ps (fun q hq => h q (List.mem_cons_of_mem p hq))
    simp only [resolve, hdots.1, hdots.2, ite_false, hstrip, hne]
    simpa using rest

theorem not_rooted (z : ZipRules) (hz : ChecksPresent z) (parts : List (List Char))
    (hsep : ∀ p ∈ parts, '/' ∉ p ∧ '\\' ∉ p) (hacc : ∀ p ∈ parts, Accepted z p) :
    isRooted (render '\\' parts) = false := by
  match parts with
  | [] => rfl
  | p :: ps =>
    have hp := hacc p List.mem_cons_self
    have hne := hp.1 hz.1
    obtain ⟨c, r, rfl⟩ : ∃ c r, p = c :: r := by
      cases p with
      | nil => exact absurd rfl hne
      | cons c r => exact ⟨c, r, rfl⟩
    have hs := hsep _ List.mem_cons_self
    have hc1 : c ≠ '\\' := fun h => hs.2 (h ▸ List.mem_cons_self)
    have hc2 : c ≠ '/' := fun h => hs.1 (h ▸ List.mem_cons_self)
    have hcolon : ∀ x ∈ r, x ≠ ':' := by
      intro x hx hxc
      exact (hp.2.2.2.2.1 x (List.mem_cons_of_mem c hx)).2 (hxc ▸ hz.2.2.2.2.2)
    have tail : ∀ tl : List Char, (tl = [] ∨ tl.head? = some '\\') → (r ++ tl).head? ≠ some ':' := by
      intro tl htl
      cases r with
      | cons x xs => simpa using hcolon x List.mem_cons_self
      | nil => rcases htl with rfl | h <;> simp_all
    cases ps with
    | nil =>
      simpa [render, isRooted, hc1, hc2] using tail [] (Or.inl rfl)
    | cons q qs =>
      simpa [render, isRooted, hc1, hc2] using tail ('\\' :: render '\\' (q :: qs)) (Or.inr rfl)

/-- **No ZIP slip.** If the checks are present and every part of an entry is accepted, the entry is
    extracted strictly inside the destination, under exactly its own name. -/
theorem accepted_entry_contained (z : ZipRules) (hz : ChecksPresent z) (base : Path Char)
    (name : List Char) (hacc : ∀ p ∈ splitOn '/' (slashes name), Accepted z p) :
    extractTarget base (splitOn '/' (slashes name)) = base ++ splitOn '/' (slashes name) ∧
    Under base (extractTarget base (splitOn '/' (slashes name))) := by
  have hroot := not_rooted z hz _ (parts_separator_free name) hacc
  have hres := resolve_accepted z hz base _ hacc
  have heq : extractTarget base (splitOn '/' (slashes name)) = base ++ splitOn '/' (slashes name) := by
    simp [extractTarget, hroot, hres]
  exact ⟨heq, ⟨_, splitOn_ne_nil '/' _, heq⟩⟩

/-! ### Device names -/

/-- Reserved device names from Microsoft Learn, "Naming Files, Paths, and Namespaces": CON, PRN, AUX, NUL,
    COM1–COM9, COM¹, COM², COM³, LPT1–LPT9, LPT¹, LPT², LPT³ ("reserved in every directory"), also when
    followed by an extension. -/
def documentedDeviceNames : List String :=
  ["CON", "PRN", "AUX", "NUL"] ++
    (["COM", "LPT"].flatMap fun d => ["1", "2", "3", "4", "5", "6", "7", "8", "9", "¹", "²", "³"].map (d ++ ·))

def DeviceNamesCovered (z : ZipRules) : Prop := ∀ n ∈ documentedDeviceNames, n ∈ z.reserved

/-! ### Decidability, so the rules can be checked by `decide` -/

instance (x : ZipRules) : Decidable (ChecksPresent x) := by unfold ChecksPresent; infer_instance
instance (x : ZipRules) : Decidable (DeviceNamesCovered x) := by unfold DeviceNamesCovered; infer_instance

/-- Every documented device name, in any letter case and with any extension, is rejected. -/
theorem device_names_rejected (z : ZipRules) (hz : DeviceNamesCovered z) (p : List Char)
    (hdev : matchesDevice documentedDeviceNames p = true) : ¬ Accepted z p := by
  intro hp
  have hz' : matchesDevice z.reserved p = true := by
    simp only [matchesDevice, List.any_eq_true] at hdev ⊢
    obtain ⟨n, hn, h⟩ := hdev
    exact ⟨n, hz n hn, h⟩
  rw [hp.2.2.2.2.2] at hz'
  exact Bool.false_ne_true hz'

end EveProxy.Update.Zip
