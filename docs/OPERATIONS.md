# Watching the site

Three things answer three questions.

| Question | Where to look |
|---|---|
| Is the site working? | [Uptime](../.github/workflows/uptime.yml) checks it every ten minutes and opens an issue when it is not |
| What is slow or failing? | The dashboard, drawn by Grafana from the backend's `/metrics` |
| What happened to this one request? | The backend's log. Search for the reference in the error message |

## Is it working

GitHub opens the home page and the backend's `/health`, which also asks the database. When one does not answer in full three times in a row, an issue called "The site is not working" says which one and why, and GitHub emails whoever watches the repository. The issue closes when both answer again, so one outage is one issue.

The free hosting plan puts the backend to sleep after a quiet while. The host may then ask for a real browser before it wakes it, and the site shows no events until somebody opens the backend's address. The issue says so when that is the reason. Checking every ten minutes may also keep it awake, but GitHub does not promise to start on time.

GitHub turns scheduled checks off when a repository has had no activity for 60 days.

## The dashboard

It needs Docker, and a backend with `Metrics:Token` set to any random text. For a local one, that is `Metrics` in `appsettings.json`.

```bash
cp monitoring/.env.example monitoring/.env
```

Set `METRICS_TOKEN` in that file to the same value, then start it:

```bash
docker compose -f monitoring/compose.yml up -d
```

Open http://localhost:3030. On Linux, containers cannot reach a backend that listens on localhost only, so start it with `dotnet run --urls http://0.0.0.0:5050`.

Only this computer can open the dashboard, and nobody has to sign in. To watch the deployed backend, set `BACKEND` to its host name and `SCHEME=https`. Metrics are kept for 15 days, and only while this is running.

It shows whether the backend is up, how many requests there are and how long they take, which fail, the ten slowest addresses, database connections and commands, and memory.

| Alert | Fires when |
|---|---|
| `BackendDown` | The backend has not answered for two minutes |
| `ManyErrors` | More than 5% of requests fail, and more than five of them in five minutes |
| `SlowAnswers` | One request in twenty takes over a second, for five minutes |
| `WaitingForTheDatabase` | Requests wait for a free connection for two minutes |

Requests to `/health` and `/metrics` count neither as failed nor as slow.

Alerts appear on the dashboard and are not sent anywhere. The uptime check is what reaches people. [`alerts.test.yml`](../monitoring/alerts.test.yml) checks when each one fires, on every pull request.

## One request

Every answer has an `X-Request-Id` header. Unexpected errors show it to the user as "reference". Each log line written during that request has the same `RequestId`, one JSON object per line. Query strings are left out, because searches put names and emails in them.
