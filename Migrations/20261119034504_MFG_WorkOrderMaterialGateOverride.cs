using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SmartFactory.MES.Migrations
{
    /// <inheritdoc />
    public partial class MFG_WorkOrderMaterialGateOverride : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "MaterialGateOverrideAt",
                table: "WorkOrders",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MaterialGateOverrideBy",
                table: "WorkOrders",
                type: "character varying(450)",
                maxLength: 450,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MaterialGateOverrideReason",
                table: "WorkOrders",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MaterialGateOverrideAt",
                table: "WorkOrders");

            migrationBuilder.DropColumn(
                name: "MaterialGateOverrideBy",
                table: "WorkOrders");

            migrationBuilder.DropColumn(
                name: "MaterialGateOverrideReason",
                table: "WorkOrders");
        }
    }
}
