using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using SEAL.NET.Models.Entities;
using SEAL.NET.Models.Enums;

namespace SEAL.NET.Data
{
    /// <summary>
    /// Fills an empty site with a finished event, one open for registration and one being
    /// judged, so a visitor sees every screen with something on it and can try scoring.
    /// Runs only when <c>DemoData:Enabled</c> is set. Every person is invented and every address is on example.com.
    /// </summary>
    public sealed class DemoSeeder(ApplicationDbContext context, IPasswordHasher<ApplicationUser> hasher)
    {
        public static readonly Guid FinishedEventId = new("5ea10000-0000-4000-8000-000000000001");
        public static readonly Guid OpenEventId = new("5ea10000-0000-4000-8000-000000000002");
        public static readonly Guid JudgingEventId = new("5ea10000-0000-4000-8000-000000000003");

        private sealed record CriterionPlan(string Name, string Description, decimal Weight, CriterionType Type);

        /// <summary>Marks out of ten, one per criterion. No final marks means eliminated in round one.</summary>
        private sealed record TeamPlan(
            string Name, string Project, string[] Members, decimal[] Qualifier, decimal[]? Final, int? Rank);

        private static readonly CriterionPlan[] CriteriaPlans =
        [
            new("Innovation", "How new and useful the idea is.", 30, CriterionType.Soft),
            new("Technical quality", "Architecture, code quality and how well it works.", 40, CriterionType.Technical),
            new("Presentation", "How clearly the team explains the problem and the solution.", 30, CriterionType.Soft)
        ];

        private static readonly (string Category, TeamPlan[] Teams)[] FinishedPlans =
        [
            ("Web Development",
            [
                new("Byte Builders", "Campus room finder", ["Trần Minh Khoa", "Lê Thu Hà", "Phạm Gia Huy"], [8, 8.5m, 8], [8.5m, 9, 8.5m], 1),
                new("Lotus Stack", "Shared study notes", ["Nguyễn Hải Đăng", "Võ Ngọc Mai", "Đỗ Quang Vinh"], [7.5m, 7, 8], [7.5m, 7.5m, 8], 2),
                new("Night Owls", "Club event calendar", ["Bùi Anh Tuấn", "Hồ Thanh Trúc", "Ngô Đức Long"], [4, 3, 4], null, null)
            ]),
            ("AI & Machine Learning",
            [
                new("Tensor Tigers", "Canteen queue forecast", ["Đặng Khánh Linh", "Vũ Hoàng Nam", "Lý Bảo Châu"], [8.5m, 7.5m, 7.5m], [9, 8, 8], 1),
                new("Deep Rice", "Leaf disease detection", ["Trịnh Quốc Bảo", "Mai Phương Anh", "Tạ Đình Phong"], [7, 8, 7], [7.5m, 8, 7], 2),
                new("Data Drifters", "Bus arrival estimates", ["Cao Nhật Minh", "Dương Yến Nhi", "Phan Tấn Tài"], [3.5m, 4, 3], null, null)
            ])
        ];

        private readonly DateTime _today = DateTime.UtcNow.Date;
        private string? _password;
        private Dictionary<string, Guid> _roles = [];
        private int _studentNumber;

        /// <param name="password">Shared by the demo accounts. Without one, nobody can sign in to them.</param>
        public async Task SeedAsync(string? password)
        {
            if (await context.Events.AnyAsync(e => e.EventId == FinishedEventId || e.EventId == OpenEventId))
                return;

            _password = string.IsNullOrWhiteSpace(password) ? null : password;
            _roles = await context.Roles.ToDictionaryAsync(r => r.Name!, r => r.Id);
            var tracks = await context.Tracks.ToDictionaryAsync(t => t.Name, t => t.TrackId);

            var lecturer = AddStaff("Judge", "demo.judge1", "Hoàng Văn Sơn", JudgeType.Internal);
            var engineer = AddStaff("Judge", "demo.judge2", "Lâm Tuyết Nga", JudgeType.Guest);

            AddFinishedEvent(tracks, lecturer, engineer);
            AddOpenEvent(tracks);
            AddJudgingEvent(tracks, lecturer, engineer);

            // One save, so a failure leaves nothing half-made for the check above to trust.
            await context.SaveChangesAsync();
        }

        private void AddFinishedEvent(
            Dictionary<string, Guid> tracks, ApplicationUser lecturer, ApplicationUser engineer)
        {
            var start = _today.AddDays(-30);
            var competition = new Event
            {
                EventId = FinishedEventId,
                EventName = "Smart Campus Hackathon (sample)",
                Description = "Sample data. Teams built tools for everyday campus life over two rounds.",
                RegistrationStartDate = start.AddDays(-30),
                RegistrationEndDate = start.AddDays(-3),
                StartDate = start,
                EndDate = start.AddDays(9),
                Status = EventStatus.Completed,
                CreatedAt = start.AddDays(-35)
            };
            var qualifier = AddRound(competition, "Qualifier", 1, start.AddDays(3).AddHours(17));
            var final = AddRound(competition, "Final", 2, start.AddDays(8).AddHours(17));
            AddPrizes(competition);

            var mentor = AddStaff("Mentor", "demo.mentor", "Đinh Công Thành");
            competition.RegisteredJudges.AddRange([lecturer, engineer]);
            competition.RegisteredMentors.Add(mentor);
            context.Add(competition);

            foreach (var (categoryName, plans) in FinishedPlans)
            {
                var category = AddCategory(competition, categoryName, tracks);
                foreach (var round in new[] { qualifier, final })
                    foreach (var judge in new[] { lecturer, engineer })
                        context.Add(new JudgeAssignment { Round = round, Category = category, Judge = judge });

                foreach (var plan in plans)
                    AddFinishedTeam(plan, category, qualifier, final, lecturer, engineer, mentor);
            }
        }

        private void AddFinishedTeam(
            TeamPlan plan, Category category, Round qualifier, Round final,
            ApplicationUser lecturer, ApplicationUser engineer, ApplicationUser mentor)
        {
            var team = AddTeam(plan.Name, category, plan.Members, qualifier.Event.RegistrationEndDate.AddDays(-5));
            team.CurrentRound = plan.Final == null ? qualifier : final;
            team.FinalRank = plan.Rank;
            team.FinalPrize = plan.Rank switch { 1 => "First Prize (10,000,000 VND)", 2 => "Second Prize (5,000,000 VND)", _ => null };
            team.Status = plan.Rank == 1 ? TeamStatus.Champion : plan.Final == null ? TeamStatus.Eliminated : TeamStatus.Approved;

            if (plan.Final == null)
            {
                team.EliminationReason = "Eliminated because score was below the pass threshold (50.0).";
                team.EliminatedAt = qualifier.SubmissionDeadline!.Value.AddDays(1);
            }

            AddScoredSubmission(plan.Project, plan.Qualifier, team, qualifier, lecturer, engineer);
            if (plan.Final != null)
                AddScoredSubmission(plan.Project, plan.Final, team, final, lecturer, engineer);

            if (plan.Rank == 1)
                context.Add(new MentorAssignment
                {
                    Mentor = mentor, Team = team, Round = final, Status = InvitationStatus.Accepted, IsActive = true,
                    AssignedAt = qualifier.SubmissionDeadline!.Value.AddDays(1)
                });
        }

        private void AddScoredSubmission(
            string project, decimal[] marks, Team team, Round round, ApplicationUser lecturer, ApplicationUser engineer)
        {
            var submission = AddSubmission(project, team, round, hoursBeforeDeadline: 4);

            // The judges differ by half a mark either way: close, but not suspiciously equal.
            foreach (var (judge, difference) in new[] { (lecturer, -0.5m), (engineer, 0.5m) })
                AddScores(submission, judge, marks.Select(mark => mark + difference), isLocked: true);
        }

        private Submission AddSubmission(string project, Team team, Round round, int hoursBeforeDeadline)
        {
            var submission = new Submission
            {
                Title = project,
                Team = team,
                Round = round,
                RepositoryUrl = "https://example.com/repository",
                DemoUrl = "https://example.com/demo",
                SlideUrl = "https://example.com/slides",
                SubmittedAt = round.SubmissionDeadline!.Value.AddHours(-hoursBeforeDeadline)
            };
            context.Add(submission);
            return submission;
        }

        private void AddScores(Submission submission, ApplicationUser judge, IEnumerable<decimal> marks, bool isLocked)
        {
            foreach (var (criteria, mark) in submission.Round.CriteriaList.Zip(marks))
                context.Add(new Score
                {
                    Submission = submission, Judge = judge, Criteria = criteria, IsLocked = isLocked,
                    ScoreValue = mark, SubmissionRevision = submission.Revision,
                    CreatedAt = submission.Round.SubmissionDeadline!.Value.AddHours(6)
                });
        }

        /// <summary>
        /// Submissions are in and one judge is done. The other has one draft and three teams
        /// left, so signing in as <c>demo.judge1</c> and finalizing visibly moves the ranking.
        /// </summary>
        private void AddJudgingEvent(
            Dictionary<string, Guid> tracks, ApplicationUser lecturer, ApplicationUser engineer)
        {
            var start = _today.AddDays(-4);
            var competition = new Event
            {
                EventId = JudgingEventId,
                EventName = "Health Tech Hackathon (sample)",
                Description = "Sample data. Projects are in and the judges are scoring them.",
                RegistrationStartDate = start.AddDays(-30),
                RegistrationEndDate = start.AddDays(-3),
                StartDate = start,
                EndDate = start.AddDays(30),
                Status = EventStatus.Ongoing,
                CreatedAt = start.AddDays(-35)
            };
            var qualifier = AddRound(competition, "Qualifier", 1, start.AddDays(3).AddHours(17));
            AddRound(competition, "Final", 2, start.AddDays(28).AddHours(17));
            AddPrizes(competition);
            competition.RegisteredJudges.AddRange([lecturer, engineer]);
            context.Add(competition);

            var web = AddCategory(competition, "Web Development", tracks);
            foreach (var judge in new[] { lecturer, engineer })
                context.Add(new JudgeAssignment { Round = qualifier, Category = web, Judge = judge });

            // The first two are level, so the earlier submission is ranked higher.
            (string Name, string Project, string[] Members, decimal[] Marks, int HoursEarly)[] plans =
            [
                ("Pulse Point", "Clinic queue tracker", ["Lưu Hải Yến", "Đoàn Minh Nhật", "Trần Gia Bảo"], [8, 8, 8], 20),
                ("Med Minders", "Medicine reminders", ["Nguyễn Thảo Vy", "Phùng Anh Dũng", "Lê Khánh An"], [8, 8, 8], 3),
                ("Calm Corner", "Student wellbeing journal", ["Võ Thành Đạt", "Hoàng Lan Chi", "Bạch Tuấn Kiệt"], [7, 6, 8], 9),
                ("Fit Folk", "Campus running groups", ["Đinh Ngọc Hân", "Tăng Quốc Huy", "Phạm Như Ý"], [6, 5, 7], 6)
            ];

            foreach (var plan in plans)
            {
                var team = AddTeam(plan.Name, web, plan.Members, start.AddDays(-8));
                team.Status = TeamStatus.Approved;
                team.CurrentRound = qualifier;
                var submission = AddSubmission(plan.Project, team, qualifier, plan.HoursEarly);
                AddScores(submission, engineer, plan.Marks, isLocked: true);
                if (plan.Name == "Fit Folk")
                    AddScores(submission, lecturer, [9, 9, 9], isLocked: false);
            }
        }

        private void AddOpenEvent(Dictionary<string, Guid> tracks)
        {
            var start = _today.AddDays(60);
            var competition = new Event
            {
                EventId = OpenEventId,
                EventName = "Green City Hackathon (sample)",
                Description = "Sample data. Registration is open for teams of three to five.",
                RegistrationStartDate = _today.AddDays(-7),
                RegistrationEndDate = start.AddDays(-7),
                StartDate = start,
                EndDate = start.AddDays(9),
                Status = EventStatus.Published,
                CreatedAt = _today.AddDays(-10)
            };
            var qualifier = AddRound(competition, "Qualifier", 1, start.AddDays(3).AddHours(17));
            AddRound(competition, "Final", 2, start.AddDays(8).AddHours(17));
            AddPrizes(competition);
            context.Add(competition);

            var web = AddCategory(competition, "Web Development", tracks);
            AddCategory(competition, "AI & Machine Learning", tracks);

            var approved = AddTeam("Solar Sprint", web, ["Huỳnh Nhật Quang", "Kiều Mỹ Duyên", "Tôn Thất Khải"], _today.AddDays(-4));
            approved.Status = TeamStatus.Approved;
            approved.CurrentRound = qualifier;
            AddTeam("Clean Rivers", web, ["Châu Gia Hân", "La Minh Triết", "Quách Tú Uyên"], _today.AddDays(-1));

            // People without a team, for the find-teammates page.
            AddMember("Trương Bích Ngọc", DeveloperRole.Frontend, "TypeScript,JavaScript");
            AddMember("Lương Thế Hiển", DeveloperRole.Backend, "C#,Java");
            AddMember("Hà Kiều Oanh", DeveloperRole.Fullstack, "Python,TypeScript");
            AddMember("Nghiêm Xuân Phúc An", DeveloperRole.Backend, "Go,Python");
        }

        private Round AddRound(Event competition, string name, int order, DateTime deadline)
        {
            var round = new Round
            {
                RoundName = name, RoundOrder = order, MaxTeamsAdvancing = 2, PassThreshold = 50,
                SubmissionDeadline = deadline, Event = competition,
                IsCompleted = competition.Status == EventStatus.Completed,
                CriteriaList = CriteriaPlans.Select(c => new Criteria
                {
                    CriteriaName = c.Name, Description = c.Description, Weight = c.Weight, MaxScore = 10, CriterionType = c.Type
                }).ToList()
            };
            competition.Rounds.Add(round);
            return round;
        }

        private void AddPrizes(Event competition)
        {
            context.Add(new Prize { Event = competition, Title = "First Prize", Amount = "10,000,000 VND", Rank = 1 });
            context.Add(new Prize { Event = competition, Title = "Second Prize", Amount = "5,000,000 VND", Rank = 2 });
        }

        private static Category AddCategory(Event competition, string name, Dictionary<string, Guid> tracks)
        {
            var category = new Category
            {
                CategoryName = name, Event = competition, TrackId = tracks.TryGetValue(name, out var id) ? id : null
            };
            competition.Categories.Add(category);
            return category;
        }

        private Team AddTeam(string name, Category category, string[] memberNames, DateTime createdAt)
        {
            var roles = Enum.GetValues<DeveloperRole>();
            var members = memberNames.Select((n, i) => AddMember(n, roles[i % roles.Length], "C#,TypeScript")).ToList();
            var team = new Team { TeamName = name, Category = category, Leader = members[0], CreatedAt = createdAt };
            context.Add(team);
            context.AddRange(members.Select((user, i) => new TeamMember
            {
                Team = team, User = user, Role = i == 0 ? "Leader" : "Member", JoinedAt = createdAt
            }));
            return team;
        }

        private ApplicationUser AddMember(string name, DeveloperRole role, string languages)
        {
            var number = ++_studentNumber;
            var user = AddUser($"demo.student{number}", name, "Member");
            user.StudentCode = $"DEMO{number:000}";
            user.StudentType = StudentType.External;
            user.SchoolName = number % 2 == 0 ? "Sample University" : "Example Institute";
            user.DeveloperRole = role;
            user.ProgrammingLanguages = languages;
            return user;
        }

        private ApplicationUser AddStaff(string role, string account, string name, JudgeType judgeType = JudgeType.Unspecified)
        {
            var user = AddUser(account, name, role);
            user.JudgeType = judgeType;
            return user;
        }

        private ApplicationUser AddUser(string account, string name, string role)
        {
            var email = $"{account}@example.com";
            var user = new ApplicationUser
            {
                Id = Guid.NewGuid(),
                FullName = name,
                UserName = email,
                NormalizedUserName = email.ToUpperInvariant(),
                Email = email,
                NormalizedEmail = email.ToUpperInvariant(),
                EmailConfirmed = true,
                IsApproved = true,
                LockoutEnabled = true,
                EmailNotificationsEnabled = false,
                SecurityStamp = Guid.NewGuid().ToString(),
                CreatedAt = _today.AddDays(-65)
            };
            if (_password != null)
                user.PasswordHash = hasher.HashPassword(user, _password);

            context.Add(user);
            context.Add(new IdentityUserRole<Guid> { UserId = user.Id, RoleId = _roles[role] });
            return user;
        }
    }
}
