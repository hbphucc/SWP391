using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SEAL.NET.Migrations
{
    /// <inheritdoc />
    public partial class AddSubmissionAndRoundUniqueIndexes : Migration
    {
        /// <remarks>
        /// The form could once be sent twice at the same moment, which left a team with two
        /// submissions. An older copy that nobody has scored is removed. Anything else that is
        /// double stops the migration, and with it the start of the new version: only a person
        /// can say which score or which round order is the right one. PostgreSQL names the
        /// rows, and nothing has changed at that point.
        ///
        /// IF EXISTS / IF NOT EXISTS for the reason given in SyncMentorAssignmentUniqueIndex.
        /// </remarks>
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
                DELETE FROM ""Submissions"" old
                WHERE NOT EXISTS (SELECT 1 FROM ""Scores"" sc WHERE sc.""SubmissionId"" = old.""SubmissionId"")
                  AND EXISTS (
                      SELECT 1 FROM ""Submissions"" newer
                      WHERE newer.""TeamId"" = old.""TeamId"" AND newer.""RoundId"" = old.""RoundId""
                        AND (newer.""SubmittedAt"", newer.""SubmissionId"") > (old.""SubmittedAt"", old.""SubmissionId""));

                CREATE UNIQUE INDEX IF NOT EXISTS ""IX_Submissions_TeamId_RoundId"" ON ""Submissions"" (""TeamId"", ""RoundId"");
                CREATE UNIQUE INDEX IF NOT EXISTS ""IX_Rounds_EventId_RoundOrder"" ON ""Rounds"" (""EventId"", ""RoundOrder"");

                DROP INDEX IF EXISTS ""IX_Submissions_TeamId"";
                DROP INDEX IF EXISTS ""IX_Rounds_EventId"";
            ");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
                CREATE INDEX IF NOT EXISTS ""IX_Submissions_TeamId"" ON ""Submissions"" (""TeamId"");
                CREATE INDEX IF NOT EXISTS ""IX_Rounds_EventId"" ON ""Rounds"" (""EventId"");

                DROP INDEX IF EXISTS ""IX_Submissions_TeamId_RoundId"";
                DROP INDEX IF EXISTS ""IX_Rounds_EventId_RoundOrder"";
            ");
        }
    }
}
