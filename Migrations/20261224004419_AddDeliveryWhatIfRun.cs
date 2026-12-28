using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace SmartFactory.MES.Migrations
{
    /// <inheritdoc />
    public partial class AddDeliveryWhatIfRun : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "DeliveryWhatIfRuns",
                columns: table => new
                {
                    RunId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    PlantId = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    BatchId = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    DueBy = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Rule = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    FreezeHours = table.Column<decimal>(type: "numeric(18,4)", nullable: true),
                    DataAsOf = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    WindowFrom = table.Column<DateOnly>(type: "date", nullable: false),
                    WindowTo = table.Column<DateOnly>(type: "date", nullable: false),
                    CalendarFingerprint = table.Column<long>(type: "bigint", nullable: false),
                    BaselineCompletion = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    BaselineMeetsDue = table.Column<bool>(type: "boolean", nullable: false),
                    BestCompletion = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    AnyPlanMeetsDue = table.Column<bool>(type: "boolean", nullable: false),
                    PlanCount = table.Column<int>(type: "integer", nullable: false),
                    Evaluations = table.Column<int>(type: "integer", nullable: false),
                    Exhaustive = table.Column<bool>(type: "boolean", nullable: false),
                    ElapsedMs = table.Column<int>(type: "integer", nullable: false),
                    OptionsJson = table.Column<string>(type: "text", nullable: false),
                    ResultJson = table.Column<string>(type: "text", nullable: false),
                    RunBy = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DeliveryWhatIfRuns", x => x.RunId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DeliveryWhatIfRuns_PlantId_CreatedAt",
                table: "DeliveryWhatIfRuns",
                columns: new[] { "PlantId", "CreatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DeliveryWhatIfRuns");
        }
    }
}
