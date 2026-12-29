-- Twenty events of sixty teams, the last two still running. The ids come from names, so
-- load.js can work them out and every run has the same data. Everybody is invented.
\set ON_ERROR_STOP on
begin;
create extension if not exists pg_stat_statements;
create function pg_temp.id(name text) returns uuid language sql immutable as $$ select md5(name)::uuid $$;
-- The same "random" number from 0 to n - 1 each time.
create function pg_temp.pick(name text, n int) returns int language sql immutable as
  $$ select (abs(hashtext(name)::bigint) % n)::int $$;

create temp table e as
  select n, pg_temp.id('event ' || n) as id, date_trunc('day', now() at time zone 'utc') - (20 - n) * interval '60 days' as day,
         case n when 20 then 5 when 19 then 1 else 2 end as status
  from generate_series(1, 20) n;
insert into "Events" ("EventId", "EventName", "Description", "RegistrationStartDate", "RegistrationEndDate",
                      "StartDate", "EndDate", "Status", "CreatedAt")
  select id, 'Hackathon ' || n, repeat('A weekend of building things. ', 10), day - interval '30 days',
         day + interval '10 days', day + interval '10 days', day + interval '70 days', status, day - interval '40 days' from e;

insert into "Rounds" ("RoundId", "RoundName", "RoundOrder", "MaxTeamsAdvancing", "SubmissionDeadline", "EventId", "IsCompleted")
  select pg_temp.id('round ' || r || ' of ' || n), case r when 1 then 'Qualifier' else 'Final' end, r, 10,
         day + interval '10 days' + r * interval '20 days', id, status = 2 or (status = 1 and r = 1)
  from e, generate_series(1, 2) r;
insert into "Criteria" ("CriteriaId", "CriteriaName", "Description", "Weight", "MaxScore", "RoundId")
  select pg_temp.id('criterion ' || c || ' of ' || r || ' of ' || n), 'Criterion ' || c, repeat('What the judges look at. ', 8),
         25, 10, pg_temp.id('round ' || r || ' of ' || n)
  from e, generate_series(1, 2) r, generate_series(1, 4) c;
insert into "Categories" ("CategoryId", "CategoryName", "Description", "EventId")
  select pg_temp.id('category ' || c || ' of ' || n), 'Category ' || c, 'Projects of one kind.', id
  from e, generate_series(0, 2) c;

-- Everybody has the administrator's password, so load.js can sign in as anyone.
create temp table people as
  select 'student' || n as name, 'Member' as role from generate_series(1, 5000) n
  union all select 'judge' || n, 'Judge' from generate_series(0, 8) n;
insert into "Users" ("Id", "FullName", "IsApproved", "CreatedAt", "StudentCode", "SchoolName", "UserName", "NormalizedUserName",
                     "Email", "NormalizedEmail", "EmailConfirmed", "PasswordHash", "SecurityStamp", "ConcurrencyStamp",
                     "PhoneNumberConfirmed", "TwoFactorEnabled", "LockoutEnabled", "AccessFailedCount")
  select pg_temp.id(name), initcap(name), true, now() at time zone 'utc', case role when 'Member' then name end, 'A university',
         name || '@example.com', upper(name || '@example.com'), name || '@example.com', upper(name || '@example.com'), true,
         admin."PasswordHash", md5(name || 'stamp'), md5(name || 'concurrency'), false, false, true, 0
  from people, "Users" admin where admin."Email" = 'admin@example.com';
insert into "UserRoles" ("UserId", "RoleId") select pg_temp.id(name), "Id" from people join "Roles" on "Name" = role;

-- Sixty teams of four in each event. Students 4801 to 5000 have none.
create temp table t as
  select e.*, k, pg_temp.id('team ' || k || ' of ' || n) as team, k % 3 as category, (n - 1) * 240 + (k - 1) * 4 as before_first,
         k <= 30 and status <> 5 as in_final
  from e, generate_series(1, 60) k;
insert into "Teams" ("TeamId", "TeamName", "Status", "CreatedAt", "LeaderId", "CurrentRoundId", "CategoryId", "FinalRank", "EliminationReason")
  select team, 'Team ' || k, case when status = 5 then 0 when not in_final then 3 when status = 2 and k <= 3 then 5 else 1 end,
         day, pg_temp.id('student' || before_first + 1), pg_temp.id('round ' || case when in_final then 2 else 1 end || ' of ' || n),
         pg_temp.id('category ' || category || ' of ' || n), case when status = 2 and in_final then (k + 2) / 3 end,
         case when not in_final and status <> 5 then 'Eliminated because team did not place in the top 10 of track.' end
  from t;
insert into "TeamMembers" ("TeamMemberId", "Role", "JoinedAt", "TeamId", "UserId")
  select pg_temp.id('member ' || before_first + m), case m when 1 then 'Leader' else 'Member' end, day, team,
         pg_temp.id('student' || before_first + m)
  from t, generate_series(1, 4) m;

insert into "JudgeAssignments" ("AssignmentId", "RoundId", "CategoryId", "JudgeId")
  select pg_temp.id(concat_ws(' ', 'assignment', n, r, c, j)), pg_temp.id('round ' || r || ' of ' || n),
         pg_temp.id('category ' || c || ' of ' || n), pg_temp.id('judge' || c * 3 + j)
  from e, generate_series(1, 2) r, generate_series(0, 2) c, generate_series(0, 2) j;
insert into "Submissions" ("SubmissionId", "Title", "RepositoryUrl", "DemoUrl", "SlideUrl", "SubmittedAt", "RoundId", "TeamId")
  select pg_temp.id(concat_ws(' ', 'submission', n, r, k)), 'Project of team ' || k, 'https://github.com/example/project-' || k,
         'https://example.com/demo/' || k, 'https://example.com/slides/' || k,
         day + interval '9 days' + r * interval '20 days' + k * interval '1 minute', pg_temp.id('round ' || r || ' of ' || n), team
  from t, generate_series(1, 2) r where status <> 5 and (r = 1 or in_final);
insert into "Scores" ("ScoreId", "SubmissionId", "JudgeId", "CriteriaId", "ScoreValue", "Comment", "IsLocked", "SubmissionRevision", "CreatedAt")
  select pg_temp.id(concat_ws(' ', 'score', n, r, k, j, c)), pg_temp.id(concat_ws(' ', 'submission', n, r, k)),
         pg_temp.id('judge' || category * 3 + j), pg_temp.id('criterion ' || c || ' of ' || r || ' of ' || n),
         5 + pg_temp.pick(concat_ws(' ', n, r, k, j, c), 11) * 0.5, repeat('Some thoughts on this. ', 5), true, 1, day + interval '30 days'
  from t, generate_series(1, 2) r, generate_series(0, 2) j, generate_series(1, 4) c where status <> 5 and (r = 1 or in_final);

insert into "TeamChatMessages" ("Id", "TeamId", "SenderId", "SenderName", "SenderRole", "Message", "SentAt")
  select pg_temp.id(concat_ws(' ', 'chat', n, k, m)), team, pg_temp.id('student' || before_first + 1 + m % 4), 'Student', 'Member',
         repeat('We should talk about this. ', 3), day + m * interval '1 hour'
  from t, generate_series(1, 100) m;
insert into "Notifications" ("Id", "UserId", "Title", "Message", "Type", "IsBroadcast", "IsRead", "CreatedAt")
  select pg_temp.id(concat_ws(' ', 'notice', name, m)), pg_temp.id(name), 'Something happened', 'Something happened to your team.', 'info',
         false, m > 3, now() at time zone 'utc' - m * interval '1 day'
  from people, generate_series(1, 20) m;
insert into "Notifications" ("Id", "UserId", "Title", "Message", "Type", "IsBroadcast", "BroadcastId", "IsRead", "CreatedAt")
  select pg_temp.id(concat_ws(' ', 'broadcast', name, m)), pg_temp.id(name), 'News ' || m, 'Something everybody should know.', 'info',
         true, pg_temp.id('broadcast ' || m), true, now() at time zone 'utc' - m * interval '30 days'
  from people, generate_series(1, 10) m;
insert into "AuditLogs" ("Id", "ActorUserId", "Action", "EntityType", "EntityId", "Description", "CreatedAt")
  select pg_temp.id('audit ' || m), pg_temp.id('judge' || m % 9), 'submit_evaluation', 'Submission', m::text, 'Scored a team.',
         now() at time zone 'utc' - m * interval '10 minutes'
  from generate_series(1, 100000) m;
commit;
vacuum analyze;
