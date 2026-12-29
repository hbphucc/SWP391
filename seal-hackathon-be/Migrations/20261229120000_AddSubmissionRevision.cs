using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SEAL.NET.Migrations
{
    /// <inheritdoc />
    public partial class AddSubmissionRevision : Migration
    {
        /// <remarks>
        /// Existing submissions start at revision 1. A draft mark saved after the project last
        /// changed was given for that project and stays valid. One saved before it keeps
        /// revision 0, so the judge has to give it again. Finalized marks stay as they are.
        ///
        /// IF NOT EXISTS for the reason given in SyncMentorAssignmentUniqueIndex.
        /// </remarks>
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
                ALTER TABLE ""Submissions"" ADD COLUMN IF NOT EXISTS ""Revision"" integer NOT NULL DEFAULT 1;
                ALTER TABLE ""Scores"" ADD COLUMN IF NOT EXISTS ""SubmissionRevision"" integer NOT NULL DEFAULT 0;

                UPDATE ""Scores"" sc SET ""SubmissionRevision"" = 1
                FROM ""Submissions"" s
                WHERE s.""SubmissionId"" = sc.""SubmissionId""
                  AND (sc.""IsLocked"" OR sc.""CreatedAt"" >= s.""SubmittedAt"");
            ");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
                ALTER TABLE ""Scores"" DROP COLUMN IF EXISTS ""SubmissionRevision"";
                ALTER TABLE ""Submissions"" DROP COLUMN IF EXISTS ""Revision"";
            ");
        }
    }
}
