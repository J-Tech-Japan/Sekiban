import Lean.Data.Json
import Reservation
import User
import Enrollment

/-! Writes `transitions.json`, the table that the C# tests compare with the real code. -/

open Lean (Json)

namespace Reservation

def Reservation.name : Reservation → String
  | .empty => "Empty" | .draft => "Draft" | .held => "Held"
  | .heldAwaitingApproval => "HeldAwaitingApproval" | .confirmed => "Confirmed"
  | .cancelled => "Cancelled" | .rejected => "Rejected"

def Request.name : Request → String
  | .empty => "Empty" | .pending => "Pending" | .approved => "Approved"
  | .rejected => "Rejected" | .withdrawn => "Withdrawn"

def Time.name : Time → String
  | .notStarted => "NotStarted" | .started => "Started" | .over => "Over"

def State.name (s : State) : String :=
  s!"{s.reservation.name}/{s.request.name}/{s.time.name}"

/-- The C# event type, with the value that matters after the colon. -/
def Event.name : Event → String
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
def Command.names : Command → List String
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

end Reservation

namespace User

def Directory.name : Directory → String
  | .empty => "Empty" | .active => "Active" | .deactivated => "Deactivated"

/-- The roles after the colon. The model follows the role `Admin`. -/
def Access.name : Access → String
  | .empty => "Empty"
  | .active true => "Active:Admin" | .active false => "Active"
  | .deactivated true => "Deactivated:Admin" | .deactivated false => "Deactivated"

def State.name (s : State) : String := s!"{s.directory.name}/{s.access.name}"

def Event.name : Event → String
  | .registered => "UserRegistered" | .profileUpdated => "UserProfileUpdated"
  | .deactivated => "UserDeactivated" | .reactivated => "UserReactivated"
  | .accessGranted => "UserAccessGranted" | .roleGranted => "UserRoleGranted"
  | .roleRevoked => "UserRoleRevoked" | .accessDeactivated => "UserAccessDeactivated"
  | .accessReactivated => "UserAccessReactivated"

def Command.name : Command → String
  | .register => "RegisterUser" | .updateLimit => "UpdateUserMonthlyReservationLimit"
  | .deactivate => "DeactivateUser" | .reactivate => "ReactivateUser"
  | .grantAccess => "GrantUserAccess" | .grantRole => "GrantUserRole" | .revokeRole => "RevokeUserRole"

def directories : List Directory := [.empty, .active, .deactivated]
def accesses : List Access := [.empty, .active true, .active false, .deactivated true, .deactivated false]
def events : List Event :=
  [.registered, .profileUpdated, .deactivated, .reactivated, .accessGranted, .roleGranted, .roleRevoked,
   .accessDeactivated, .accessReactivated]
def commands : List Command :=
  [.register, .updateLimit, .deactivate, .reactivate, .grantAccess, .grantRole, .revokeRole]

-- The lists leave nothing out.
example : ∀ d, d ∈ directories := by intro d; cases d <;> decide
example : ∀ a, a ∈ accesses := by intro a; rcases a with _ | r | r <;> (try cases r) <;> decide
example : ∀ e, e ∈ events := by intro e; cases e <;> decide
example : ∀ c, c ∈ commands := by intro c; cases c <;> decide

end User

def nameOrNull (f : α → String) (x : Option α) : Json := (x.map (Json.str ∘ f)).getD .null

/-- One row per state, with the next state for every event, or `null` when the state ignores it. -/
def eventTable (states : List σ) (stateName : σ → String) (events : List ε) (eventName : ε → String)
    (evolve : σ → ε → Option σ) : Json :=
  .mkObj (states.map fun s =>
    (stateName s, .mkObj (events.map fun e => (eventName e, nameOrNull stateName (evolve s e)))))

/-- The written events and the next state, or `null` when the command is rejected. -/
def commandEntry (eventName : ε → String) (stateName : σ → String) (new : Option (List ε))
    (next : Option σ) : Json :=
  match new, next with
  | some new, some next => .mkObj [
      ("events", .arr (new.map (Json.str ∘ eventName)).toArray), ("next", .str (stateName next))]
  | _, _ => .null

open Reservation in
def reservationCommands : Json := .mkObj (states.map fun (s, path) =>
  (s.name, .mkObj [
    ("time", .str s.time.name),
    ("path", .arr (path.map fun c => Json.str (c.names.headD "")).toArray),
    ("results", .mkObj (commands.flatMap fun c =>
      c.names.map fun n => (n, commandEntry Event.name State.name (decide s c) (s.run c))))]))

open User in
def userCommands : Json := .mkObj (paths.map fun (s, path) =>
  (s.name, .mkObj [
    ("path", .arr (path.map fun c => Json.str c.name).toArray),
    ("results", .mkObj (commands.map fun c =>
      (c.name, commandEntry Event.name State.name (decide s c) (s.run c))))]))

open Enrollment in
def enrollmentDecisions : Json := .arr (situations.map fun now => .mkObj [
    ("enrolled", .bool now.studentListsClassRoom),
    ("studentAtLimit", .bool now.studentAtLimit),
    ("classRoomAtLimit", .bool now.classRoomAtLimit),
    ("EnrollStudentInClassRoom", .bool now.canEnroll),
    ("DropStudentFromClassRoom", .bool now.canDrop)]).toArray

def table : Json := .mkObj [
  ("reservationEvents",
    eventTable Reservation.reservations Reservation.Reservation.name Reservation.events
      Reservation.Event.name Reservation.Reservation.evolve),
  ("approvalEvents",
    eventTable Reservation.requests Reservation.Request.name Reservation.events Reservation.Event.name
      Reservation.Request.evolve),
  ("commands", reservationCommands),
  ("userDirectoryEvents",
    eventTable User.directories User.Directory.name User.events User.Event.name User.Directory.evolve),
  ("userAccessEvents",
    eventTable User.accesses User.Access.name User.events User.Event.name User.Access.evolve),
  ("userCommands", userCommands),
  ("enrollment", enrollmentDecisions)]

def main : IO Unit := IO.println table.pretty
