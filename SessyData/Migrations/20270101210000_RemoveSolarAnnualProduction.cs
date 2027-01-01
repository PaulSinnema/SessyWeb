using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SessyData.Model;

#nullable disable

namespace SessyData.Migrations
{
    /// <summary>
    /// Removes the annual solar production setting: nothing reads it since the savings are measured.
    /// Hand-written; the target model lives in ModelContextModelSnapshot.
    /// </summary>
    [DbContext(typeof(ModelContext))]
    [Migration("20270101210000_RemoveSolarAnnualProduction")]
    public partial class RemoveSolarAnnualProduction : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER TABLE \"Settings\" DROP COLUMN \"SolarAnnualProductionKWh\";");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(name: "SolarAnnualProductionKWh", table: "Settings", type: "REAL", nullable: false, defaultValue: 0.0);
        }
    }
}
