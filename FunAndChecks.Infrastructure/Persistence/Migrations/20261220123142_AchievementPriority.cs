using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FunAndChecks.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AchievementPriority : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_UserProfiles_AchievementAwards_ActiveAwardId",
                table: "UserProfiles");

            migrationBuilder.DropIndex(
                name: "IX_UserProfiles_ActiveAwardId",
                table: "UserProfiles");

            migrationBuilder.DropColumn(
                name: "ActiveAwardId",
                table: "UserProfiles");

            migrationBuilder.AddColumn<int>(
                name: "Priority",
                table: "AchievementDefinitions",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.Sql("""UPDATE "AchievementDefinitions" SET "Priority" = 1 WHERE "ActiveByDefault" = TRUE;""");

            migrationBuilder.DropColumn(
                name: "ActiveByDefault",
                table: "AchievementDefinitions");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ActiveAwardId",
                table: "UserProfiles",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "ActiveByDefault",
                table: "AchievementDefinitions",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.Sql("""UPDATE "AchievementDefinitions" SET "ActiveByDefault" = TRUE WHERE "Priority" > 0;""");

            migrationBuilder.DropColumn(
                name: "Priority",
                table: "AchievementDefinitions");

            migrationBuilder.CreateIndex(
                name: "IX_UserProfiles_ActiveAwardId",
                table: "UserProfiles",
                column: "ActiveAwardId");

            migrationBuilder.AddForeignKey(
                name: "FK_UserProfiles_AchievementAwards_ActiveAwardId",
                table: "UserProfiles",
                column: "ActiveAwardId",
                principalTable: "AchievementAwards",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }
    }
}
