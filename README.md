<div align="center">

# SEAL Hackathon Platform

Runs a university hackathon from registration to final ranking.

[![Next.js](https://img.shields.io/badge/Next.js-16-000000?style=for-the-badge&logo=nextdotjs&logoColor=white)](https://nextjs.org/)
[![React](https://img.shields.io/badge/React-19-61DAFB?style=for-the-badge&logo=react&logoColor=black)](https://react.dev/)
[![TypeScript](https://img.shields.io/badge/TypeScript-5-3178C6?style=for-the-badge&logo=typescript&logoColor=white)](https://www.typescriptlang.org/)
[![.NET](https://img.shields.io/badge/.NET-8-512BD4?style=for-the-badge&logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![PostgreSQL](https://img.shields.io/badge/PostgreSQL-Supabase-4169E1?style=for-the-badge&logo=postgresql&logoColor=white)](https://supabase.com/)

[![CI](https://github.com/hbphucc/SWP391/actions/workflows/ci.yml/badge.svg)](https://github.com/hbphucc/SWP391/actions/workflows/ci.yml)

</div>

Organisers create an event with rounds, criteria and prizes. Students form teams and submit their work. Judges score it against weighted criteria, and the system ranks the teams and decides who advances.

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

## Built with

| Part | Technology |
|---|---|
| Frontend | Next.js 16, React 19, TypeScript, Ant Design, React Query |
| Backend | ASP.NET Core 8, Entity Framework Core 8, ASP.NET Identity |
| Database | PostgreSQL |
| Tests | xUnit with a real PostgreSQL (Testcontainers), Vitest and Testing Library |
| Hosting | Vercel (frontend), Render (backend), Supabase (database) |

```mermaid
flowchart LR
    UI["Next.js frontend"] -- "JSON over HTTPS<br/>HttpOnly cookie" --> API["ASP.NET Core API"]
    API --> DB[("PostgreSQL")]
    API --> MAIL["SMTP email"]
    API --> GOOGLE["Google sign-in"]
```

[docs/DESIGN.md](docs/DESIGN.md) explains the scoring rules, how simultaneous requests are handled, the security choices, and the known limits.

## Run it locally

You need Docker, the .NET 8 SDK and Node.js 22.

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
- `AdminBootstrap` to `Enabled: true` with an email and password, for the first admin account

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

Set `DemoData:Enabled` to `true` to add one finished event with scores and rankings, and one open for registration. All people in it are invented. Set `DemoData:Password` as well to be able to sign in as:

| Account | Role |
|---|---|
| `demo.student1@example.com` | Leader of a winning team |
| `demo.judge1@example.com` | Judge |
| `demo.mentor@example.com` | Mentor |

It is added once. Turning the setting off later does not remove it.

## Tests

The backend tests start their own PostgreSQL, so Docker must be running.

```bash
dotnet test seal-hackathon-be.Tests/SEAL.NET.Tests.csproj
```

The frontend tests need only Node.js. They cover sign-in, page access, creating a team and scoring.

```bash
cd seal-hackathon-fe
npm test
```

Every pull request runs both, the frontend lint and build, a check for packages with known vulnerabilities, and a scan of the git history for leaked secrets.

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
| `Metrics:Token` | Turns on `/metrics` for Prometheus |
| `DemoData:*` | Adds the sample data |

## Project layout

```
seal-hackathon-fe/         Next.js frontend
seal-hackathon-be/         ASP.NET Core API
  Controllers/             HTTP endpoints
  Services/                Business rules
  Data/, Migrations/       Database context, startup data, schema history
seal-hackathon-be.Tests/   Unit and integration tests
docs/                      Design notes
```

## Team

Built by the SEAL team for SWP391, Software Engineering Project.
