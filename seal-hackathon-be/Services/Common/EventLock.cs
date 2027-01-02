namespace SEAL.NET.Services.Common
{
    /// <summary>
    /// Every request that a result depends on holds the event's row, for use with
    /// <see cref="LockedTransaction"/>. Work inside the event (a submission, a score, a team
    /// change) shares it, so teams and judges do not hold each other up. Changing the event
    /// or its rounds takes it alone: it waits for work in progress, and whatever arrives
    /// later sees the new state.
    /// <para>
    /// The event always comes first, then the team or submission, then the track, then a
    /// person, in separate statements. Another order could leave two requests waiting for each other.
    /// </para>
    /// </summary>
    public static class EventLock
    {
        public static FormattableString ToChangeEvent(Guid eventId) =>
            $"""SELECT 1 FROM "Events" WHERE "EventId" = {eventId} FOR NO KEY UPDATE""";

        public static FormattableString ToChangeRound(Guid roundId) =>
            $"""
            SELECT 1 FROM "Events" e JOIN "Rounds" r ON r."EventId" = e."EventId"
            WHERE r."RoundId" = {roundId} FOR NO KEY UPDATE OF e
            """;

        /// <summary>
        /// Who judges or mentors in a round is changed like the round itself. There may be no
        /// assignment yet to lock, and scores being saved depend on who is assigned.
        /// </summary>
        public static FormattableString ToChangeJudgeAssignment(Guid assignmentId) =>
            $"""
            SELECT 1 FROM "Events" e
            JOIN "Rounds" r ON r."EventId" = e."EventId"
            JOIN "JudgeAssignments" a ON a."RoundId" = r."RoundId"
            WHERE a."AssignmentId" = {assignmentId} FOR NO KEY UPDATE OF e
            """;

        /// <summary>See <see cref="ToChangeJudgeAssignment"/>.</summary>
        public static FormattableString ToChangeRoundStaff(Guid roundStaffId) =>
            $"""
            SELECT 1 FROM "Events" e
            JOIN "Rounds" r ON r."EventId" = e."EventId"
            JOIN "RoundStaffAssignments" a ON a."RoundId" = r."RoundId"
            WHERE a."Id" = {roundStaffId} FOR NO KEY UPDATE OF e
            """;

        /// <summary>Two changes to one team, such as a member leaving and an approval, take turns.</summary>
        public static FormattableString ToChangeTeam(Guid teamId) =>
            $"""
            SELECT 1 FROM "Events" e
            JOIN "Categories" c ON c."EventId" = e."EventId"
            JOIN "Teams" t ON t."CategoryId" = c."CategoryId"
            WHERE t."TeamId" = {teamId} FOR SHARE OF e;
            SELECT 1 FROM "Teams" WHERE "TeamId" = {teamId} FOR NO KEY UPDATE;
            """;

        /// <summary>
        /// The track too, so that two new teams cannot take the same name in different case.
        /// The leader and the people invited come after it, see <see cref="People"/>.
        /// </summary>
        public static FormattableString ToCreateTeam(Guid categoryId) =>
            $"""
            SELECT 1 FROM "Events" e JOIN "Categories" c ON c."EventId" = e."EventId"
            WHERE c."CategoryId" = {categoryId} FOR SHARE OF e;
            SELECT 1 FROM "Categories" WHERE "CategoryId" = {categoryId} FOR NO KEY UPDATE;
            """;

        /// <summary>
        /// Holds the team, so accepting, declining and cancelling an invitation take turns, and
        /// the person it is about, see <see cref="People"/>.
        /// </summary>
        public static FormattableString ToAnswerInvitation(Guid invitationId) =>
            $"""
            SELECT 1 FROM "Events" e
            JOIN "Categories" c ON c."EventId" = e."EventId"
            JOIN "Teams" t ON t."CategoryId" = c."CategoryId"
            JOIN "TeamInvitations" i ON i."TeamId" = t."TeamId"
            WHERE i."Id" = {invitationId} FOR SHARE OF e;
            SELECT 1 FROM "Teams" t JOIN "TeamInvitations" i ON i."TeamId" = t."TeamId"
            WHERE i."Id" = {invitationId} FOR NO KEY UPDATE OF t;
            SELECT 1 FROM "Users" u JOIN "TeamInvitations" i ON i."JoiningUserId" = u."Id"
            WHERE i."Id" = {invitationId} FOR NO KEY UPDATE OF u;
            """;

        /// <summary>
        /// Taken after the team, before giving it another name. A new team holds the track
        /// too, so two names that differ only in case are never both free.
        /// </summary>
        public static FormattableString Track(Guid categoryId) =>
            $"""SELECT 1 FROM "Categories" WHERE "CategoryId" = {categoryId} FOR NO KEY UPDATE""";

        /// <summary>
        /// Taken last, by whatever puts someone in a team or writes an invitation or request
        /// about them, before checking that they are in no other team of the event. The teams
        /// involved are different rows, but the person is one. Several people are always locked
        /// in the same order, so take them in one call. Disbanding a team does without, because
        /// it only closes what is open.
        /// </summary>
        public static FormattableString People(params Guid[] userIds) =>
            $"""SELECT 1 FROM "Users" WHERE "Id" = ANY({userIds}) ORDER BY "Id" FOR NO KEY UPDATE""";

        /// <summary>
        /// Holds the submission, so its links cannot change while a judge finalizes, and a
        /// judge with the form open twice saves one after the other.
        /// </summary>
        public static FormattableString ToScore(Guid submissionId) =>
            $"""
            SELECT 1 FROM "Events" e
            JOIN "Rounds" r ON r."EventId" = e."EventId"
            JOIN "Submissions" s ON s."RoundId" = r."RoundId"
            WHERE s."SubmissionId" = {submissionId} FOR SHARE OF e;
            SELECT 1 FROM "Submissions" WHERE "SubmissionId" = {submissionId} FOR NO KEY UPDATE;
            """;
    }
}
