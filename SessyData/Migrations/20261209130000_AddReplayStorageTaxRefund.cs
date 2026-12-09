using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SessyData.Model;

#nullable disable

namespace SessyData.Migrations
{
    /// <summary>
    /// Adds the storage tax refund to the stored planner replays and drops the old replays: they lack
    /// the refund and gave the solar bonus to battery export, so a fresh replay runs on the next start.
    /// Hand-written; the target model lives in ModelContextModelSnapshot.
    /// </summary>
    [DbContext(typeof(ModelContext))]
    [Migration("20261209130000_AddReplayStorageTaxRefund")]
    public partial class AddReplayStorageTaxRefund : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(name: "StorageTaxRefundEur", table: "FinancialForecastReplays", type: "REAL", nullable: false, defaultValue: 0.0);
            migrationBuilder.Sql("DELETE FROM FinancialForecastReplays;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER TABLE FinancialForecastReplays DROP COLUMN StorageTaxRefundEur;");
        }
    }
}
