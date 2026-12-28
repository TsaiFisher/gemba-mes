using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace SmartFactory.MES.Migrations
{
    /// <inheritdoc />
    public partial class RPT_InferenceUsage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "InferenceUsageDailies",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Day = table.Column<DateOnly>(type: "date", nullable: false),
                    PlantId = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: true),
                    Feature = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Stage = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Host = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Model = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    Outcome = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Calls = table.Column<int>(type: "integer", nullable: false),
                    Questions = table.Column<int>(type: "integer", nullable: false),
                    IncompleteCalls = table.Column<int>(type: "integer", nullable: false),
                    WaitMs = table.Column<long>(type: "bigint", nullable: false),
                    SlotMs = table.Column<long>(type: "bigint", nullable: false),
                    LoadMs = table.Column<long>(type: "bigint", nullable: false),
                    InferenceMs = table.Column<long>(type: "bigint", nullable: false),
                    ServerTotalMs = table.Column<long>(type: "bigint", nullable: false),
                    PromptTokens = table.Column<long>(type: "bigint", nullable: false),
                    EvalTokens = table.Column<long>(type: "bigint", nullable: false),
                    InputCount = table.Column<long>(type: "bigint", nullable: false),
                    AggregatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_InferenceUsageDailies", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "InferenceUsageRecords",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    PlantId = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: true),
                    UserId = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: true),
                    Feature = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Stage = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    CorrelationKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Lane = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    Host = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Model = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    Outcome = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ErrorCategory = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: true),
                    WaitMs = table.Column<int>(type: "integer", nullable: true),
                    SlotMs = table.Column<int>(type: "integer", nullable: true),
                    LoadMs = table.Column<int>(type: "integer", nullable: true),
                    PromptEvalMs = table.Column<int>(type: "integer", nullable: true),
                    EvalMs = table.Column<int>(type: "integer", nullable: true),
                    ServerTotalMs = table.Column<int>(type: "integer", nullable: true),
                    PromptTokens = table.Column<int>(type: "integer", nullable: true),
                    EvalTokens = table.Column<int>(type: "integer", nullable: true),
                    InputCount = table.Column<int>(type: "integer", nullable: true),
                    Incomplete = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_InferenceUsageRecords", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_InferenceUsageDailies_Day",
                table: "InferenceUsageDailies",
                column: "Day");

            migrationBuilder.CreateIndex(
                name: "IX_InferenceUsageRecords_StartedAt",
                table: "InferenceUsageRecords",
                column: "StartedAt");

            migrationBuilder.CreateIndex(
                name: "IX_InferenceUsageRecords_UserId_StartedAt",
                table: "InferenceUsageRecords",
                columns: new[] { "UserId", "StartedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "InferenceUsageDailies");

            migrationBuilder.DropTable(
                name: "InferenceUsageRecords");
        }
    }
}
