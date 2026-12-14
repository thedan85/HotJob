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
            // Status 6 (Revoked) did not exist before this migration's enum: map those rows
            // back to Paid (1) so the rolled-back model can still interpret every row.
            migrationBuilder.Sql("UPDATE `Payments` SET `Status` = 1 WHERE `Status` = 6;");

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
