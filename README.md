<div align="center">

# SEAL Hackathon Platform

Runs a university hackathon from registration to final ranking.

### [Open the live demo →](https://swp-391-kappa.vercel.app)

The events can take up to a minute to appear while the free server wakes up.

[![Next.js](https://img.shields.io/badge/Next.js-16-000000?style=for-the-badge&logo=nextdotjs&logoColor=white)](https://nextjs.org/)
[![React](https://img.shields.io/badge/React-19-61DAFB?style=for-the-badge&logo=react&logoColor=black)](https://react.dev/)
[![TypeScript](https://img.shields.io/badge/TypeScript-5-3178C6?style=for-the-badge&logo=typescript&logoColor=white)](https://www.typescriptlang.org/)
[![.NET](https://img.shields.io/badge/.NET-10-512BD4?style=for-the-badge&logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![PostgreSQL](https://img.shields.io/badge/PostgreSQL-Supabase-4169E1?style=for-the-badge&logo=postgresql&logoColor=white)](https://supabase.com/)

[![CI](https://github.com/hbphucc/SWP391/actions/workflows/ci.yml/badge.svg)](https://github.com/hbphucc/SWP391/actions/workflows/ci.yml)

</div>

Organisers create an event with rounds, criteria and prizes. Students form teams and submit their work. Judges score it against weighted criteria, and the system ranks the teams and decides who advances.

**Jump to:** [Try it](#try-it) · [My contributions](#my-contributions) · [Engineering challenges](#engineering-challenges) · [Run it locally](#run-it-locally) · [Design notes](docs/DESIGN.md)

## What it does

| Area | Details |
|---|---|
| Accounts | Email or Google sign-in, password reset by emailed code, roles for Admin, Judge, Mentor and Member |
| Events | Rounds, tracks, deadlines, pass thresholds, prizes; draft → published → ongoing → completed |
| Teams | Teams of 3 to 5, invitations, join requests, team chat, and a page that suggests teammates by role, languages and school |
| Submissions | Repository, demo and slide links, editable until the deadline |
| Judging | Weighted criteria, drafts, locked scores, practice rounds, and a block on judges scoring teams they mentor |
| Results | Ranking per track, automatic advancement and elimination, CSV export |
| Analysis | How consistently judges score: intraclass correlation (ICC) and Krippendorff's alpha |
| Administration | User and team approval, searchable audit log, announcements |

The "SEAL Help" chat answers from fixed keywords. It is not an AI model.

## Screenshots

All names and results are sample data.

| Rankings | Teammate suggestions |
|---|---|
| ![Ranking table with scores, prizes and elimination reasons](docs/images/rankings.jpg) | ![Suggested teammates with the reason for each](docs/images/matchmaking.jpg) |
| **Judging** | **User administration** |
| ![Scoring form with weighted criteria](docs/images/scoring.jpg) | ![User list with roles and approval status](docs/images/users.jpg) |

## Try it

**On the live demo**

The [live demo](https://swp-391-kappa.vercel.app) has three sample events: one finished, one being judged and one open for registration until late February 2027.

- Without an account, scroll to **Featured Events** and select **View Details** on *Smart Campus Hackathon* to see its final standings.
- Register as a student to use the dashboard at once, with no approval needed. In **Rankings**, choose *Smart Campus Hackathon* to see who won which prize, and why two teams were eliminated.

Judge, mentor and admin accounts there are not public.

**On your computer**

To try judging, [run it locally](#run-it-locally) with the [sample data](#sample-data), which has the same three events.

| Sign in as ([full addresses](#sample-data)) | What to try |
|---|---|
| Student: `demo.student1` | In **Rankings**, choose *Smart Campus Hackathon* to see how the team won |
| Student: `demo.student19` | On the dashboard, **Matchmaking** suggests teammates and says why |
| Judge: `demo.judge1` | The scoring steps below. **Analytics** shows how closely the judges agree |
| Mentor: `demo.mentor` | The two winning teams, and notes for them |
| Admin: the account you set in `AdminBootstrap` | Events, rounds and criteria, judge assignments, closing a round, the audit log |

**See a score change the ranking**

1. Sign in as `demo.judge1` and open **Rankings**. Choose *Health Tech Hackathon* and the *Qualifier* round. Pulse Point and Med Minders both have 80. Pulse Point is first because it submitted earlier.
2. Fit Folk is last with 59, although this judge has a draft of 90 for it. Drafts do not count.
3. Open **Scoring**, choose Calm Corner, give it 10 for everything and select **Finalize**.
4. Go back to **Rankings**. Calm Corner has moved from third to first, from 69 to 84.5.
5. As the admin, open the event's rounds and select **End Round & Reveal Scores** for the Qualifier. Calm Corner and Pulse Point advance, the top two in the ranking.

## Built with

| Part | Technology |
|---|---|
| Frontend | Next.js 16, React 19, TypeScript, Ant Design, React Query |
| Backend | ASP.NET Core 10, Entity Framework Core 10, ASP.NET Identity |
| Database | PostgreSQL |
| Tests | xUnit with a real PostgreSQL (Testcontainers), Vitest and Testing Library, Playwright |
| Hosting | Vercel (frontend), Render (backend), Supabase (database) |

```mermaid
flowchart LR
    UI["Next.js frontend"] -- "JSON over HTTPS<br/>HttpOnly cookie" --> API["ASP.NET Core API"]
    API --> DB[("PostgreSQL")]
    API --> MAIL["SMTP email"]
    API --> GOOGLE["Google sign-in"]
```

[docs/DESIGN.md](docs/DESIGN.md) explains the scoring rules, how simultaneous requests are handled, the security choices, and the known limits. [docs/BUSINESS_RULES.md](docs/BUSINESS_RULES.md) lists what each state of an event, round and team allows. [docs/BENCHMARK.md](docs/BENCHMARK.md) has the load test, what was slow and what changed. [docs/OPERATIONS.md](docs/OPERATIONS.md) explains how the running site is watched.

## Engineering challenges

**1. The ranking page and the prizes could disagree.** Three places worked out scores on their own. The ranking put the earlier submission first when scores were equal, but advancing teams and awarding prizes did not, so the team shown first might not have won. Drafts were counted too. Now [one set of rules](seal-hackathon-be/Services/Common/ScoreRules.cs) decides scores and order everywhere, and tests check that final ranks and the champion match the ranking page.

**2. Two people acting at the same moment.** Two students taking the last place in a team, a draft saved while the same judge finalizes in another tab, two admins closing one round: each request passes its check before the other has saved. At first PostgreSQL's serializable transactions rejected one of them. But judges scoring *different* teams clashed too: with 30 saving at once it took over 4 seconds and some were refused. Now each request [locks only the rows it depends on](seal-hackathon-be/Services/Common/EventLock.cs), always in the same order, and the same test finishes in under a quarter of a second with none refused. The tests hold one request at the moment of saving, so the clash happens on every run.

**3. Can the judges' scores be trusted?** An average hides judges who disagree. The analysis page measures agreement with ICC and Krippendorff's alpha. A practice round lets judges score the same sample and compare before the real one, without affecting any result. A judge cannot score a team they mentor.

## Run it locally

You need Docker, the .NET 10 SDK and Node.js 22.

**1. Database**

```bash
docker run -d --name seal-db -e POSTGRES_PASSWORD=local -p 5432:5432 postgres:16-alpine
```

**2. Backend**

```bash
cd seal-hackathon-be
cp appsettings.Example.json appsettings.json
```

In `appsettings.json`, set:

- `ConnectionStrings:DefaultConnection` to `Host=localhost;Database=postgres;Username=postgres;Password=local`
- `Jwt:Key` to any random text of 32 characters or more
- `Cors:AllowedOrigins` to `["http://localhost:3000"]`
- `AdminBootstrap` to `Enabled: true` with an email and password, for the first admin account. The password needs 6 characters or more, with an upper-case letter, a lower-case letter, a digit and a symbol

```bash
dotnet run
```

The API creates its tables on startup. Swagger is at http://localhost:5050/swagger.

**3. Frontend**

```bash
cd seal-hackathon-fe
npm ci
echo "NEXT_PUBLIC_API_BASE_URL=http://localhost:5050/api" > .env.local
npm run dev
```

Open http://localhost:3000.

### Sample data

The sample data has three events: one finished, one being judged and one open for registration. All people in it are invented. To add it, put this in `appsettings.json` with a password of your own, and start the backend again:

```json
"DemoData": { "Enabled": true, "Password": "<your password>" }
```

With that password you can sign in as:

| Account | Role |
|---|---|
| `demo.student1@example.com` | Leader of a winning team |
| `demo.student19@example.com` | Leader of a team that still has room |
| `demo.judge1@example.com` | Judge |
| `demo.mentor@example.com` | Mentor |

It is added once. Turning the setting off later does not remove it.

## Tests

The backend tests start their own PostgreSQL, so Docker must be running.

```bash
dotnet test seal-hackathon-be.Tests/SEAL.NET.Tests.csproj
```

The frontend tests need only Node.js. They cover sign-in, page access, teams, submissions, scoring and the main admin screens.

```bash
cd seal-hackathon-fe
npm test
```

The end-to-end test plays one whole competition in real browsers: an admin creates an event, nine students sign up and form three teams, a judge scores two rounds, and the right team becomes champion. It starts its own backend and database in Docker and takes one to two minutes, partly waiting for registration to close.

```bash
npx playwright install chromium
npm run e2e
```

Every pull request runs all three, the frontend lint and build, the tests of the alerts and the uptime check, a check for packages with known vulnerabilities, and a scan of the git history for leaked secrets.

## Settings

Use environment variables in production, with `__` in place of `:`. Never commit real values. [`.env.example`](seal-hackathon-be/.env.example) lists them all.

| Key | Purpose |
|---|---|
| `ConnectionStrings:DefaultConnection` | PostgreSQL connection. With Supabase, use the session pooler (port 5432) |
| `Jwt:Key` | Signs sessions. At least 32 characters |
| `Cors:AllowedOrigins` | Frontend addresses allowed to call the API |
| `Google:ClientId` | Google sign-in |
| `Email:Smtp:*` | Sends password-reset codes and notifications |
| `AdminBootstrap:*` | Creates the first admin. Turn off afterwards |
| `Metrics:Token` | Turns on `/metrics` for the [dashboard and alerts](docs/OPERATIONS.md) |
| `DemoData:*` | Adds the sample data |

## Project layout

```
seal-hackathon-fe/         Next.js frontend
monitoring/                Dashboard, alerts and uptime check
seal-hackathon-be/         ASP.NET Core API
  Controllers/             HTTP endpoints
  Services/                Business rules
  Data/, Migrations/       Database context, startup data, schema history
seal-hackathon-be.Tests/   Unit and integration tests
benchmarks/                Load test with k6
docs/                      Design, business rules, benchmark and operations
```

## My contributions

SEAL was built by four students for SWP391, Software Engineering Project. I am [hbphucc](https://github.com/hbphucc), and I worked mainly on the backend:

- **Judging:** the shared scoring and ranking rules, locking scores, and closing rounds safely
- **Judge agreement:** ICC, Krippendorff's alpha and practice rounds
- **Data safety:** simultaneous team changes, the mentor and judge conflict check, and keeping emails private
- **Frontend structure:** moved data loading to React Query and split up the largest pages
- **Quality and delivery:** backend and frontend tests, CI, security scans, sample data, deployment and these documents

Teammates built much of the rest, including team chat, password reset by email, the mentor workflows, event creation, file storage and the first admin analytics. The [commit history](https://github.com/hbphucc/SWP391/commits/main) shows who did what.
