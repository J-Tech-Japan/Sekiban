/-!
# Enrollment: one event, two aggregates

Enrolling a student is one decision about a student and a classroom, and one event with the tags of both.
Both sides keep a list and a limit. This file proves, for any number of students and classrooms, that the
two lists never disagree and that no limit is exceeded. It mirrors `StudentState`, the two classroom
states, their deciders and the two enrollment handlers.
-/

namespace Enrollment

abbrev Student := Nat
abbrev ClassRoom := Nat

/-- The limits are chosen when a student or a classroom is created, and never change. -/
structure Limits where
  classes : Student → Nat
  students : ClassRoom → Nat

structure State where
  classesOf : Student → List ClassRoom
  studentsIn : ClassRoom → List Student

def initial : State := ⟨fun _ => [], fun _ => []⟩

inductive Event
  | enrolled (s : Student) (c : ClassRoom)
  | dropped (s : Student) (c : ClassRoom)

/-- Replace one entry. -/
def set (f : Nat → List Nat) (key : Nat) (value : List Nat) : Nat → List Nat :=
  fun k => if k = key then value else f k

/-- One event changes both sides. -/
def State.evolve (x : State) : Event → State
  | .enrolled s c => ⟨set x.classesOf s (x.classesOf s ++ [c]), set x.studentsIn c (x.studentsIn c ++ [s])⟩
  | .dropped s c =>
    ⟨set x.classesOf s ((x.classesOf s).filter (· ≠ c)), set x.studentsIn c ((x.studentsIn c).filter (· ≠ s))⟩

/-- What the handlers look at before they decide. -/
structure Situation where
  studentListsClassRoom : Bool
  classRoomListsStudent : Bool
  studentAtLimit : Bool
  classRoomAtLimit : Bool

def State.situation (x : State) (max : Limits) (s : Student) (c : ClassRoom) : Situation where
  studentListsClassRoom := (x.classesOf s).contains c
  classRoomListsStudent := (x.studentsIn c).contains s
  studentAtLimit := max.classes s ≤ (x.classesOf s).length
  classRoomAtLimit := max.students c ≤ (x.studentsIn c).length

def Situation.canEnroll (now : Situation) : Bool :=
  !now.studentListsClassRoom && !now.classRoomListsStudent && !now.studentAtLimit && !now.classRoomAtLimit

def Situation.canDrop (now : Situation) : Bool :=
  now.studentListsClassRoom && now.classRoomListsStudent

/-- `History max x`: some sequence of accepted commands led to `x`. -/
inductive History (max : Limits) : State → Prop
  | start : History max initial
  | enroll {x s c} : History max x → (x.situation max s c).canEnroll → History max (x.evolve (.enrolled s c))
  | drop {x s c} : History max x → (x.situation max s c).canDrop → History max (x.evolve (.dropped s c))

/-! ## What is proved -/

/-- A student lists a classroom exactly when the classroom lists the student. -/
theorem sides_agree {max x} (h : History max x) : ∀ s c, c ∈ x.classesOf s ↔ s ∈ x.studentsIn c := by
  induction h with
  | start => simp [initial]
  | @enroll x s₀ c₀ _ _ ih | @drop x s₀ c₀ _ _ ih =>
    intro s c
    have := ih s c
    by_cases hs : s = s₀ <;> by_cases hc : c = c₀ <;> simp_all [State.evolve, set]

/-- No student has too many classes, and no classroom too many students. -/
theorem limits_hold {max x} (h : History max x) :
    (∀ s, (x.classesOf s).length ≤ max.classes s) ∧ (∀ c, (x.studentsIn c).length ≤ max.students c) := by
  induction h with
  | start => simp [initial]
  | @enroll x s₀ c₀ _ ok ih =>
    simp only [Situation.canEnroll, State.situation, Bool.and_eq_true, Bool.not_eq_true',
      decide_eq_false_iff_not, Nat.not_le] at ok
    refine ⟨fun s => ?_, fun c => ?_⟩
    · by_cases hs : s = s₀
      · subst hs; simp [State.evolve, set]; omega
      · simpa [State.evolve, set, hs] using ih.1 s
    · by_cases hc : c = c₀
      · subst hc; simp [State.evolve, set]; omega
      · simpa [State.evolve, set, hc] using ih.2 c
  | @drop x s₀ c₀ _ _ ih =>
    refine ⟨fun s => ?_, fun c => ?_⟩
    · by_cases hs : s = s₀
      · subst hs; simpa [State.evolve, set] using Nat.le_trans (List.length_filter_le ..) (ih.1 s)
      · simpa [State.evolve, set, hs] using ih.1 s
    · by_cases hc : c = c₀
      · subst hc; simpa [State.evolve, set] using Nat.le_trans (List.length_filter_le ..) (ih.2 c)
      · simpa [State.evolve, set, hc] using ih.2 c

/-- No dead end: whoever is on a list can be dropped. -/
theorem enrolled_can_drop {max x} (h : History max x) {s c} (listed : c ∈ x.classesOf s) :
    (x.situation max s c).canDrop := by
  simp [Situation.canDrop, State.situation, listed, (sides_agree h s c).mp listed]

theorem filter_append_self {l : List Nat} {a : Nat} (h : a ∉ l) : (l ++ [a]).filter (· ≠ a) = l := by
  rw [List.filter_append, List.filter_eq_self.mpr]
  · simp
  · intro b hb; simp; rintro rfl; exact h hb

/-- Dropping makes up for a wrong enrollment: it is accepted, and both sides are as before. -/
theorem drop_undoes_enroll {max x} (h : History max x) {s c} (ok : (x.situation max s c).canEnroll) :
    ((x.evolve (.enrolled s c)).situation max s c).canDrop ∧
      (x.evolve (.enrolled s c)).evolve (.dropped s c) = x := by
  refine ⟨enrolled_can_drop (.enroll h ok) (by simp [State.evolve, set]), ?_⟩
  simp only [Situation.canEnroll, State.situation, Bool.and_eq_true, Bool.not_eq_true',
    List.contains_eq_mem, decide_eq_false_iff_not] at ok
  rcases x with ⟨f, g⟩
  simp only [State.evolve]
  congr 1 <;> funext k
  · by_cases hk : k = s
    · subst hk; simpa [set] using filter_append_self ok.1.1.1
    · simp [set, hk]
  · by_cases hk : k = c
    · subst hk; simpa [set] using filter_append_self ok.1.1.2
    · simp [set, hk]

/-! ## The table for C#

The decisions depend only on the situation. Since both sides agree, there are eight of them.
-/

def situations : List Situation :=
  [false, true].flatMap fun enrolled => [false, true].flatMap fun studentAtLimit =>
    [false, true].map fun classRoomAtLimit => ⟨enrolled, enrolled, studentAtLimit, classRoomAtLimit⟩

/-- No situation is missing. -/
theorem situations_are_complete {max x} (h : History max x) (s : Student) (c : ClassRoom) :
    x.situation max s c ∈ situations := by
  have agree : (x.situation max s c).studentListsClassRoom = (x.situation max s c).classRoomListsStudent := by
    simp [State.situation, sides_agree h s c]
  revert agree
  generalize x.situation max s c = now
  rcases now with ⟨a, b, d, e⟩
  cases a <;> cases b <;> cases d <;> cases e <;> simp [situations]

end Enrollment
