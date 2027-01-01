using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SessyData.Model;

#nullable disable

namespace SessyData.Migrations
{
    /// <summary>
    /// Two supplier rules for the solar bonus: whether it is taken over market price + compensation
    /// (existing rows: yes, as before) and whether the compensation is only paid in daylight (no).
    /// Hand-written; the target model lives in ModelContextModelSnapshot.
    /// </summary>
    [DbContext(typeof(ModelContext))]
    [Migration("20270101120000_AddSupplierBonusRules")]
    public partial class AddSupplierBonusRules : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(name: "BonusIncludesCompensation", table: "SupplierTerms", type: "INTEGER", nullable: false, defaultValue: true);
            migrationBuilder.AddColumn<bool>(name: "ReturnCompensationDaylightOnly", table: "SupplierTerms", type: "INTEGER", nullable: false, defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER TABLE SupplierTerms DROP COLUMN ReturnCompensationDaylightOnly;");
            migrationBuilder.Sql("ALTER TABLE SupplierTerms DROP COLUMN BonusIncludesCompensation;");
        }
    }
}
