using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RecruitmentSaaS.Migrations
{
    /// <inheritdoc />
    public partial class IncreaseAiAgentConversationLimit : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_AiAgent_Limit",
                schema: "demorecruitment",
                table: "AiSalesAgents");

            migrationBuilder.AlterColumn<Guid>(
                name: "LeadId",
                schema: "demorecruitment",
                table: "AiLeadAssignments",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddCheckConstraint(
                name: "CK_AiAgent_Limit",
                schema: "demorecruitment",
                table: "AiSalesAgents",
                sql: "\"MaxActiveConversations\" BETWEEN 1 AND 10000");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_AiAgent_Limit",
                schema: "demorecruitment",
                table: "AiSalesAgents");

            migrationBuilder.AlterColumn<Guid>(
                name: "LeadId",
                schema: "demorecruitment",
                table: "AiLeadAssignments",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_AiAgent_Limit",
                schema: "demorecruitment",
                table: "AiSalesAgents",
                sql: "\"MaxActiveConversations\" BETWEEN 1 AND 1000");
        }
    }
}
