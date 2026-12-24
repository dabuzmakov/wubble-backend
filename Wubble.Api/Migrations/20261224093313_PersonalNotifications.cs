using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Wubble.Api.Migrations
{
    /// <inheritdoc />
    public partial class PersonalNotifications : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_IncidentNotifications_IncidentId_IsRecovery",
                table: "IncidentNotifications");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "UsedAt",
                table: "MonitorInvitations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "CheckId",
                table: "IncidentNotifications",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.AddColumn<int>(
                name: "EventCount",
                table: "IncidentNotifications",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LastEventAt",
                table: "IncidentNotifications",
                type: "timestamp with time zone",
                nullable: false,
                defaultValue: new DateTimeOffset(new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)));

            migrationBuilder.AddColumn<Guid>(
                name: "RecipientId",
                table: "IncidentNotifications",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.AddColumn<bool>(
                name: "Telegram",
                table: "IncidentNotifications",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.Sql("""
                UPDATE "IncidentNotifications" n SET "RecipientId" = m."OwnerId", "CheckId" = i."CheckId",
                    "EventCount" = 1, "LastEventAt" = n."CreatedAt"
                FROM "Monitors" m, "Incidents" i
                WHERE m."Id" = n."MonitorId" AND i."Id" = n."IncidentId";
                """);

            migrationBuilder.CreateTable(
                name: "NotificationPreferences",
                columns: table => new
                {
                    MonitorId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    EmailEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    TelegramEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    OnFailure = table.Column<bool>(type: "boolean", nullable: false),
                    OnRecovery = table.Column<bool>(type: "boolean", nullable: false),
                    CheckIds = table.Column<Guid[]>(type: "uuid[]", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NotificationPreferences", x => new { x.MonitorId, x.UserId });
                    table.ForeignKey(
                        name: "FK_NotificationPreferences_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_NotificationPreferences_Monitors_MonitorId",
                        column: x => x.MonitorId,
                        principalTable: "Monitors",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "TelegramAccounts",
                columns: table => new
                {
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    ChatId = table.Column<long>(type: "bigint", nullable: true),
                    LinkHash = table.Column<string>(type: "text", nullable: true),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TelegramAccounts", x => x.UserId);
                    table.ForeignKey(
                        name: "FK_TelegramAccounts_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_IncidentNotifications_CheckId_RecipientId_Telegram",
                table: "IncidentNotifications",
                columns: new[] { "CheckId", "RecipientId", "Telegram" },
                filter: "\"SentAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_NotificationPreferences_UserId",
                table: "NotificationPreferences",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_TelegramAccounts_ChatId",
                table: "TelegramAccounts",
                column: "ChatId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TelegramAccounts_LinkHash",
                table: "TelegramAccounts",
                column: "LinkHash",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The previous queue only supported email to the monitor owner.
            migrationBuilder.Sql("""
                DELETE FROM "IncidentNotifications" n USING "Monitors" m
                WHERE n."MonitorId" = m."Id" AND (n."Telegram" OR n."RecipientId" <> m."OwnerId");
                """);
            migrationBuilder.DropTable(
                name: "NotificationPreferences");

            migrationBuilder.DropTable(
                name: "TelegramAccounts");

            migrationBuilder.DropIndex(
                name: "IX_IncidentNotifications_CheckId_RecipientId_Telegram",
                table: "IncidentNotifications");

            migrationBuilder.DropColumn(
                name: "UsedAt",
                table: "MonitorInvitations");

            migrationBuilder.DropColumn(
                name: "CheckId",
                table: "IncidentNotifications");

            migrationBuilder.DropColumn(
                name: "EventCount",
                table: "IncidentNotifications");

            migrationBuilder.DropColumn(
                name: "LastEventAt",
                table: "IncidentNotifications");

            migrationBuilder.DropColumn(
                name: "RecipientId",
                table: "IncidentNotifications");

            migrationBuilder.DropColumn(
                name: "Telegram",
                table: "IncidentNotifications");

            migrationBuilder.CreateIndex(
                name: "IX_IncidentNotifications_IncidentId_IsRecovery",
                table: "IncidentNotifications",
                columns: new[] { "IncidentId", "IsRecovery" },
                unique: true);
        }
    }
}
