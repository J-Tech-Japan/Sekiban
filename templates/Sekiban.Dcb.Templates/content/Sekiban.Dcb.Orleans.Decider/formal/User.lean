/-!
# The user state machine

It mirrors `UserDirectoryState`, its deciders and the command handlers.
-/

namespace User

/-! ## States -/

/-- `UserDirectoryState`. -/
inductive State
  | empty | active | deactivated
  deriving DecidableEq, Repr

def initial : State := .empty

/-! ## Events and evolve -/

inductive Event
  | registered | profileUpdated | deactivated | reactivated
  deriving DecidableEq, Repr

/-- The next state. `none` means that the state ignores the event. -/
def State.evolve : State → Event → Option State
  | .empty, .registered => some .active
  | .active, .profileUpdated => some .active
  | .active, .deactivated => some .deactivated
  | .deactivated, .reactivated => some .active
  -- Ignored
  | .active, .registered | .deactivated, .registered => none
  | .empty, .profileUpdated | .deactivated, .profileUpdated => none
  | .empty, .deactivated | .deactivated, .deactivated => none
  | .empty, .reactivated | .active, .reactivated => none

/-! ## Commands and decide -/

inductive Command
  | register | updateLimit | deactivate | reactivate
  deriving DecidableEq, Repr

/-- The event that a command writes. `none` means that the command is rejected. -/
def decide : State → Command → Option Event
  | .empty, .register => some .registered
  | .active, .updateLimit => some .profileUpdated
  | .active, .deactivate => some .deactivated
  | .deactivated, .reactivate => some .reactivated
  -- Rejected
  | .active, .register | .deactivated, .register => none
  | .empty, .updateLimit | .deactivated, .updateLimit => none
  | .empty, .deactivate | .deactivated, .deactivate => none
  | .empty, .reactivate | .active, .reactivate => none

/-- Run one command: decide, then apply its event. -/
def State.run (s : State) (c : Command) : Option State := (decide s c).bind s.evolve

/-! ## What is proved -/

/-- No event is ignored. An accepted command changes the state. A new limit changes only a value, which the
model does not contain. -/
theorem accepted_command_changes_state (s : State) (c : Command) {e} (accepted : decide s c = some e) :
    ∃ s', s.evolve e = some s' ∧ (c = .updateLimit ∨ s' ≠ s) := by
  cases s <;> cases c <;> simp_all [decide] <;> subst accepted <;> simp [State.evolve]

/-- Reactivating gives back exactly what deactivating took away. -/
theorem reactivate_undoes_deactivate (s s' : State) (hd : s.run .deactivate = some s') :
    s'.run .reactivate = some s := by
  cases s <;> simp_all [State.run, decide, State.evolve] <;> subst hd <;> simp [State.evolve]

/-- For every event: the command that makes up for it when it was a mistake. No event is final. -/
def correction : Event → Command
  | .registered => .deactivate
  | .profileUpdated => .updateLimit
  | .deactivated => .reactivate
  | .reactivated => .deactivate

/-- The answers in `correction` are true: right after a command wrote an event, the correcting command is
accepted. -/
theorem corrections_work (s s' : State) (c : Command) {e} (hd : decide s c = some e)
    (he : s.evolve e = some s') : (decide s' (correction e)).isSome := by
  cases s <;> cases c <;> simp_all [decide] <;> subst hd <;> simp_all [State.evolve] <;> subst he <;> rfl

/-! ## The table for C# -/

/-- Every state, with commands that lead to it. -/
def paths : List (State × List Command) := [
  (.empty, []),
  (.active, [.register]),
  (.deactivated, [.register, .deactivate])]

/-- The paths are right. -/
theorem paths_lead_there : ∀ p ∈ paths, p.2.foldlM State.run initial = some p.1 := by
  intro p hp
  simp [paths] at hp
  rcases hp with rfl | rfl | rfl <;> rfl

/-- No state is missing. -/
theorem paths_are_complete (s : State) : s ∈ paths.map (·.1) := by
  cases s <;> simp [paths]

end User
