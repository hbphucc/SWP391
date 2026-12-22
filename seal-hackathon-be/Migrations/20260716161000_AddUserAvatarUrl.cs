using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SEAL.NET.Data;

#nullable disable

namespace SEAL.NET.Migrations
{
    [DbContext(typeof(ApplicationDbContext))]
    [Migration("20260716161000_AddUserAvatarUrl")]
    public partial class AddUserAvatarUrl : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Databases from before EF could discover this migration already have the
            // column, added by hand or at startup.
            migrationBuilder.Sql("""
                ALTER TABLE "Users" ADD COLUMN IF NOT EXISTS "AvatarUrl" character varying(500);
                """);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AvatarUrl",
                table: "Users");
        }
    }
}
