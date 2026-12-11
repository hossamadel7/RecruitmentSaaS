using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using RecruitmentSaaS.Data;

#nullable disable

namespace RecruitmentSaaS.Migrations;

[DbContext(typeof(RecruitmentCrmContext))]
[Migration("20261211090000_AddWhatsAppContactBlock")]
public partial class AddWhatsAppContactBlock : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>(
            name: "BlockedAt",
            schema: "demorecruitment",
            table: "WhatsAppContacts",
            type: "timestamp(0) without time zone",
            precision: 0,
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "BlockedByUserId",
            schema: "demorecruitment",
            table: "WhatsAppContacts",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "IsBlocked",
            schema: "demorecruitment",
            table: "WhatsAppContacts",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.CreateIndex(
            name: "IX_demorecruitment_WA_Cnt_Blocked",
            schema: "demorecruitment",
            table: "WhatsAppContacts",
            column: "IsBlocked");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_demorecruitment_WA_Cnt_Blocked",
            schema: "demorecruitment",
            table: "WhatsAppContacts");

        migrationBuilder.DropColumn(name: "BlockedAt", schema: "demorecruitment", table: "WhatsAppContacts");
        migrationBuilder.DropColumn(name: "BlockedByUserId", schema: "demorecruitment", table: "WhatsAppContacts");
        migrationBuilder.DropColumn(name: "IsBlocked", schema: "demorecruitment", table: "WhatsAppContacts");
    }
}
