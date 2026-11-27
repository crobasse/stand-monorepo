using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JobSvc.Migrations
{
    /// <inheritdoc />
    public partial class AddJobPhotoOrderAndIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Order",
                table: "JobPhotos",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateIndex(
                name: "IX_Jobs_Status_UpdatedAt",
                table: "Jobs",
                columns: new[] { "Status", "UpdatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_JobPhotos_JobId_Order",
                table: "JobPhotos",
                columns: new[] { "JobId", "Order" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Jobs_Status_UpdatedAt",
                table: "Jobs");

            migrationBuilder.DropIndex(
                name: "IX_JobPhotos_JobId_Order",
                table: "JobPhotos");

            migrationBuilder.DropColumn(
                name: "Order",
                table: "JobPhotos");
        }
    }
}
