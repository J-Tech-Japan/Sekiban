import Lean.Data.Json
import Reservation

/-! Writes `transitions.json`, the table that the C# tests compare with the real code. -/

open Reservation
open Lean (Json)

def Reservation.Reservation.name : Reservation → String
  | .empty => "Empty" | .draft => "Draft" | .held => "Held"
  | .heldAwaitingApproval => "HeldAwaitingApproval" | .confirmed => "Confirmed"
  | .cancelled => "Cancelled" | .rejected => "Rejected"

def Reservation.Request.name : Request → String
  | .empty => "Empty" | .pending => "Pending" | .approved => "Approved"
  | .rejected => "Rejected" | .withdrawn => "Withdrawn"

def Reservation.Time.name : Time → String
  | .notStarted => "NotStarted" | .started => "Started" | .over => "Over"

def Reservation.State.name (s : State) : String :=
  s!"{s.reservation.name}/{s.request.name}/{s.time.name}"

/-- The C# event type, with the value that matters after the colon. -/
def Reservation.Event.name : Event → String
  | .draftCreated => "ReservationDraftCreated"
  | .holdCommitted true => "ReservationHoldCommitted:RequiresApproval"
  | .holdCommitted false => "ReservationHoldCommitted"
  | .confirmed => "ReservationConfirmed"
  | .cancelled => "ReservationCancelled"
  | .rejected => "ReservationRejected"
  | .rescheduled => "ReservationRescheduled"
  | .approvalStarted => "ApprovalFlowStarted"
  | .approvalGranted => "ApprovalDecisionRecorded:Approved"
  | .approvalDenied => "ApprovalDecisionRecorded:Rejected"
  | .approvalWithdrawn => "ApprovalRequestWithdrawn"

/-- The C# commands. Two of them reject a reservation. -/
def Reservation.Command.names : Command → List String
  | .createDraft => ["CreateReservationDraft"]
  | .quickReserve true => ["CreateQuickReservation:ApprovalRoom"]
  | .quickReserve false => ["CreateQuickReservation"]
  | .hold true => ["CommitReservationHold:ApprovalRoom"]
  | .hold false => ["CommitReservationHold"]
  | .confirm => ["ConfirmReservation"]
  | .cancel => ["CancelReservation"]
  | .approve => ["RecordApprovalDecision:Approved"]
  | .reject => ["RecordApprovalDecision:Rejected", "RejectReservation"]
  | .reschedule => ["RescheduleReservation"]

def reservations : List Reservation :=
  [.empty, .draft, .held, .heldAwaitingApproval, .confirmed, .cancelled, .rejected]
def requests : List Request := [.empty, .pending, .approved, .rejected, .withdrawn]
def events : List Event :=
  [.draftCreated, .holdCommitted true, .holdCommitted false, .confirmed, .cancelled, .rejected,
   .rescheduled, .approvalStarted, .approvalGranted, .approvalDenied, .approvalWithdrawn]
def commands : List Command :=
  [.createDraft, .quickReserve true, .quickReserve false, .hold true, .hold false, .confirm, .cancel,
   .approve, .reject, .reschedule]

-- The lists leave nothing out.
example : ∀ r, r ∈ reservations := by intro r; cases r <;> decide
example : ∀ q, q ∈ requests := by intro q; cases q <;> decide
example : ∀ e, e ∈ events := by
  intro e; rcases e with _ | b | _ | _ | _ | _ | _ | _ | _ | _ <;> (try cases b) <;> decide
example : ∀ c, c ∈ commands := by
  intro c; rcases c with _ | b | b | _ | _ | _ | _ | _ <;> (try cases b) <;> decide

def nameOrNull (f : α → String) (x : Option α) : Json := (x.map (Json.str ∘ f)).getD .null

def commandEntry (s : State) (c : Command) : Json :=
  match Reservation.decide s c, s.run c with
  | some new, some next => .mkObj [
      ("events", .arr (new.map (Json.str ∘ Event.name)).toArray), ("next", .str next.name)]
  | _, _ => .null

def table : Json := .mkObj [
  ("reservationEvents", .mkObj (reservations.map fun r =>
    (r.name, .mkObj (events.map fun e => (e.name, nameOrNull Reservation.name (r.evolve e)))))),
  ("approvalEvents", .mkObj (requests.map fun q =>
    (q.name, .mkObj (events.map fun e => (e.name, nameOrNull Request.name (q.evolve e)))))),
  ("commands", .mkObj (states.map fun (s, path) =>
    (s.name, .mkObj [
      ("time", .str s.time.name),
      ("path", .arr (path.map fun c => Json.str (c.names.headD "")).toArray),
      ("results", .mkObj (commands.flatMap fun c => c.names.map fun n => (n, commandEntry s c)))])))]

def main : IO Unit := IO.println table.pretty
