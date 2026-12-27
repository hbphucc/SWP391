# Design notes

What the system has to get right, and the choices behind it.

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
- Practice (calibration) rounds are left out.
- Equal scores are ordered by submission time, earlier first.
- To advance, a team must reach the round's pass threshold, or 40% of the total weight when none is set. If the round limits how many advance, only the best ones do.
- In the last round, ranks and prizes are given per track. A team that is below the threshold, or did not submit to the last round, wins nothing.

`ScoreRules` is the only place that turns marks into scores and scores into an order. The ranking page, advancement, prizes and the scores shown to teams all use it, so they cannot disagree.

A judge finalizes once every criterion has a mark, which locks all of them. A judge cannot score a team they mentor. A round closes only when every submitted project has a finalized score from at least one judge. After that its scores cannot change.

## Simultaneous requests

Rules such as "at most five members" and "one team per event" need a read followed by a write. Two requests arriving together can both pass the check. These operations run in a serializable transaction, so PostgreSQL rejects one of them. It is retried, and then sees the other's result. If retries run out, the client gets a 409 with the code `ConcurrentUpdate`.

Judging locks rows instead. Under serializable transactions, judges scoring different teams clashed too, because PostgreSQL tracks what was read in whole pages of a small table. A save now holds its submission and shares the round. Closing a round holds the round. So:

- One judge's draft and final score are saved one after the other, and a late draft is refused.
- Judges scoring different teams do not wait for each other.
- Closing a round waits for scores being saved, and scores that arrive later are refused.

Notifications about scores and round results are sent only after the commit, so a retry never sends them twice.

Unique indexes back this up, for example one score per judge, submission and criterion.

The tests hold requests at the moment of saving, so the race happens every time instead of by luck.

## Security

| Risk | What is done |
|---|---|
| Stolen session | The token is in an HttpOnly cookie that scripts cannot read. Changing a password or role ends existing sessions |
| Cross-site requests | Every write must come from an allowed origin |
| Password guessing | Accounts lock after five failures. Sign-in, registration and reset are limited to ten requests a minute per address |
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
- A team can still edit its links until the deadline, even after a judge has finalized. Judges are expected to score after the deadline.
- Notifications are sent after the results are saved. If the server stops in between, the results stand but some people are not told.
- Chat and team pages ask the server for updates every few seconds. There are no WebSockets.
- Uploaded files are stored in the database. That is simple to back up, but would not suit large files.
- The request limit is counted in memory, so it applies per server. Running several servers would need a shared counter.
- Tables are created and updated when the API starts. With several servers this should be a separate deployment step.
- Metrics are available, but nothing collects them yet.
- The free hosting plan sleeps when idle, so the first request can take up to a minute.
