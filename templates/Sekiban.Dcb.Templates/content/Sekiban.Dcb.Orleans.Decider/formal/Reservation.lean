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

/-- Where the reserved time lies when a command runs: before the start, before the end, or past the end. -/
inductive Time
  | notStarted | started | over
  deriving DecidableEq, Repr

/-- The clock moves only forward. -/
def Time.next : Time → Option Time
  | .notStarted => some .started
  | .started => some .over
  | .over => none

structure State where
  reservation : Reservation
  request : Request
  time : Time
  deriving DecidableEq, Repr

def initial : State := ⟨.empty, .empty, .notStarted⟩

/-- Nothing more can happen to the reservation: it was called off, or it took place. -/
def State.ended (s : State) : Bool :=
  match s.reservation, s.time with
  | .cancelled, _ | .rejected, _ => true
  | .confirmed, .over => true
  | .confirmed, .notStarted | .confirmed, .started => false
  | .empty, _ | .draft, _ | .held, _ | .heldAwaitingApproval, _ => false

/-! ## Events and evolve -/

inductive Event
  | draftCreated
  | holdCommitted (requiresApproval : Bool)
  | confirmed
  | cancelled
  | rejected
  | rescheduled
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
  | .confirmed, .rescheduled => some .confirmed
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
  | .empty, .rescheduled | .draft, .rescheduled | .held, .rescheduled
  | .heldAwaitingApproval, .rescheduled | .cancelled, .rescheduled | .rejected, .rescheduled => none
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
  | _, .draftCreated | _, .holdCommitted _ | _, .confirmed | _, .cancelled | _, .rejected
  | _, .rescheduled => none

/-- Apply one event. `none` means that neither side reacts to it, so the event is lost.
No event changes `time`: a draft and a move are only possible to a start in the future. -/
def State.evolve (s : State) (e : Event) : Option State :=
  match s.reservation.evolve e, s.request.evolve e with
  | none, none => none
  | r, q => some { s with reservation := r.getD s.reservation, request := q.getD s.request }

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
  | reschedule
  deriving DecidableEq, Repr

/-- The events that a command writes. `none` means that the command is rejected. -/
def decide (s : State) (c : Command) : Option (List Event) :=
  match s.reservation, c with
  | .empty, .createDraft => some [.draftCreated]
  | .empty, .quickReserve true => some [.draftCreated, .approvalStarted, .holdCommitted true]
  | .empty, .quickReserve false => some [.draftCreated, .holdCommitted false, .confirmed]
  | .empty, .hold _ | .empty, .confirm | .empty, .cancel | .empty, .approve | .empty, .reject
  | .empty, .reschedule => none

  | .draft, .hold true =>
    if s.time = .notStarted then some [.approvalStarted, .holdCommitted true] else none
  | .draft, .hold false => if s.time = .notStarted then some [.holdCommitted false] else none
  | .draft, .cancel => some [.cancelled]
  | .draft, .createDraft | .draft, .quickReserve _ | .draft, .confirm | .draft, .approve
  | .draft, .reject | .draft, .reschedule => none

  | .held, .confirm => if s.time = .notStarted then some [.confirmed] else none
  | .held, .cancel => some [.cancelled]
  | .held, .createDraft | .held, .quickReserve _ | .held, .hold _ | .held, .approve
  | .held, .reject | .held, .reschedule => none

  | .heldAwaitingApproval, .approve =>
    if s.request = .pending ∧ s.time = .notStarted then some [.approvalGranted, .confirmed] else none
  | .heldAwaitingApproval, .reject =>
    if s.request = .pending then some [.approvalDenied, .rejected] else none
  | .heldAwaitingApproval, .confirm =>
    if s.request = .approved ∧ s.time = .notStarted then some [.confirmed] else none
  | .heldAwaitingApproval, .cancel =>
    if s.request = .pending then some [.approvalWithdrawn, .cancelled] else some [.cancelled]
  | .heldAwaitingApproval, .createDraft | .heldAwaitingApproval, .quickReserve _
  | .heldAwaitingApproval, .hold _ | .heldAwaitingApproval, .reschedule => none

  | .confirmed, .cancel => if s.time = .over then none else some [.cancelled]
  -- An approval is for one time. A reservation that was approved has to ask again.
  | .confirmed, .reschedule =>
    if s.request = .empty ∧ s.time = .notStarted then some [.rescheduled] else none
  | .confirmed, .createDraft | .confirmed, .quickReserve _ | .confirmed, .hold _
  | .confirmed, .confirm | .confirmed, .approve | .confirmed, .reject => none

  | .cancelled, .createDraft | .cancelled, .quickReserve _ | .cancelled, .hold _
  | .cancelled, .confirm | .cancelled, .cancel | .cancelled, .approve | .cancelled, .reject
  | .cancelled, .reschedule => none

  | .rejected, .createDraft | .rejected, .quickReserve _ | .rejected, .hold _
  | .rejected, .confirm | .rejected, .cancel | .rejected, .approve | .rejected, .reject
  | .rejected, .reschedule => none

/-- Run one command: decide, then apply its events. -/
def State.run (s : State) (c : Command) : Option State := (decide s c).bind s.evolveAll

/-! ## Histories

`History es s`: some sequence of accepted commands, with time passing in between, wrote the events
`es` and led to `s`.
-/

inductive History : List Event → State → Prop
  | start : History [] initial
  | step {es s c new s'} :
      History es s → decide s c = some new → s.evolveAll new = some s' → History (es ++ new) s'
  | wait {es s t} :
      History es s → s.reservation ≠ .empty → s.time.next = some t → History es { s with time := t }

/-- The combinations of reservation and approval request that can occur. -/
def State.consistent (s : State) : Bool :=
  match s.reservation, s.request with
  | .empty, .empty => s.time = .notStarted
  | .draft, .empty | .held, .empty => true
  | .heldAwaitingApproval, .pending => true
  | .confirmed, .empty | .confirmed, .approved => true
  | .cancelled, .empty | .cancelled, .approved | .cancelled, .withdrawn => true
  | .rejected, .rejected => true
  | _, _ => false

/-- Split into every state and command, and compute. -/
macro "every_case" : tactic =>
  `(tactic| (rintro ⟨r, q, t⟩ c; cases r <;> cases q <;> cases t <;>
     rcases c with _ | b | b | _ | _ | _ | _ | _ <;>
     (try cases b) <;> simp_all +decide [State.consistent, decide, State.run, State.evolveAll,
       State.evolve, Reservation.evolve, Request.evolve, State.ended]))

theorem run_consistent : ∀ (s : State) (c : Command), s.consistent → ∀ s', s.run c = some s' → s'.consistent := by
  every_case

theorem history_consistent {es s} (h : History es s) : s.consistent := by
  induction h with
  | start => rfl
  | @step es s c new s' _ hd he ih => exact run_consistent s c ih s' (by simp [State.run, hd, he])
  | @wait es s t _ hr _ ih =>
    revert ih hr; rcases s with ⟨r, q, _⟩; cases r <;> cases q <;> simp [State.consistent]

/-! ## What is proved -/

theorem accepted_all : ∀ (s : State) (c : Command), s.consistent → (decide s c).isSome →
    ∃ s', s.run c = some s' ∧ (c = .reschedule ∨ s' ≠ s) := by
  every_case

/-- An accepted command always has an effect: none of its events is ignored, and the state changes.
A reschedule changes only the times, which the model does not contain. -/
theorem accepted_command_changes_state {es s} (h : History es s) (c : Command)
    (accepted : (decide s c).isSome) : ∃ s', s.run c = some s' ∧ (c = .reschedule ∨ s' ≠ s) :=
  accepted_all s c (history_consistent h) accepted

/-- After the end no command is accepted. -/
theorem ended_accepts_nothing : ∀ (s : State) (c : Command), s.ended → decide s c = none := by
  every_case

theorem cancel_all : ∀ (s : State) (_ : Command), s.consistent → s ≠ initial → ¬ s.ended →
    ∃ s', s.run .cancel = some s' ∧ s'.ended := by
  every_case

/-- No dead end: every reservation that exists and has not ended can be cancelled, which ends it. -/
theorem never_stuck {es s} (h : History es s) (exists_ : s ≠ initial) (live : ¬ s.ended) :
    ∃ s', s.run .cancel = some s' ∧ s'.ended :=
  cancel_all s .cancel (history_consistent h) exists_ live

theorem after_start_all : ∀ (s : State) (c : Command), s.reservation ≠ .empty → s.time ≠ .notStarted →
    (decide s c).isSome → c = .cancel ∨ c = .reject := by
  every_case

/-- Once the reserved time has started, a reservation can only be called off. -/
theorem after_start_only_calling_off {s c} (exists_ : s.reservation ≠ .empty) (late : s.time ≠ .notStarted)
    (accepted : (decide s c).isSome) : c = .cancel ∨ c = .reject :=
  after_start_all s c exists_ late accepted

/-- A reservation awaits approval exactly while its request is pending, so neither side is left behind. -/
theorem awaiting_iff_pending {es s} (h : History es s) :
    s.reservation = .heldAwaitingApproval ↔ s.request = .pending := by
  have := history_consistent h
  revert this; rcases s with ⟨r, q, t⟩; cases r <;> cases q <;> simp [State.consistent]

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
  rintro ⟨r, q, t⟩ c hs es new s' h hd he
  cases r <;> cases q <;> cases t <;> rcases c with _ | b | b | _ | _ | _ | _ | _ <;> (try cases b) <;>
    simp_all +decide [decide] <;> subst hd <;>
    simp_all +decide [State.evolveAll, State.evolve, Reservation.evolve, Request.evolve] <;>
    subst he <;> simp_all [State.explainedBy]

theorem history_explained {es s} (h : History es s) : s.explainedBy es := by
  induction h with
  | start => simp [State.explainedBy, initial]
  | @step es s c new s' hist hd he ih =>
    exact run_explained s c (history_consistent hist) es new s' ih hd he
  | wait _ _ _ ih => exact ih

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

/-- A move needs a request that was never started, and an approval leaves its request approved. -/
def State.movedOrApproved (s : State) (es : List Event) : Prop :=
  (.rescheduled ∈ es → s.request = .empty ∧ (s.reservation = .confirmed ∨ s.reservation = .cancelled)) ∧
    (.approvalGranted ∈ es → s.request = .approved)

theorem run_movedOrApproved : ∀ (s : State) (c : Command), s.consistent → ∀ es new s',
    s.movedOrApproved es → decide s c = some new → s.evolveAll new = some s' →
    s'.movedOrApproved (es ++ new) := by
  rintro ⟨r, q, t⟩ c hs es new s' h hd he
  cases r <;> cases q <;> cases t <;> rcases c with _ | b | b | _ | _ | _ | _ | _ <;> (try cases b) <;>
    simp_all +decide [decide] <;> subst hd <;>
    simp_all +decide [State.evolveAll, State.evolve, Reservation.evolve, Request.evolve] <;>
    subst he <;> simp_all [State.movedOrApproved]

theorem history_movedOrApproved {es s} (h : History es s) : s.movedOrApproved es := by
  induction h with
  | start => simp [State.movedOrApproved]
  | @step es s c new s' hist hd he ih =>
    exact run_movedOrApproved s c (history_consistent hist) es new s' ih hd he
  | wait _ _ _ ih => exact ih

/-- An approval is for one time: an approved reservation is never moved. -/
theorem approved_time_never_changes {es s} (h : History es s) (approved : .approvalGranted ∈ es) :
    .rescheduled ∉ es := by
  have := history_movedOrApproved h
  intro moved
  have := (this.1 moved).1.symm.trans (this.2 approved)
  contradiction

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
  | .rescheduled => .compensate .reschedule
  | .cancelled | .approvalWithdrawn => .final "Create a new reservation."
  | .rejected | .approvalDenied => .final "Create a new reservation and ask for approval again."

theorem corrections_all : ∀ (s : State) (c : Command), s.consistent → ∀ new s', decide s c = some new →
    s.evolveAll new = some s' → ∀ e ∈ new, match correction e with
      | .compensate fix => (s'.run fix).isSome
      | .final _ => s'.ended := by
  rintro ⟨r, q, t⟩ c hs new s' hd he
  cases r <;> cases q <;> cases t <;> rcases c with _ | b | b | _ | _ | _ | _ | _ <;> (try cases b) <;>
    simp_all +decide [decide] <;> subst hd <;>
    simp_all +decide [State.evolveAll, State.evolve, Reservation.evolve, Request.evolve] <;>
    subst he <;> simp +decide [correction]

/-- The answers in `correction` are true: right after a command wrote an event, the compensating
command is accepted, and an event is called final only when the reservation has really ended. -/
theorem corrections_work {es s c new s'} (h : History es s) (hd : decide s c = some new)
    (he : s.evolveAll new = some s') : ∀ e ∈ new, match correction e with
      | .compensate fix => (s'.run fix).isSome
      | .final _ => s'.ended :=
  corrections_all s c (history_consistent h) new s' hd he

/-! ## The table for C#

Every state that can occur, with commands that lead to it.
-/

def paths : List (Reservation × Request × List Command) := [
  (.empty, .empty, []),
  (.draft, .empty, [.createDraft]),
  (.held, .empty, [.createDraft, .hold false]),
  (.heldAwaitingApproval, .pending, [.createDraft, .hold true]),
  (.confirmed, .empty, [.quickReserve false]),
  (.confirmed, .approved, [.quickReserve true, .approve]),
  (.cancelled, .empty, [.createDraft, .cancel]),
  (.cancelled, .approved, [.quickReserve true, .approve, .cancel]),
  (.cancelled, .withdrawn, [.quickReserve true, .cancel]),
  (.rejected, .rejected, [.quickReserve true, .reject])]

/-- Every path, followed by every wait. Before the first command there is nothing to wait for. -/
def states : List (State × List Command) := paths.flatMap fun (r, q, path) =>
  (if r = .empty then [.notStarted] else [.notStarted, .started, .over]).map fun t => (⟨r, q, t⟩, path)

/-- The paths are right: they lead there while the reservation has not started. -/
theorem paths_lead_there :
    ∀ p ∈ states, p.2.foldlM State.run initial = some { p.1 with time := .notStarted } := by decide

/-- No state is missing: every history ends in a state of the table. -/
theorem paths_are_complete {es s} (h : History es s) : s ∈ states.map (·.1) := by
  have := history_consistent h
  revert this; rcases s with ⟨r, q, t⟩; cases r <;> cases q <;> cases t <;> decide

end Reservation
