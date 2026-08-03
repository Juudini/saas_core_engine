using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SaaS.CoreEngine.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddInvoiceNumberSequenceAndIssueDateIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateSequence(
                name: "invoice_number_seq");

            // Existing invoices were numbered COUNT(*)+1 as INV-nnnnnn. Starting
            // the sequence at 1 would re-issue numbers this tenant already has
            // and hit the unique index on the first create. Advance it past the
            // highest existing number instead (is_called=false makes nextval
            // return exactly this value, so an empty table still starts at 1).
            migrationBuilder.Sql("""
                SELECT setval(
                    'invoice_number_seq',
                    COALESCE((
                        SELECT MAX(NULLIF(regexp_replace("Number", '\D', '', 'g'), '')::bigint)
                        FROM invoices
                    ), 0) + 1,
                    false);
                """);

            migrationBuilder.CreateIndex(
                name: "IX_invoices_IssueDate",
                table: "invoices",
                column: "IssueDate");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_invoices_IssueDate",
                table: "invoices");

            migrationBuilder.DropSequence(
                name: "invoice_number_seq");
        }
    }
}
