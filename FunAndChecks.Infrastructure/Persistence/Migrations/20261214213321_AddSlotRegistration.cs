using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace FunAndChecks.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSlotRegistration : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SlotPools",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Description = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    SubjectId = table.Column<int>(type: "integer", nullable: false),
                    IsRegistrationOpen = table.Column<bool>(type: "boolean", nullable: false),
                    RegistrationOpensAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RegistrationClosesAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    MinPoints = table.Column<double>(type: "double precision", nullable: true),
                    CooldownMinutes = table.Column<int>(type: "integer", nullable: true),
                    RepeatPolicy = table.Column<int>(type: "integer", nullable: false),
                    MaxAttempts = table.Column<int>(type: "integer", nullable: true),
                    ChangeFreezeMinutes = table.Column<int>(type: "integer", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ArchivedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SlotPools", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SlotPools_Subjects_SubjectId",
                        column: x => x.SubjectId,
                        principalTable: "Subjects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "SlotPoolMembers",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    SlotPoolId = table.Column<int>(type: "integer", nullable: false),
                    StudentId = table.Column<Guid>(type: "uuid", nullable: false),
                    AddedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    AddedByAdminId = table.Column<Guid>(type: "uuid", nullable: true),
                    CustomUnlockAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    BypassConditions = table.Column<bool>(type: "boolean", nullable: false),
                    Note = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SlotPoolMembers", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SlotPoolMembers_Admins_AddedByAdminId",
                        column: x => x.AddedByAdminId,
                        principalTable: "Admins",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_SlotPoolMembers_SlotPools_SlotPoolId",
                        column: x => x.SlotPoolId,
                        principalTable: "SlotPools",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_SlotPoolMembers_Students_StudentId",
                        column: x => x.StudentId,
                        principalTable: "Students",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "SlotPoolRequiredTasks",
                columns: table => new
                {
                    SlotPoolId = table.Column<int>(type: "integer", nullable: false),
                    TaskId = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SlotPoolRequiredTasks", x => new { x.SlotPoolId, x.TaskId });
                    table.ForeignKey(
                        name: "FK_SlotPoolRequiredTasks_SlotPools_SlotPoolId",
                        column: x => x.SlotPoolId,
                        principalTable: "SlotPools",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_SlotPoolRequiredTasks_Tasks_TaskId",
                        column: x => x.TaskId,
                        principalTable: "Tasks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "SlotSessions",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    SlotPoolId = table.Column<int>(type: "integer", nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Location = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    StartsAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    EndsAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    SlotDurationMinutes = table.Column<int>(type: "integer", nullable: false),
                    BreakMinutes = table.Column<int>(type: "integer", nullable: false),
                    DefaultCapacity = table.Column<int>(type: "integer", nullable: false),
                    ArchivedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SlotSessions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SlotSessions_SlotPools_SlotPoolId",
                        column: x => x.SlotPoolId,
                        principalTable: "SlotPools",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "TimeSlots",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    SlotSessionId = table.Column<int>(type: "integer", nullable: false),
                    StartsAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    EndsAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Capacity = table.Column<int>(type: "integer", nullable: false),
                    IsBlocked = table.Column<bool>(type: "boolean", nullable: false),
                    Label = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TimeSlots", x => x.Id);
                    table.ForeignKey(
                        name: "FK_TimeSlots_SlotSessions_SlotSessionId",
                        column: x => x.SlotSessionId,
                        principalTable: "SlotSessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "SlotBookings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    SlotPoolId = table.Column<int>(type: "integer", nullable: false),
                    TimeSlotId = table.Column<int>(type: "integer", nullable: false),
                    StudentId = table.Column<Guid>(type: "uuid", nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    BookedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CalledAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    FinishedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CurrentAdminId = table.Column<Guid>(type: "uuid", nullable: true),
                    FinishedByAdminId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SlotBookings", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SlotBookings_Admins_CurrentAdminId",
                        column: x => x.CurrentAdminId,
                        principalTable: "Admins",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_SlotBookings_Admins_FinishedByAdminId",
                        column: x => x.FinishedByAdminId,
                        principalTable: "Admins",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_SlotBookings_SlotPools_SlotPoolId",
                        column: x => x.SlotPoolId,
                        principalTable: "SlotPools",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_SlotBookings_Students_StudentId",
                        column: x => x.StudentId,
                        principalTable: "Students",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_SlotBookings_TimeSlots_TimeSlotId",
                        column: x => x.TimeSlotId,
                        principalTable: "TimeSlots",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SlotBookings_CurrentAdminId",
                table: "SlotBookings",
                column: "CurrentAdminId");

            migrationBuilder.CreateIndex(
                name: "IX_SlotBookings_FinishedByAdminId",
                table: "SlotBookings",
                column: "FinishedByAdminId");

            migrationBuilder.CreateIndex(
                name: "IX_SlotBookings_SlotPoolId_StudentId_Status",
                table: "SlotBookings",
                columns: new[] { "SlotPoolId", "StudentId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_SlotBookings_StudentId",
                table: "SlotBookings",
                column: "StudentId");

            migrationBuilder.CreateIndex(
                name: "IX_SlotBookings_TimeSlotId_Status",
                table: "SlotBookings",
                columns: new[] { "TimeSlotId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_SlotPoolMembers_AddedByAdminId",
                table: "SlotPoolMembers",
                column: "AddedByAdminId");

            migrationBuilder.CreateIndex(
                name: "IX_SlotPoolMembers_SlotPoolId_StudentId",
                table: "SlotPoolMembers",
                columns: new[] { "SlotPoolId", "StudentId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SlotPoolMembers_StudentId",
                table: "SlotPoolMembers",
                column: "StudentId");

            migrationBuilder.CreateIndex(
                name: "IX_SlotPoolRequiredTasks_TaskId",
                table: "SlotPoolRequiredTasks",
                column: "TaskId");

            migrationBuilder.CreateIndex(
                name: "IX_SlotPools_SubjectId",
                table: "SlotPools",
                column: "SubjectId");

            migrationBuilder.CreateIndex(
                name: "IX_SlotSessions_SlotPoolId_StartsAtUtc",
                table: "SlotSessions",
                columns: new[] { "SlotPoolId", "StartsAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_TimeSlots_SlotSessionId_StartsAtUtc",
                table: "TimeSlots",
                columns: new[] { "SlotSessionId", "StartsAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SlotBookings");

            migrationBuilder.DropTable(
                name: "SlotPoolMembers");

            migrationBuilder.DropTable(
                name: "SlotPoolRequiredTasks");

            migrationBuilder.DropTable(
                name: "TimeSlots");

            migrationBuilder.DropTable(
                name: "SlotSessions");

            migrationBuilder.DropTable(
                name: "SlotPools");
        }
    }
}
