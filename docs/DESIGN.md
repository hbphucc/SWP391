# Design notes

What the system has to get right, and the choices behind it. [BUSINESS_RULES.md](BUSINESS_RULES.md) lists what each state of an event, round, submission and team allows.

## Shape

The frontend is a Next.js app that talks to one ASP.NET Core API, which owns a PostgreSQL database. Controllers handle HTTP only. Services hold the business rules and return a `ServiceResult`, so they can be tested without a web server.

There is one service and no message queue or cache server. An event has tens of teams, and one database handles that easily.

```mermaid
erDiagram
    Event ||--o{ Round : has
    Event ||--o{ Category : has
    Event ||--o{ Prize : offers
    Category ||--o{ Team : contains
    Team ||--|{ TeamMember : has
    User ||--o{ TeamMember : joins
    Round ||--o{ Criteria : "scored by"
    Team ||--o{ Submission : makes
    Round ||--o{ Submission : receives
    Submission ||--o{ Score : gets
    Criteria ||--o{ Score : for
    User ||--o{ Score : gives
```

## Scoring and advancement

- A judge's score for a submission is the sum of `mark / maximum × weight` over the round's criteria.
- A submission's score is the average over the judges who finalized. Drafts never count.
- A team's final score is the average over all rounds. A round with no submission counts as zero.
- Practice (calibration) rounds are left out. Closing one moves every team to the next scored round, whether or not it submitted, and eliminates nobody.
- Equal scores are ordered by submission time, earlier first. A team that never submitted comes last.
- To advance, a team must reach the round's pass threshold, or 40% of the total weight when none is set. If the round limits how many advance, only the best ones do.
- In the last round, ranks and prizes are given per track. A team that is below the threshold, or did not submit to the last round, wins nothing.

`ScoreRules` is the only place that turns marks into scores and scores into an order. The ranking page, advancement, prizes and the scores shown to teams all use it, so they cannot disagree.

A judge finalizes once every criterion has a mark, which locks all of them. A judge cannot score a team they mentor. A round closes only after its deadline, and when every submitted project has a finalized score from at least one judge. After that it takes no more scores or submissions.

A round without criteria that give points cannot be closed, because every team would pass with zero. An event cannot be published or started until all its rounds have such criteria. Practice rounds decide nothing, so they are exempt, but an event needs at least one scored round.

Criteria are locked once an event starts. A round that gives no points can still be filled from the templates while it is open. That stops once a judge has finalized a score there, because that judge could not score the new criteria. For the same reason, a judge cannot finalize while the round gives no points.

A closed round is never closed again. A team whose round has closed can no longer be approved.

## Simultaneous requests

Rules such as "at most five members" and "one team per event" need a read followed by a write. Two requests arriving together can both pass the check. So each request first locks the rows its decision depends on, and the second one waits and then sees the first one's result. If PostgreSQL still has to stop one, the client gets a 409 with the code `ConcurrentUpdate`.

Serializable transactions would need no locks to be chosen, and were used before. But judges scoring different teams clashed too, because PostgreSQL tracks what was read in whole pages of a small table.

Everything goes through the event's row. Work inside the event shares it: a score being saved also holds its submission, and a project being submitted or a change to a team also holds that team. Creating or renaming a team holds its track, so that two teams cannot take one name, and anything that puts someone in a team, or invites them, or answers for them, holds that person's row, because the teams involved are different rows. Several people are locked in the order of their ids. Changing the event or its rounds, closing a round included, holds the event alone. So does changing who judges or mentors a round, because there may be no assignment yet to lock. The order is always the event, then the team or submission, then the track, then the person, so two requests never wait for each other. So:

- One judge's draft and final score are saved one after the other, and a late draft is refused.
- Judges scoring different teams do not wait for each other.
- Closing a round, or cancelling the event, waits for scores and submissions being saved, and those that arrive later are refused.
- Two admins ending an event together, one by closing the final and one by cancelling, leave one result.
- A judge finalizing and a team changing its links take turns. The judge also sends the revision they opened, so a change made while they were still reading is noticed too.
- Two admins who give the same judge different teams do not undo each other. Taking turns is not enough here, because the second would still save what an old screen showed. So the request names the assignments that were on the screen, and gets a 409 with the code `AssignmentChanged` when there are newer ones. Every save writes new rows, so their ids serve as the version, and a separate version column is not needed.
- Someone accepting two invitations at once joins one team, and two people taking the last place leave the team at five.
- Someone joining a team while another one invites them has no invitation left, and an invitation keeps the first answer it got.
- Creating or joining a team while the event is cancelled either finishes first or is refused.
- A member leaving while an admin approves never leaves an approved team with too few members.
- A request to remove a member is either approved or rejected.
- Sending a first submission twice at once keeps one.
- Approving a team or adding criteria from templates cannot happen halfway through a closing.

Audit entries for scores, submissions, closing a round and changing an event or its state are saved in the same transaction as the data. Notifications about teams, scores, submissions and round results are sent only after the commit, so a retry never sends them twice. If sending fails, it is logged and the request still succeeds, because the data is already saved.

Unique indexes back this up: one submission per team and round, one round per place in the order, and one score per judge, submission and criterion.

The tests make the race happen every time instead of by luck. The first request is stopped as it saves, and continues once PostgreSQL reports that the second is waiting for it.

## Security

| Risk | What is done |
|---|---|
| Stolen session | The token is in an HttpOnly cookie that scripts cannot read. Changing a password or role ends existing sessions |
| Cross-site requests | Every write must come from an allowed origin |
| Password guessing | Accounts lock after five failures. Sign-in, registration and reset are limited to ten requests a minute per address. A reset code ends after five wrong tries, and an account gets five codes an hour, whatever the address |
| Harmful uploads | Type is checked from the file's contents, not only its name |
| Exposed personal data | An email is shown only to the person's own team and to staff. Logs leave out query strings |
| Vulnerable packages, leaked secrets | Checked on every pull request and weekly |

## Errors

Every failure has the same body:

```json
{ "code": "RegistrationClosed", "message": "Registration has closed." }
```

Clients act on `code`; `message` is for people. Validation errors add `details` for each field. Unexpected errors add `traceId`, which matches the `X-Request-Id` header and the server's log lines, and never include the cause.

## Lists

Lists that keep growing (users, audit log, notifications) are paged and filtered in the database. They return `{ items, page, pageSize, total }`, sorted with a unique last key so no row is repeated or skipped between pages.

## Known limits

- A round can close when one judge has finalized, even if others have not. Waiting for all of them would let one absent judge block the event.
- A submission is a set of links. A team can still change what is behind them, such as pushing to its repository, after a judge has scored.
- Deleting an event removes everything in it, also after it has ended.
- Notifications are sent after the results are saved. If sending fails or the server stops in between, the results stand but some people are not told.
- Chat and team pages ask the server for updates every few seconds. There are no WebSockets.
- Uploaded files are stored in the database. That is simple to back up, but would not suit large files.
- Someone who knows an email can use up its five reset codes an hour, so the owner may have to wait for a new one. Signing in still works.
- When a new reset code cannot be sent, the code before it has already ended. The page says so, and a new one can be asked for at once.
- The request limit is counted in memory, so it applies per server. Running several servers would need a shared counter.
- Tables are created and updated when the API starts. With several servers this should be a separate deployment step.
- Metrics are collected only while the [dashboard](OPERATIONS.md) is running, and its alerts are not sent anywhere.
- The free hosting plan sleeps when idle, so the first request can take up to a minute.
