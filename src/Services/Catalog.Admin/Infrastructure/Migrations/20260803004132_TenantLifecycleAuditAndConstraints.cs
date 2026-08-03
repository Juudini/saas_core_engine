using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Catalog.Admin.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class TenantLifecycleAuditAndConstraints : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_tenant_events_tenants_TenantId",
                table: "tenant_events");

            migrationBuilder.DropForeignKey(
                name: "FK_tenant_migration_history_tenants_TenantId",
                table: "tenant_migration_history");

            migrationBuilder.DropIndex(
                name: "IX_tenants_DbName",
                table: "tenants");

            migrationBuilder.DropIndex(
                name: "IX_tenant_migration_history_TenantId",
                table: "tenant_migration_history");

            migrationBuilder.DropIndex(
                name: "IX_tenant_events_TenantId",
                table: "tenant_events");

            migrationBuilder.AlterColumn<string>(
                name: "MigrationId",
                table: "tenant_migration_history",
                type: "text",
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(256)",
                oldMaxLength: 256);

            migrationBuilder.CreateIndex(
                name: "IX_tenants_DbHost_DbPort_DbName",
                table: "tenants",
                columns: new[] { "DbHost", "DbPort", "DbName" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_tenant_migration_history_TenantId_AppliedAt",
                table: "tenant_migration_history",
                columns: new[] { "TenantId", "AppliedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_tenant_events_TenantId_OccurredAt",
                table: "tenant_events",
                columns: new[] { "TenantId", "OccurredAt" });

            migrationBuilder.AddForeignKey(
                name: "FK_tenant_events_tenants_TenantId",
                table: "tenant_events",
                column: "TenantId",
                principalTable: "tenants",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_tenant_migration_history_tenants_TenantId",
                table: "tenant_migration_history",
                column: "TenantId",
                principalTable: "tenants",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_tenant_events_tenants_TenantId",
                table: "tenant_events");

            migrationBuilder.DropForeignKey(
                name: "FK_tenant_migration_history_tenants_TenantId",
                table: "tenant_migration_history");

            migrationBuilder.DropIndex(
                name: "IX_tenants_DbHost_DbPort_DbName",
                table: "tenants");

            migrationBuilder.DropIndex(
                name: "IX_tenant_migration_history_TenantId_AppliedAt",
                table: "tenant_migration_history");

            migrationBuilder.DropIndex(
                name: "IX_tenant_events_TenantId_OccurredAt",
                table: "tenant_events");

            migrationBuilder.AlterColumn<string>(
                name: "MigrationId",
                table: "tenant_migration_history",
                type: "character varying(256)",
                maxLength: 256,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "text");

            migrationBuilder.CreateIndex(
                name: "IX_tenants_DbName",
                table: "tenants",
                column: "DbName",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_tenant_migration_history_TenantId",
                table: "tenant_migration_history",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_tenant_events_TenantId",
                table: "tenant_events",
                column: "TenantId");

            migrationBuilder.AddForeignKey(
                name: "FK_tenant_events_tenants_TenantId",
                table: "tenant_events",
                column: "TenantId",
                principalTable: "tenants",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_tenant_migration_history_tenants_TenantId",
                table: "tenant_migration_history",
                column: "TenantId",
                principalTable: "tenants",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }
    }
}
