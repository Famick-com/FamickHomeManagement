using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Famick.HomeManagement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddChoreDueTime : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<TimeOnly>(
                name: "due_time",
                table: "chores",
                type: "time without time zone",
                nullable: true);

            // The phone has stored a chore's time of day in its start date. Copy it into the new
            // column, read in the household's time zone. A zone Postgres doesn't know would make
            // AT TIME ZONE fail the whole migration, so those households are left as they are.
            // Postgres doesn't promise to test WHERE conditions in order, so the zone check is a
            // join that runs before the conversion rather than a condition beside it, and the CTE
            // is materialized so the outer filter can't be pushed in ahead of that join.
            migrationBuilder.Sql(
                """
                WITH local AS MATERIALIZED (
                    SELECT c.id, (c."StartDate" AT TIME ZONE z.name)::time AS start_time
                    FROM chores c
                    JOIN tenants t ON t.id = c.tenant_id
                    JOIN pg_timezone_names z ON z.name = t.time_zone_id
                    WHERE c."StartDate" IS NOT NULL
                      AND c.due_time IS NULL
                )
                UPDATE chores c
                SET due_time = local.start_time
                FROM local
                WHERE local.id = c.id
                  AND local.start_time <> TIME '00:00';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "due_time",
                table: "chores");
        }
    }
}
