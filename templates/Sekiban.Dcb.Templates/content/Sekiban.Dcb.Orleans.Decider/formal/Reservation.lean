/-!
# The reservation state machine

A model of the reservation and its approval request, and proofs about every state and every history.
It mirrors `ReservationState`, `ApprovalRequestState`, their deciders and the command handlers.
`transitions.json` is generated from this file, and the C# tests run every entry of it.

Every `match` below lists its cases without a catch-all `_`. When you add a state, a command or an
event, Lean refuses to build until you say what happens.
-/

namespace Reservation

/-! ## States -/

/-- `ReservationState`. A hold that waits for approval behaves differently, so it is its own state. -/
inductive Reservation
  | empty | draft | held | heldAwaitingApproval | confirmed | cancelled | rejected
  deriving DecidableEq, Repr

/-- `ApprovalRequestState`. -/
inductive Request
  | empty | pending | approved | rejected | withdrawn
  deriving DecidableEq, Repr

structure State where
  reservation : Reservation
  request : Request
  deriving DecidableEq, Repr

def initial : State := ⟨.empty, .empty⟩

/-- Nothing more can happen to the reservation. -/
def Reservation.ended : Reservation → Bool
  | .cancelled | .rejected => true
  | .empty | .draft | .held | .heldAwaitingApproval | .confirmed => false

/-! ## Events and evolve -/

inductive Event
  | draftCreated
  | holdCommitted (requiresApproval : Bool)
  | confirmed
  | cancelled
  | rejected
  | approvalStarted
  | approvalGranted
  | approvalDenied
  | approvalWithdrawn
  deriving DecidableEq, Repr

/-- The next reservation state. `none` means that the state ignores the event. -/
def Reservation.evolve : Reservation → Event → Option Reservation
  | .empty, .draftCreated => some .draft
  | .draft, .holdCommitted true => some .heldAwaitingApproval
  | .draft, .holdCommitted false => some .held
  | .held, .confirmed | .heldAwaitingApproval, .confirmed => some .confirmed
  | .draft, .cancelled | .held, .cancelled | .heldAwaitingApproval, .cancelled
  | .confirmed, .cancelled => some .cancelled
  | .heldAwaitingApproval, .rejected => some .rejected
  -- Ignored
  | .draft, .draftCreated | .held, .draftCreated | .heldAwaitingApproval, .draftCreated
  | .confirmed, .draftCreated | .cancelled, .draftCreated | .rejected, .draftCreated => none
  | .empty, .holdCommitted _ | .held, .holdCommitted _ | .heldAwaitingApproval, .holdCommitted _
  | .confirmed, .holdCommitted _ | .cancelled, .holdCommitted _ | .rejected, .holdCommitted _ => none
  | .empty, .confirmed | .draft, .confirmed | .confirmed, .confirmed | .cancelled, .confirmed
  | .rejected, .confirmed => none
  | .empty, .cancelled | .cancelled, .cancelled | .rejected, .cancelled => none
  | .empty, .rejected | .draft, .rejected | .held, .rejected | .confirmed, .rejected
  | .cancelled, .rejected | .rejected, .rejected => none
  | _, .approvalStarted | _, .approvalGranted | _, .approvalDenied | _, .approvalWithdrawn => none

/-- The next approval request state. `none` means that the state ignores the event. -/
def Request.evolve : Request → Event → Option Request
  | .empty, .approvalStarted => some .pending
  | .pending, .approvalGranted => some .approved
  | .pending, .approvalDenied => some .rejected
  | .pending, .approvalWithdrawn => some .withdrawn
  -- Ignored
  | .pending, .approvalStarted | .approved, .approvalStarted | .rejected, .approvalStarted
  | .withdrawn, .approvalStarted => none
  | .empty, .approvalGranted | .approved, .approvalGranted | .rejected, .approvalGranted
  | .withdrawn, .approvalGranted => none
  | .empty, .approvalDenied | .approved, .approvalDenied | .rejected, .approvalDenied
  | .withdrawn, .approvalDenied => none
  | .empty, .approvalWithdrawn | .approved, .approvalWithdrawn | .rejected, .approvalWithdrawn
  | .withdrawn, .approvalWithdrawn => none
  | _, .draftCreated | _, .holdCommitted _ | _, .confirmed | _, .cancelled | _, .rejected => none

/-- Apply one event. `none` means that neither side reacts to it, so the event is lost. -/
def State.evolve (s : State) (e : Event) : Option State :=
  match s.reservation.evolve e, s.request.evolve e with
  | none, none => none
  | r, q => some ⟨r.getD s.reservation, q.getD s.request⟩

/-- Apply all events. `none` as soon as one of them is lost. -/
def State.evolveAll (s : State) : List Event → Option State
  | [] => some s
  | e :: es => (s.evolve e).bind (·.evolveAll es)

/-! ## Commands and decide -/

inductive Command
  | createDraft
  | quickReserve (requiresApproval : Bool)
  | hold (requiresApproval : Bool)
  | confirm
  | cancel
  | approve
  | reject
  deriving DecidableEq, Repr

/-- The events that a command writes. `none` means that the command is rejected. -/
def decide (s : State) (c : Command) : Option (List Event) :=
  match s.reservation, c with
  | .empty, .createDraft => some [.draftCreated]
  | .empty, .quickReserve true => some [.draftCreated, .approvalStarted, .holdCommitted true]
  | .empty, .quickReserve false => some [.draftCreated, .holdCommitted false, .confirmed]
  | .empty, .hold _ | .empty, .confirm | .empty, .cancel | .empty, .approve | .empty, .reject => none

  | .draft, .hold true => some [.approvalStarted, .holdCommitted true]
  | .draft, .hold false => some [.holdCommitted false]
  | .draft, .cancel => some [.cancelled]
  | .draft, .createDraft | .draft, .quickReserve _ | .draft, .confirm | .draft, .approve
  | .draft, .reject => none

  | .held, .confirm => some [.confirmed]
  | .held, .cancel => some [.cancelled]
  | .held, .createDraft | .held, .quickReserve _ | .held, .hold _ | .held, .approve
  | .held, .reject => none

  | .heldAwaitingApproval, .approve =>
    if s.request = .pending then some [.approvalGranted, .confirmed] else none
  | .heldAwaitingApproval, .reject =>
    if s.request = .pending then some [.approvalDenied, .rejected] else none
  | .heldAwaitingApproval, .confirm => if s.request = .approved then some [.confirmed] else none
  | .heldAwaitingApproval, .cancel =>
    if s.request = .pending then some [.approvalWithdrawn, .cancelled] else some [.cancelled]
  | .heldAwaitingApproval, .createDraft | .heldAwaitingApproval, .quickReserve _
  | .heldAwaitingApproval, .hold _ => none

  | .confirmed, .cancel => some [.cancelled]
  | .confirmed, .createDraft | .confirmed, .quickReserve _ | .confirmed, .hold _
  | .confirmed, .confirm | .confirmed, .approve | .confirmed, .reject => none

  | .cancelled, .createDraft | .cancelled, .quickReserve _ | .cancelled, .hold _
  | .cancelled, .confirm | .cancelled, .cancel | .cancelled, .approve | .cancelled, .reject => none

  | .rejected, .createDraft | .rejected, .quickReserve _ | .rejected, .hold _
  | .rejected, .confirm | .rejected, .cancel | .rejected, .approve | .rejected, .reject => none

/-- Run one command: decide, then apply its events. -/
def State.run (s : State) (c : Command) : Option State := (decide s c).bind s.evolveAll

/-! ## Histories

`History es s`: some sequence of accepted commands wrote the events `es` and led to `s`.
-/

inductive History : List Event → State → Prop
  | start : History [] initial
  | step {es s c new s'} :
      History es s → decide s c = some new → s.evolveAll new = some s' → History (es ++ new) s'

/-- The combinations of reservation and approval request that can occur. -/
def State.consistent (s : State) : Bool :=
  match s.reservation, s.request with
  | .empty, .empty | .draft, .empty | .held, .empty => true
  | .heldAwaitingApproval, .pending => true
  | .confirmed, .empty | .confirmed, .approved => true
  | .cancelled, .empty | .cancelled, .approved | .cancelled, .withdrawn => true
  | .rejected, .rejected => true
  | _, _ => false

/-- Split into every state and command, and compute. -/
macro "every_case" : tactic =>
  `(tactic| (rintro ⟨r, q⟩ c; cases r <;> cases q <;> rcases c with _ | b | b | _ | _ | _ | _ <;>
     (try cases b) <;> simp_all +decide [State.consistent, decide, State.run, State.evolveAll,
       State.evolve, Reservation.evolve, Request.evolve, Reservation.ended]))

theorem run_consistent : ∀ (s : State) (c : Command), s.consistent → ∀ s', s.run c = some s' → s'.consistent := by
  every_case

theorem history_consistent {es s} (h : History es s) : s.consistent := by
  induction h with
  | start => rfl
  | @step es s c new s' _ hd he ih => exact run_consistent s c ih s' (by simp [State.run, hd, he])

/-! ## What is proved -/

theorem accepted_all : ∀ (s : State) (c : Command), s.consistent → (decide s c).isSome →
    ∃ s', s.run c = some s' ∧ s' ≠ s := by
  every_case

/-- An accepted command always has an effect: none of its events is ignored, and the state changes. -/
theorem accepted_command_changes_state {es s} (h : History es s) (c : Command)
    (accepted : (decide s c).isSome) : ∃ s', s.run c = some s' ∧ s' ≠ s :=
  accepted_all s c (history_consistent h) accepted

/-- After the end no command is accepted. -/
theorem ended_accepts_nothing : ∀ (s : State) (c : Command), s.reservation.ended → decide s c = none := by
  every_case

theorem cancel_all : ∀ (s : State) (_ : Command), s.consistent → s ≠ initial → ¬ s.reservation.ended →
    ∃ s', s.run .cancel = some s' ∧ s'.reservation.ended := by
  every_case

/-- No dead end: every reservation that exists and has not ended can be cancelled, which ends it. -/
theorem never_stuck {es s} (h : History es s) (exists_ : s ≠ initial) (live : ¬ s.reservation.ended) :
    ∃ s', s.run .cancel = some s' ∧ s'.reservation.ended :=
  cancel_all s .cancel (history_consistent h) exists_ live

/-- A reservation awaits approval exactly while its request is pending, so neither side is left behind. -/
theorem awaiting_iff_pending {es s} (h : History es s) :
    s.reservation = .heldAwaitingApproval ↔ s.request = .pending := by
  have := history_consistent h
  revert this; rcases s with ⟨r, q⟩; cases r <;> cases q <;> simp [State.consistent]

/-- What a history must contain for its state: which kind of hold it had, and whether approval was given. -/
def State.explainedBy (s : State) (es : List Event) : Prop :=
  match s.reservation with
  | .empty | .draft => .holdCommitted true ∉ es
  | .held => .holdCommitted false ∈ es ∧ .holdCommitted true ∉ es
  | .heldAwaitingApproval => .holdCommitted true ∈ es
  | .confirmed => (.holdCommitted false ∈ es ∧ .holdCommitted true ∉ es) ∨
      (.holdCommitted true ∈ es ∧ .approvalGranted ∈ es)
  | .cancelled | .rejected => True

theorem run_explained : ∀ (s : State) (c : Command), s.consistent → ∀ es new s', s.explainedBy es →
    decide s c = some new → s.evolveAll new = some s' → s'.explainedBy (es ++ new) := by
  rintro ⟨r, q⟩ c hs es new s' h hd he
  cases r <;> cases q <;> rcases c with _ | b | b | _ | _ | _ | _ <;> (try cases b) <;>
    simp_all +decide [decide] <;> subst hd <;>
    simp_all +decide [State.evolveAll, State.evolve, Reservation.evolve, Request.evolve] <;>
    subst he <;> simp_all [State.explainedBy]

theorem history_explained {es s} (h : History es s) : s.explainedBy es := by
  induction h with
  | start => simp [State.explainedBy, initial]
  | @step es s c new s' hist hd he ih =>
    exact run_explained s c (history_consistent hist) es new s' ih hd he

/-- A confirmed reservation has a hold in its history. -/
theorem confirmed_was_held {es s} (h : History es s) (hc : s.reservation = .confirmed) :
    ∃ requiresApproval, .holdCommitted requiresApproval ∈ es := by
  have := history_explained h
  simp only [State.explainedBy, hc] at this
  rcases this with h | h
  · exact ⟨false, h.1⟩
  · exact ⟨true, h.1⟩

/-- A confirmed reservation that required approval has the approval in its history. -/
theorem no_confirmation_without_approval {es s} (h : History es s)
    (needed : .holdCommitted true ∈ es) (hc : s.reservation = .confirmed) : .approvalGranted ∈ es := by
  have := history_explained h
  simp only [State.explainedBy, hc] at this
  rcases this with h | h
  · exact absurd needed h.2
  · exact h.2

/-! ## Mistakes

For every event: what can a user do when it was a mistake?
-/

inductive Correction
  /-- This command makes up for the event. -/
  | compensate (command : Command)
  /-- The event is final. The text says what to do instead. -/
  | final (instead : String)

def correction : Event → Correction
  | .draftCreated | .holdCommitted _ | .approvalStarted => .compensate .cancel
  | .confirmed | .approvalGranted => .compensate .cancel
  | .cancelled | .approvalWithdrawn => .final "Create a new reservation."
  | .rejected | .approvalDenied => .final "Create a new reservation and ask for approval again."

theorem corrections_all : ∀ (s : State) (c : Command), s.consistent → ∀ new s', decide s c = some new →
    s.evolveAll new = some s' → ∀ e ∈ new, match correction e with
      | .compensate fix => (s'.run fix).isSome
      | .final _ => s'.reservation.ended := by
  rintro ⟨r, q⟩ c hs new s' hd he
  cases r <;> cases q <;> rcases c with _ | b | b | _ | _ | _ | _ <;> (try cases b) <;>
    simp_all +decide [decide] <;> subst hd <;>
    simp_all +decide [State.evolveAll, State.evolve, Reservation.evolve, Request.evolve] <;>
    subst he <;> simp +decide [correction]

/-- The answers in `correction` are true: right after a command wrote an event, the compensating
command is accepted, and an event is called final only when the reservation has really ended. -/
theorem corrections_work {es s c new s'} (h : History es s) (hd : decide s c = some new)
    (he : s.evolveAll new = some s') : ∀ e ∈ new, match correction e with
      | .compensate fix => (s'.run fix).isSome
      | .final _ => s'.reservation.ended :=
  corrections_all s c (history_consistent h) new s' hd he

/-! ## The table for C#

Every state that can occur, with commands that lead to it.
-/

def paths : List (State × List Command) := [
  (⟨.empty, .empty⟩, []),
  (⟨.draft, .empty⟩, [.createDraft]),
  (⟨.held, .empty⟩, [.createDraft, .hold false]),
  (⟨.heldAwaitingApproval, .pending⟩, [.createDraft, .hold true]),
  (⟨.confirmed, .empty⟩, [.quickReserve false]),
  (⟨.confirmed, .approved⟩, [.quickReserve true, .approve]),
  (⟨.cancelled, .empty⟩, [.createDraft, .cancel]),
  (⟨.cancelled, .approved⟩, [.quickReserve true, .approve, .cancel]),
  (⟨.cancelled, .withdrawn⟩, [.quickReserve true, .cancel]),
  (⟨.rejected, .rejected⟩, [.quickReserve true, .reject])]

/-- The paths are right. -/
theorem paths_lead_there : ∀ p ∈ paths, p.2.foldlM State.run initial = some p.1 := by decide

/-- No state is missing: every history ends in a state of the table. -/
theorem paths_are_complete {es s} (h : History es s) : s ∈ paths.map (·.1) := by
  have := history_consistent h
  revert this; rcases s with ⟨r, q⟩; cases r <;> cases q <;> decide

end Reservation
