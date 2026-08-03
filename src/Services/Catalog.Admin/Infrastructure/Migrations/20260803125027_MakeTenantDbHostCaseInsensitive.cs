using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Catalog.Admin.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class MakeTenantDbHostCaseInsensitive : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Canonicalize first, so stored values agree with what the write path
            // now persists.
            migrationBuilder.Sql("""
                UPDATE tenants
                SET "DbHost" = lower(btrim("DbHost"))
                WHERE "DbHost" <> lower(btrim("DbHost"));
                """);

            // Switching to citext rebuilds the (DbHost, DbPort, DbName) unique
            // index under case-insensitive comparison. If that rebuild FAILS with
            // a duplicate-key error, do not work around it: it means two tenant
            // rows differ only by host casing and therefore already point at the
            // same physical database - the cross-tenant condition this index
            // exists to forbid. Resolve those rows by hand before retrying.
            migrationBuilder.AlterColumn<string>(
                name: "DbHost",
                table: "tenants",
                type: "citext",
                maxLength: 256,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(256)",
                oldMaxLength: 256);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "DbHost",
                table: "tenants",
                type: "character varying(256)",
                maxLength: 256,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "citext",
                oldMaxLength: 256);
        }
    }
}
