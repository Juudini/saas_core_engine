using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SaaS.CoreEngine.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddInvoiceCreatedAtIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_invoices_CreatedAt",
                table: "invoices",
                column: "CreatedAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_invoices_CreatedAt",
                table: "invoices");
        }
    }
}
