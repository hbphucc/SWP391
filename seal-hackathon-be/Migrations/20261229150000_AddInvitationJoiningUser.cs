using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SEAL.NET.Migrations
{
    /// <inheritdoc />
    public partial class AddInvitationJoiningUser : Migration
    {
        /// <remarks>
        /// Until now a join request was recognised by going to the leader of the team, which
        /// stopped working once the leader changed. Its text has always been the same, but a
        /// leader could type that text too. So for an open row with that text, the team has to
        /// confirm it: an invitation was sent by someone who was in the team at that moment, a
        /// request went to someone who is. If neither is true, the row is cancelled and can be
        /// sent again. Answered rows are only shown as history, so their text decides.
        ///
        /// Open rows for someone who is already in the team are cancelled as well. They would
        /// let that person back in after being removed.
        ///
        /// The new index allows one open row per team and person. Where someone was invited and
        /// had also asked to join, the invitation stays open, because they can accept it themselves.
        ///
        /// IF NOT EXISTS for the reason given in SyncMentorAssignmentUniqueIndex.
        /// </remarks>
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
                ALTER TABLE ""TeamInvitations"" ADD COLUMN IF NOT EXISTS ""JoiningUserId"" uuid;

                UPDATE ""TeamInvitations"" SET ""JoiningUserId"" =
                    CASE WHEN ""Message"" = 'Request to join your team.' THEN ""InviterUserId"" ELSE ""InviteeUserId"" END
                WHERE ""JoiningUserId"" IS NULL;

                UPDATE ""TeamInvitations"" i SET ""JoiningUserId"" = i.""InviteeUserId""
                FROM ""TeamMembers"" m
                WHERE m.""TeamId"" = i.""TeamId"" AND i.""Status"" = 0
                  AND m.""UserId"" = i.""InviterUserId"" AND m.""JoinedAt"" <= i.""CreatedAt"";

                UPDATE ""TeamInvitations"" i SET ""Status"" = 3, ""RespondedAt"" = now() AT TIME ZONE 'utc'
                WHERE i.""Status"" = 0 AND (
                    EXISTS (SELECT 1 FROM ""TeamMembers"" m
                            WHERE m.""TeamId"" = i.""TeamId"" AND m.""UserId"" = i.""JoiningUserId"")
                    OR i.""JoiningUserId"" = i.""InviterUserId"" AND NOT EXISTS (
                        SELECT 1 FROM ""TeamMembers"" m
                        WHERE m.""TeamId"" = i.""TeamId"" AND m.""UserId"" = i.""InviteeUserId""));

                ALTER TABLE ""TeamInvitations"" ALTER COLUMN ""JoiningUserId"" SET NOT NULL;

                UPDATE ""TeamInvitations"" i SET ""Status"" = 3, ""RespondedAt"" = now() AT TIME ZONE 'utc'
                FROM (
                    SELECT ""Id"", row_number() OVER (
                        PARTITION BY ""TeamId"", ""JoiningUserId""
                        ORDER BY ""JoiningUserId"" = ""InviterUserId"", ""CreatedAt"", ""Id"") AS place
                    FROM ""TeamInvitations"" WHERE ""Status"" = 0
                ) open_rows
                WHERE open_rows.""Id"" = i.""Id"" AND open_rows.place > 1;

                DROP INDEX IF EXISTS ""IX_TeamInvitations_TeamId_InviteeUserId"";
                CREATE UNIQUE INDEX IF NOT EXISTS ""IX_TeamInvitations_TeamId_JoiningUserId""
                    ON ""TeamInvitations"" (""TeamId"", ""JoiningUserId"") WHERE ""Status"" = 0;
            ");
        }

        /// <remarks>The old index allows one open join request per team, so only the first stays open.</remarks>
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
                UPDATE ""TeamInvitations"" i SET ""Status"" = 3, ""RespondedAt"" = now() AT TIME ZONE 'utc'
                FROM (
                    SELECT ""Id"", row_number() OVER (
                        PARTITION BY ""TeamId"", ""InviteeUserId"" ORDER BY ""CreatedAt"", ""Id"") AS place
                    FROM ""TeamInvitations"" WHERE ""Status"" = 0
                ) open_rows
                WHERE open_rows.""Id"" = i.""Id"" AND open_rows.place > 1;

                DROP INDEX IF EXISTS ""IX_TeamInvitations_TeamId_JoiningUserId"";
                CREATE UNIQUE INDEX IF NOT EXISTS ""IX_TeamInvitations_TeamId_InviteeUserId""
                    ON ""TeamInvitations"" (""TeamId"", ""InviteeUserId"") WHERE ""Status"" = 0;
                ALTER TABLE ""TeamInvitations"" DROP COLUMN IF EXISTS ""JoiningUserId"";
            ");
        }
    }
}
