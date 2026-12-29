using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SEAL.NET.Migrations
{
    /// <inheritdoc />
    public partial class DropPlainPassword : Migration
    {
        /// <remarks>
        /// RemovePlainPassword stopped using the column but left it in place. Without CASCADE,
        /// so if something in the database still reads it, the start fails instead of removing that too.
        /// </remarks>
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"ALTER TABLE ""Users"" DROP COLUMN IF EXISTS ""PlainPassword"";");
        }

        /// <remarks>The column comes back empty.</remarks>
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"ALTER TABLE ""Users"" ADD COLUMN IF NOT EXISTS ""PlainPassword"" character varying(100);");
        }
    }
}
