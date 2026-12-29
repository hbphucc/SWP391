# Benchmark

How fast the backend answers, what was slow, and what changed. Measured on 30 December 2026.

The heavy pages answer about 3 to 13 times faster. With 400 people on the site, 95% of answers came within 8 ms instead of 500 ms.

## Run it

It needs Docker and takes about five minutes. Close other heavy programs first.

```bash
benchmarks/run.sh
```

To compare with another version, check it out elsewhere and give the path of its `seal-hackathon-be` folder. `QUERIES=1` also prints where the database spent its time.

```bash
QUERIES=1 benchmarks/run.sh ../old-version/seal-hackathon-be
```

## What is measured

- **Machine:** the backend and PostgreSQL 16 in Docker with one CPU core each, 512 MB and 1 GB of memory, on an Apple M5 Pro. k6 runs on the same laptop.
- **Data:** 20 events, 1,200 teams, 5,000 students, 1,710 submissions, 20,520 marks, 150,000 notifications and 120,000 chat messages. That is far more than the site has today. [`seed.sql`](../benchmarks/seed.sql) creates the same data every time.
- **One request at a time:** what each request costs when nothing else happens.
- **People at once:** six in ten have their team page open, which asks for the team, invitations and chat every 3 seconds. One in ten is a judge. The rest look at events and results. These are k6 virtual users, and they share 36 student and 9 judge accounts. A round with 100 people comes first and is not counted.

"Before" is commit `4522ab4`. Both versions ran the same script on the same data.

## One request at a time

Milliseconds, the middle value and the one 95% stay under.

| Request | Before | After | Before, 95% | After, 95% |
|---|---:|---:|---:|---:|
| Events, on the home page | 16 | **2.0** | 28 | 2.4 |
| One event | 3.3 | **1.6** | 4.2 | 2.1 |
| Winners of an event | 24 | **6.4** | 47 | 7.6 |
| Ranking of the first round | 23 | **7.8** | 40 | 14 |
| Overall ranking | 38 | **8.1** | 66 | 12 |
| Event report | 34 | **7.4** | 67 | 11 |
| Teams to join | 11 | **2.2** | 12 | 2.8 |
| Judge's scoring queue | 48 | **5.1** | 64 | 6.6 |
| Admin: broadcasts sent | 119 | **10** | 125 | 11 |
| Admin: teams of an event | 36 | **2.7** | 59 | 3.3 |
| My teams | 3.4 | **2.5** | 4.0 | 3.0 |

Invitations, chat, notifications, the audit log and the judge's dashboard did not change.

## People at once

| People | Requests in 40 s, before | After | 95% within, before | After |
|---:|---:|---:|---:|---:|
| 100 | 2,924 | 2,924 | 22 ms | 12 ms |
| 200 | 5,827 | 5,860 | 23 ms | 8.7 ms |
| 400 | 10,574 | 11,660 | 500 ms | **8.4 ms** |
| 800 | 8,504 | 22,010 | 5,596 ms | **479 ms** |

No request failed. The old version could not keep up with 400 people, and the new one is at its limit with 800.

## What was slow

| Where | Why | Now |
|---|---|---|
| Broadcasts sent | Taking the first row of each group made PostgreSQL search the table again for every column: 86,000 pages read for ten lines | Grouped by the text itself, 2,500 pages |
| Events | Loaded every team and submission of every event to count them | The database counts |
| Rankings and report | Repeated the whole team, submission and criterion, and the judge's comment, for every mark | Reads the marks and the columns shown |
| Scoring queue | Loaded all marks, then searched the list once for each submission | The database says how far each one is |
| Teams to join | Loaded whole user accounts to show names | Reads the names |
| Admin: teams | Sent all teams of all events, 1 MB, to show one event | The page asks for one event, 51 KB |
| My teams | Five queries, asked for every three seconds | Three, or four when the round has a prompt file |

The rules did not move. `ScoreRules` still turns marks into scores for the ranking, for advancing and for prizes, so they cannot disagree.

To check that only the speed changed, both versions answered 107 requests on one database with drafts, ties, practice rounds, missing submissions and withdrawn teams added. The answers were the same, down to the last digit of each score. Only the ranking of one category's round has a new field, the category's name. After that, practice rounds stopped counting as submitted rounds in the report and the overall ranking.

No index was added. The slow queries already had the ones they needed, but read far more than they showed.

## What the numbers do not say

- They compare two versions. They do not predict production, where the free server has a fraction of a core and the database is reached over a network.
- A backend that has just started is much slower, because .NET compiles the code quickly first and properly later. The first round of 400 people took 885 ms for 95%, and the next one 7 ms. With `DOTNET_TieredCompilation=0`, which compiles properly at once, the first round took 8 ms. It is not turned on, because it can make starting slower and that was not measured.
- The judge's dashboard still takes 13 ms, because it goes through every event the judge ever had. It is not asked for repeatedly, so it was left.
- With many people, most of the work is team pages asking every three seconds whether something changed. Asking less often is the next thing to try.
