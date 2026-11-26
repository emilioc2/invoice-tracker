using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InvoiceTracker.Infrastructure.Migrations
{
    /// <summary>
    /// Records the Invoice concurrency token in the model snapshot. Deliberately no schema
    /// operations: the token is PostgreSQL's xmin system column, which every table already has.
    /// </summary>
    public partial class AddInvoiceConcurrencyToken : Migration
    {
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
