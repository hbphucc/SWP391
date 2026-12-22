using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SEAL.NET.Data;

#nullable disable

namespace SEAL.NET.Migrations
{
    [DbContext(typeof(ApplicationDbContext))]
    [Migration("20260805145000_AddRoundIsCompleted")]
    public partial class AddRoundIsCompleted : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Databases from before EF could discover this migration already have the
            // column, added by hand or at startup.
            migrationBuilder.Sql("""
                ALTER TABLE "Rounds" ADD COLUMN IF NOT EXISTS "IsCompleted" boolean NOT NULL DEFAULT false;
                """);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "IsCompleted",
                table: "Rounds");
        }
    }
}
