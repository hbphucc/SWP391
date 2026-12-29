namespace SEAL.NET.Services.Common
{
    /// <summary>
    /// Every request that a result depends on holds the event's row, for use with
    /// <see cref="LockedTransaction"/>. Work inside the event (a submission, a score, a team
    /// change) shares it, so teams and judges do not hold each other up. Changing the event
    /// or its rounds takes it alone: it waits for work in progress, and whatever arrives
    /// later sees the new state.
    /// <para>
    /// The event always comes first and the team or submission second, in separate
    /// statements. Another order could leave two requests waiting for each other.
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
