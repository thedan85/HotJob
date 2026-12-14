using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace hotjob.Migrations
{
    /// <inheritdoc />
    public partial class AddPaymentQuotaSnapshotAndManualGrantKey : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "JobQuotaSnapshot",
                table: "Payments",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ManualGrantIdempotencyKey",
                table: "Payments",
                type: "varchar(128)",
                maxLength: 128,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateIndex(
                name: "IX_Payments_ManualGrantIdempotencyKey",
                table: "Payments",
                column: "ManualGrantIdempotencyKey",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Payments_ManualGrantIdempotencyKey",
                table: "Payments");

            migrationBuilder.DropColumn(
                name: "JobQuotaSnapshot",
                table: "Payments");

            migrationBuilder.DropColumn(
                name: "ManualGrantIdempotencyKey",
                table: "Payments");
        }
    }
}
