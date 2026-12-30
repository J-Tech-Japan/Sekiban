/-!
# The user state machine

A user has a directory entry and an access entry, with their own tags. This file models both together,
because deactivating a user has to change both. It mirrors `UserDirectoryState`, `UserAccessState`, their
deciders and the command handlers.
-/

namespace User

/-! ## States -/

/-- `UserDirectoryState`. -/
inductive Directory
  | empty | active | deactivated
  deriving DecidableEq, Repr

/-- `UserAccessState`. The model follows one role: roles do not influence each other. -/
inductive Access
  | empty
  | active (hasRole : Bool)
  | deactivated (hasRole : Bool)
  deriving DecidableEq, Repr

structure State where
  directory : Directory
  access : Access
  deriving DecidableEq, Repr

def initial : State := ⟨.empty, .empty⟩

/-! ## Events and evolve -/

inductive Event
  | registered | profileUpdated | deactivated | reactivated
  | accessGranted | roleGranted | roleRevoked | accessDeactivated | accessReactivated
  deriving DecidableEq, Repr

/-- The next directory state. `none` means that the state ignores the event. -/
def Directory.evolve : Directory → Event → Option Directory
  | .empty, .registered => some .active
  | .active, .profileUpdated => some .active
  | .active, .deactivated => some .deactivated
  | .deactivated, .reactivated => some .active
  -- Ignored
  | .active, .registered | .deactivated, .registered => none
  | .empty, .profileUpdated | .deactivated, .profileUpdated => none
  | .empty, .deactivated | .deactivated, .deactivated => none
  | .empty, .reactivated | .active, .reactivated => none
  | _, .accessGranted | _, .roleGranted | _, .roleRevoked | _, .accessDeactivated
  | _, .accessReactivated => none

/-- The next access state. `none` means that the state ignores the event. -/
def Access.evolve : Access → Event → Option Access
  | .empty, .accessGranted => some (.active true)
  | .active false, .roleGranted => some (.active true)
  | .active true, .roleRevoked => some (.active false)
  | .active r, .accessDeactivated => some (.deactivated r)
  | .deactivated r, .accessReactivated => some (.active r)
  -- Ignored
  | .active _, .accessGranted | .deactivated _, .accessGranted => none
  | .empty, .roleGranted | .active true, .roleGranted | .deactivated _, .roleGranted => none
  | .empty, .roleRevoked | .active false, .roleRevoked | .deactivated _, .roleRevoked => none
  | .empty, .accessDeactivated | .deactivated _, .accessDeactivated => none
  | .empty, .accessReactivated | .active _, .accessReactivated => none
  | _, .registered | _, .profileUpdated | _, .deactivated | _, .reactivated => none

/-- Apply one event. `none` means that neither side reacts to it, so the event is lost. -/
def State.evolve (s : State) (e : Event) : Option State :=
  match s.directory.evolve e, s.access.evolve e with
  | none, none => none
  | d, a => some ⟨d.getD s.directory, a.getD s.access⟩

/-- Apply all events. `none` as soon as one of them is lost. -/
def State.evolveAll (s : State) : List Event → Option State
  | [] => some s
  | e :: es => (s.evolve e).bind (·.evolveAll es)

/-! ## Commands and decide -/

inductive Command
  | register | updateLimit | deactivate | reactivate | grantAccess | grantRole | revokeRole
  deriving DecidableEq, Repr

/-- The events that a command writes. `none` means that the command is rejected, and `some []` that it
has nothing to do. -/
def decide (s : State) : Command → Option (List Event)
  | .register => match s.directory with
    | .empty => some [.registered]
    | .active | .deactivated => none
  | .updateLimit => match s.directory with
    | .active => some [.profileUpdated]
    | .empty | .deactivated => none
  | .deactivate => match s.directory, s.access with
    | .active, .active _ => some [.deactivated, .accessDeactivated]
    | .active, .empty | .active, .deactivated _ => some [.deactivated]
    | .empty, _ | .deactivated, _ => none
  | .reactivate => match s.directory, s.access with
    | .deactivated, .deactivated _ => some [.reactivated, .accessReactivated]
    | .deactivated, .empty | .deactivated, .active _ => some [.reactivated]
    | .empty, _ | .active, _ => none
  | .grantAccess => match s.directory, s.access with
    | .active, .empty => some [.accessGranted]
    | .active, .active _ | .active, .deactivated _ | .empty, _ | .deactivated, _ => none
  | .grantRole => match s.access with
    | .active true => some []
    | .active false => some [.roleGranted]
    | .empty | .deactivated _ => none
  | .revokeRole => match s.access with
    | .active true => some [.roleRevoked]
    | .active false => some []
    | .empty | .deactivated _ => none

/-- Run one command: decide, then apply its events. -/
def State.run (s : State) (c : Command) : Option State := (decide s c).bind s.evolveAll

/-- `History es s`: some sequence of accepted commands wrote the events `es` and led to `s`. -/
inductive History : List Event → State → Prop
  | start : History [] initial
  | step {es s c new s'} :
      History es s → decide s c = some new → s.evolveAll new = some s' → History (es ++ new) s'

/-- The combinations of directory and access that can occur. -/
def State.consistent (s : State) : Bool :=
  match s.directory, s.access with
  | .empty, .empty | .active, .empty | .active, .active _ => true
  | .deactivated, .empty | .deactivated, .deactivated _ => true
  | _, _ => false

/-- Split into every state and command, and compute. -/
macro "every_case" : tactic =>
  `(tactic| (rintro ⟨d, a⟩ c; cases d <;> rcases a with _ | r | r <;> (try cases r) <;> cases c <;>
     simp_all +decide [State.consistent, decide, State.run, State.evolveAll, State.evolve,
       Directory.evolve, Access.evolve]))

theorem run_consistent : ∀ (s : State) (c : Command), s.consistent → ∀ s', s.run c = some s' → s'.consistent := by
  every_case

theorem history_consistent {es s} (h : History es s) : s.consistent := by
  induction h with
  | start => rfl
  | @step es s c new s' _ hd he ih => exact run_consistent s c ih s' (by simp [State.run, hd, he])

/-! ## What is proved -/

/-- A user who is not active in the directory has no active access. Without the check of the directory in
`grantAccess`, this proof fails: a deactivated user could receive access. -/
theorem no_access_without_active_user {es s} (h : History es s) (inactive : s.directory ≠ .active) :
    ∀ hasRole, s.access ≠ .active hasRole := by
  have := history_consistent h
  revert this inactive; rcases s with ⟨d, a⟩; cases d <;> cases a <;> simp [State.consistent]

theorem accepted_all : ∀ (s : State) (c : Command), s.consistent → ∀ new, decide s c = some new →
    ∃ s', s.evolveAll new = some s' ∧ (new = [] ∨ c = .updateLimit ∨ s' ≠ s) := by
  every_case

/-- No event is ignored. An accepted command writes nothing, or it changes the state. A new limit changes
only a value, which the model does not contain. -/
theorem accepted_command_changes_state {es s} (h : History es s) (c : Command) {new}
    (accepted : decide s c = some new) :
    ∃ s', s.evolveAll new = some s' ∧ (new = [] ∨ c = .updateLimit ∨ s' ≠ s) :=
  accepted_all s c (history_consistent h) new accepted

theorem restore_all : ∀ (s : State) (_ : Command), s.consistent → ∀ s', s.run .deactivate = some s' →
    s'.run .reactivate = some s := by
  every_case

/-- Reactivating gives back exactly what deactivating took away, including the roles. -/
theorem reactivate_undoes_deactivate {es s s'} (h : History es s) (hd : s.run .deactivate = some s') :
    s'.run .reactivate = some s :=
  restore_all s .deactivate (history_consistent h) s' hd

/-- Revoking undoes granting, whenever the grant did something. -/
theorem revoke_undoes_grant : ∀ s : State, decide s .grantRole = some [.roleGranted] →
    (s.run .grantRole).bind (·.run .revokeRole) = some s := by
  rintro ⟨d, a⟩
  cases d <;> rcases a with _ | r | r <;> (try cases r) <;> decide

/-- Granting undoes revoking, whenever the revocation did something. -/
theorem grant_undoes_revoke : ∀ s : State, decide s .revokeRole = some [.roleRevoked] →
    (s.run .revokeRole).bind (·.run .grantRole) = some s := by
  rintro ⟨d, a⟩
  cases d <;> rcases a with _ | r | r <;> (try cases r) <;> decide

/-- For every event: the command that makes up for it when it was a mistake. No event is final. -/
def correction : Event → Command
  | .registered => .deactivate
  | .profileUpdated => .updateLimit
  | .deactivated | .accessDeactivated => .reactivate
  | .reactivated | .accessReactivated => .deactivate
  | .accessGranted | .roleGranted => .revokeRole
  | .roleRevoked => .grantRole

theorem corrections_all : ∀ (s : State) (c : Command), s.consistent → ∀ new s', decide s c = some new →
    s.evolveAll new = some s' → ∀ e ∈ new, ∃ fix, decide s' (correction e) = some fix ∧ fix ≠ [] := by
  rintro ⟨d, a⟩ c hs new s' hd he
  cases d <;> rcases a with _ | r | r <;> (try cases r) <;> cases c <;>
    simp_all +decide [decide] <;> subst hd <;>
    simp_all +decide [State.evolveAll, State.evolve, Directory.evolve, Access.evolve] <;>
    subst he <;> simp +decide

/-- The answers in `correction` are true: right after a command wrote an event, the correcting command is
accepted and has an effect. -/
theorem corrections_work {es s c new s'} (h : History es s) (hd : decide s c = some new)
    (he : s.evolveAll new = some s') :
    ∀ e ∈ new, ∃ fix, decide s' (correction e) = some fix ∧ fix ≠ [] :=
  corrections_all s c (history_consistent h) new s' hd he

/-! ## The table for C# -/

/-- Every state that can occur, with commands that lead to it. -/
def paths : List (State × List Command) := [
  (⟨.empty, .empty⟩, []),
  (⟨.active, .empty⟩, [.register]),
  (⟨.active, .active true⟩, [.register, .grantAccess]),
  (⟨.active, .active false⟩, [.register, .grantAccess, .revokeRole]),
  (⟨.deactivated, .empty⟩, [.register, .deactivate]),
  (⟨.deactivated, .deactivated true⟩, [.register, .grantAccess, .deactivate]),
  (⟨.deactivated, .deactivated false⟩, [.register, .grantAccess, .revokeRole, .deactivate])]

/-- The paths are right. -/
theorem paths_lead_there : ∀ p ∈ paths, p.2.foldlM State.run initial = some p.1 := by decide

/-- No state is missing: every history ends in a state of the table. -/
theorem paths_are_complete {es s} (h : History es s) : s ∈ paths.map (·.1) := by
  have := history_consistent h
  revert this; rcases s with ⟨d, a⟩; cases d <;> rcases a with _ | r | r <;> (try cases r) <;> decide

end User
