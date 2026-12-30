# Checking the state machines with Lean

Three models prove statements about **every** state, command and history, not only about examples:
`Reservation.lean` (a reservation and its approval request), `User.lean` (the directory entry and the access of
a user) and `Enrollment.lean` (one event for a student and a classroom). You do not need Lean to build, test or run the application.

## What is proved

### Reservations

| Theorem | Meaning |
|---|---|
| `accepted_command_changes_state` | An accepted command always has an effect. None of its events is ignored. |
| `after_start_only_calling_off` | Once the reserved time has started, a reservation can only be cancelled or rejected. |
| `never_stuck` | There is no dead end. A reservation that has not ended can always be cancelled. |
| `ended_accepts_nothing` | A reservation that was cancelled, was rejected or took place accepts no command. |
| `awaiting_iff_pending` | A reservation awaits approval exactly while its request is pending. |
| `confirmed_was_held` | A confirmed reservation has a hold in its history. |
| `no_confirmation_without_approval` | A confirmed reservation that required approval has the approval in its history. |
| `approved_time_never_changes` | An approval is for one time. An approved reservation is never moved. |
| `corrections_work` | Every event has an answer to "what if this was a mistake?", and the answer works. |

Time passes between commands. The model knows whether the reserved time has not started, has started or is
over, and the theorems hold for every moment at which a command can arrive.

### Users

| Theorem | Meaning |
|---|---|
| `no_access_without_active_user` | Only a user who is active in the directory has active access. |
| `accepted_command_changes_state` | An accepted command writes nothing, or it has an effect. Only a new limit is not in the model. |
| `reactivate_undoes_deactivate` | Reactivating gives back exactly what deactivating took away. |
| `revoke_undoes_grant`, `grant_undoes_revoke` | Each of the two makes up for the other. |
| `corrections_work` | Every event has a command that makes up for it, and that command works. |

The model follows one role, because roles do not influence each other.

### Enrollment

The numbers of students, classrooms and enrollments are not limited here, so the proofs use induction instead of
trying every case.

| Theorem | Meaning |
|---|---|
| `sides_agree` | A student lists a classroom exactly when the classroom lists the student. |
| `limits_hold` | No student has too many classes, and no classroom too many students. |
| `enrolled_can_drop` | There is no dead end. An enrolled student can always drop. |
| `drop_undoes_enroll` | Dropping makes up for a wrong enrollment. Both sides are as before. |

## When you add a case

The `match` expressions list their cases. When you add a state, a command or an event, the build stops at
each place that needs a decision:

```text
Reservation.lean:115:2: Missing cases:
Reservation.noShow, Command.createDraft
Reservation.noShow, (Command.quickReserve false)
```

## How it stays in step with the C# code

Lean proves statements about the model, not about the C# code. `transitions.json` connects the two. It is
generated from the models, and `ReservationStateMachineTests`, `UserStateMachineTests` and
`EnrollmentStateTests` run every entry through the real handlers and projectors: which commands are accepted in each state, which events they write, and the next state.

To change a state machine:

1. Change the model and repair the proofs. Change `Main.lean` for a new name.
2. Run `lake build --wfail`, then `lake exe transitions > transitions.json`.
3. Change the C# code until the tests pass.

Install Lean from <https://lean-lang.org/install/>. The version is in `lean-toolchain`. Run these two checks in your own CI:

```bash
lake build --wfail
lake exe transitions | diff - transitions.json
```

## What is not covered

- Rules on values: conflicts between reservations, monthly limits, the new time of a move, the current
  settings of the room, and who may run a command. `RescheduleReservationTests` and others test these.
- A hold that names an approval request created beforehand. The model always starts the request with the hold.
- Storage, concurrency and Orleans. The models run one command after the other. See "Command validation" in
  the README of the template.
- Whether the commands are the ones your users need. Lean reports a question without an answer, but you have
  to ask the question. For example, no command here changes the purpose of a reservation, and that is not an error.
