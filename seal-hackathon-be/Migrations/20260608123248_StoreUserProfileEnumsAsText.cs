using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SEAL.NET.Migrations
{
    /// <inheritdoc />
    public partial class StoreUserProfileEnumsAsText : Migration
    {
        // Written against the SQL Server schema this project started with. When the
        // migrations were regenerated for PostgreSQL, InitialPostgres became the one
        // that creates the tables, but this one kept the earlier timestamp and so tried
        // to alter tables that did not exist yet. InitialPostgres now creates the
        // columns with their final types. The class stays because existing databases
        // list it in their history.

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
