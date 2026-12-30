# Business rules

What each state allows. The backend enforces all of this and answers with a code; the frontend only leaves out buttons that would be refused. [DESIGN.md](DESIGN.md) covers scoring and how simultaneous requests are kept apart.

## Event

```mermaid
stateDiagram-v2
    Draft --> Published: publish
    Published --> Ongoing: start
    Ongoing --> Completed: close the final round
    Draft --> Cancelled: cancel
    Published --> Cancelled: cancel
    Ongoing --> Cancelled: cancel
```

Closing the final round is what ends an event, because it ranks the teams and awards the prizes. **Complete** is only for a running event with no team left to rank, for example when all were eliminated earlier. While a team is still competing it is refused with `ResultsNotReady`. Cancelling keeps the data and gives no results.

| | Draft | Published | Ongoing | Completed or cancelled |
|---|---|---|---|---|
| Change dates or tracks | Yes | Yes | Within limits ¹ | No |
| Change name, description and pictures | Yes | Yes | Yes | Yes |
| Register a team, while registration is open | No | Yes | Yes | No |
| Submit, score, close a round | No | No | Yes | No |
| Change rounds | Yes | Yes | See below | No |
| Change a team | – | Yes | See below | No |

¹ The start and the registration deadline stay once the event is running, so registration cannot open again. The registration deadline also stays once the start has passed, and the start once there are submissions.

Refusals carry `EventNotStarted`, `EventEnded` or `EventCancelled`.

## Round

| The round | Change its rules | Move its deadline | Delete it |
|---|---|---|---|
| Has no submissions | Yes | Yes | Yes ² |
| Has a submission | No | Yes | No, `RoundHasSubmissions` |
| Is closed | No, `RoundClosed` | No | No |

² A running event keeps at least one open scored round (`LastScoredRound`), or it could never end. Teams in a deleted round move to the first open one.

- The rules are the name, order, prompt, pass threshold, number of teams advancing, and whether it is practice.
- Every round in an event has its own order. A new or moved round comes after the closed ones.
- Once teams have been placed in a round, no open scored round can end up before it, whether by adding, moving or changing a practice round (`TeamsWouldSkipRound`). They would never compete in it, and it would count as zero in their final score.
- Scored rounds close in order. One cannot close while an earlier scored round is open or a competing team is still in an earlier round (`EarlierRoundOpen`).
- A scored round closes only after its submission deadline (`SubmissionsOpen`), because teams without a project are eliminated. To close it sooner, move the deadline first. A practice round can end at any time.

## Round task

The file with a round's task opens to all teams at the same moment, when an admin starts the event. The event's name and description are public from the day it is published.

| Who | Before the start | Once the event runs |
|---|---|---|
| Admins, judges and mentors | Yes | Yes |
| An approved team | Only the file's name | The task of its current round |
| Everyone else, and teams that are pending or out | No | No |

A team keeps its last task after the event is completed. When an event is cancelled, the file closes again.

## Submission and score

- A team has one submission per round. The leader can change it until the deadline.
- Judges can save drafts at any time while the event runs, and finalize once the deadline has passed (`SubmissionsOpen` before that). A round without a deadline can be finalized at any time.
- After a judge has finalized, the submission no longer changes, even if the deadline is moved later (`SubmissionScored`). The score belongs to the project the judge saw.
- Every change to a submission gives it a new revision. A judge saves scores for the revision they opened, and is refused with `SubmissionChanged` if the team has changed it since. Draft scores for an earlier revision have to be given again; their comments stay.

## Team

A person can be in one team per event, and in teams of several events. Every request about a team names it, so nothing depends on which one the server finds first.

A team needs 3 to 5 members to be approved.

| | Pending | Approved, before the start | Approved, running event | Rejected | Eliminated or champion |
|---|---|---|---|---|---|
| Invite, rename, change leader, remove a member | Leader | No | No | No | No |
| Leave | Yes | Members ³ | No, `RosterLocked` | Yes | No |
| Disband | Leader | No | No | Leader | No |
| Remove a member with a judge's approval | – | Down to 3 | Down to 3 | – | – |
| Accept an invitation or a join request | Yes ⁴ | No | No | No | No |
| Approve | Admin | – | – | No | No |
| Reject | Admin | Admin | Admin | – | No |
| Eliminate | No | Admin | Admin | No | No |

³ If fewer than 3 members remain, the team goes back to pending and has to be approved again.

⁴ Until the event is over. Teams can be created, and people added, invited or asked to join, only while registration is open. An invitation sent in time can still be accepted after that.

An invitation is answered by the person invited. A request to join is answered by whoever leads the team at that moment, also after the leader has changed. There is one open invitation or request per person and team. However someone gets into a team (accepting, being added, creating one), their other open invitations and requests in that event are closed, so an old one cannot bring them back after they are removed. That also holds when another team writes to them at the same moment.

Two teams of a track cannot have the same name. Capital letters and spaces around the name do not make it different.

A removal request is answered once. It can be approved only while the team is approved (`TeamNotApproved`) and the person is in it (`MemberHasLeft`) without leading it (`MemberLeadsTeam`). It can be rejected at any time. It is cancelled when that person leaves, or when the team has to be approved again or is disbanded.

Going below 3 members through a removal is refused with `TeamTooSmall`. Once the event is over, no team changes.
