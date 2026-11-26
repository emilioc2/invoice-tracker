using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InvoiceTracker.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class EnableLockoutForExistingIdentities : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Data only: lockout applies to identities that existed before the feature too.
            migrationBuilder.Sql("""UPDATE "AspNetUsers" SET "LockoutEnabled" = TRUE WHERE "LockoutEnabled" IS NOT TRUE;""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Nothing to undo: the previous per-identity values are not recorded.
        }
    }
}
