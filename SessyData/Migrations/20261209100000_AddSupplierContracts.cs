using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SessyData.Model;

#nullable disable

namespace SessyData.Migrations
{
    /// <summary>
    /// Moves the supplier terms out of Taxes into three tables: EnergySuppliers (the supplier),
    /// SupplierTerms (its terms per start date) and SupplierContracts (which supplier from which date).
    /// Zonneplan and Frank Energie are seeded with terms from the first Taxes date. Every old Taxes row
    /// becomes a contract on the same date: with the seeded supplier whose terms are equal, otherwise
    /// with an "Imported" supplier that gets exactly the old terms from that date, so no price changes.
    /// Hand-written; the target model lives in ModelContextModelSnapshot.
    /// </summary>
    [DbContext(typeof(ModelContext))]
    [Migration("20261209100000_AddSupplierContracts")]
    public partial class AddSupplierContracts : Migration
    {
        private const string ImportedName = "Imported";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "EnergySuppliers",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table => table.PrimaryKey("PK_EnergySuppliers", x => x.Id));

            migrationBuilder.CreateTable(
                name: "SupplierTerms",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    EnergySupplierId = table.Column<int>(type: "INTEGER", nullable: false),
                    Time = table.Column<DateTime>(type: "TEXT", nullable: true),
                    PurchaseCompensation = table.Column<double>(type: "REAL", nullable: false),
                    ReturnDeliveryCompensation = table.Column<double>(type: "REAL", nullable: false),
                    SolarBonusPercentage = table.Column<double>(type: "REAL", nullable: false),
                    SolarBonusOnBatteryExport = table.Column<bool>(type: "INTEGER", nullable: false),
                    SupplierCurtails = table.Column<bool>(type: "INTEGER", nullable: false),
                    BatteryTaxCorrection = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SupplierTerms", x => x.Id);
                    table.ForeignKey("FK_SupplierTerms_EnergySuppliers_EnergySupplierId", x => x.EnergySupplierId,
                        "EnergySuppliers", "Id", onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "SupplierContracts",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Time = table.Column<DateTime>(type: "TEXT", nullable: true),
                    EnergySupplierId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SupplierContracts", x => x.Id);
                    table.ForeignKey("FK_SupplierContracts_EnergySuppliers_EnergySupplierId", x => x.EnergySupplierId,
                        "EnergySuppliers", "Id", onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex("IX_SupplierTerms_EnergySupplierId", "SupplierTerms", "EnergySupplierId");
            migrationBuilder.CreateIndex("IX_SupplierContracts_EnergySupplierId", "SupplierContracts", "EnergySupplierId");

            // Known suppliers, terms excl. VAT, valid from the first Taxes date (Zonneplan: € 0,02 incl.
            // VAT both ways and 10 % in daylight, not on battery energy; Frank Energie: € 0,0182 incl. VAT
            // purchase, 1,27 ct incl. VAT deducted on return). Both correct the double energy tax from 2027.
            migrationBuilder.Sql("INSERT INTO EnergySuppliers (Name) VALUES ('Zonneplan'), ('Frank Energie');");
            migrationBuilder.Sql(
                @"INSERT INTO SupplierTerms (EnergySupplierId, Time, PurchaseCompensation, ReturnDeliveryCompensation, SolarBonusPercentage,
                                             SolarBonusOnBatteryExport, SupplierCurtails, BatteryTaxCorrection)
                  SELECT s.Id, COALESCE((SELECT MIN(Time) FROM Taxes), '2025-01-01 00:00:00'), v.p, v.r, v.b, 0, 0, 1
                  FROM EnergySuppliers s
                  JOIN (SELECT 'Zonneplan' AS n, 0.01653 AS p, -0.01653 AS r, 10.0 AS b
                        UNION ALL SELECT 'Frank Energie', 0.01504, 0.0105, 0.0) v ON v.n = s.Name;");

            // Old terms that match no known supplier: an "Imported" supplier with exactly those terms per date.
            const string unmatched =
                @"NOT EXISTS (SELECT 1 FROM SupplierTerms k
                              WHERE abs(k.PurchaseCompensation - t.PurchaseCompensation) < 1e-9
                                AND abs(k.ReturnDeliveryCompensation - t.ReturnDeliveryCompensation) < 1e-9
                                AND abs(k.SolarBonusPercentage - t.SolarBonusPercentage) < 1e-9)";

            migrationBuilder.Sql(
                $@"INSERT INTO EnergySuppliers (Name)
                   SELECT '{ImportedName}' WHERE EXISTS (SELECT 1 FROM Taxes t WHERE {unmatched});");
            migrationBuilder.Sql(
                $@"INSERT INTO SupplierTerms (EnergySupplierId, Time, PurchaseCompensation, ReturnDeliveryCompensation, SolarBonusPercentage,
                                              SolarBonusOnBatteryExport, SupplierCurtails, BatteryTaxCorrection)
                   SELECT (SELECT Id FROM EnergySuppliers WHERE Name = '{ImportedName}'), t.Time,
                          t.PurchaseCompensation, t.ReturnDeliveryCompensation, t.SolarBonusPercentage, 0, 0, 0
                   FROM Taxes t WHERE {unmatched} ORDER BY t.Time;");

            // One contract per old tax row: the known supplier with equal terms, else Imported.
            migrationBuilder.Sql(
                $@"INSERT INTO SupplierContracts (Time, EnergySupplierId)
                   SELECT t.Time,
                          COALESCE((SELECT MIN(k.EnergySupplierId) FROM SupplierTerms k
                                    JOIN EnergySuppliers s ON s.Id = k.EnergySupplierId AND s.Name <> '{ImportedName}'
                                    WHERE abs(k.PurchaseCompensation - t.PurchaseCompensation) < 1e-9
                                      AND abs(k.ReturnDeliveryCompensation - t.ReturnDeliveryCompensation) < 1e-9
                                      AND abs(k.SolarBonusPercentage - t.SolarBonusPercentage) < 1e-9),
                                   (SELECT Id FROM EnergySuppliers WHERE Name = '{ImportedName}'))
                   FROM Taxes t ORDER BY t.Time;");

            // Native DROP COLUMN (SQLite 3.35+): EF's table rebuild needs a target model, which
            // hand-written migrations do not carry.
            migrationBuilder.Sql("ALTER TABLE Taxes DROP COLUMN PurchaseCompensation;");
            migrationBuilder.Sql("ALTER TABLE Taxes DROP COLUMN ReturnDeliveryCompensation;");
            migrationBuilder.Sql("ALTER TABLE Taxes DROP COLUMN SolarBonusPercentage;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(name: "PurchaseCompensation", table: "Taxes", type: "REAL", nullable: false, defaultValue: 0.0);
            migrationBuilder.AddColumn<double>(name: "ReturnDeliveryCompensation", table: "Taxes", type: "REAL", nullable: false, defaultValue: 0.0);
            migrationBuilder.AddColumn<double>(name: "SolarBonusPercentage", table: "Taxes", type: "REAL", nullable: false, defaultValue: 0.0);

            // Each tax row takes the terms in force at its date: contract → supplier → newest terms.
            foreach (var column in new[] { "PurchaseCompensation", "ReturnDeliveryCompensation", "SolarBonusPercentage" })
                migrationBuilder.Sql(
                    $@"UPDATE Taxes SET {column} = COALESCE((
                           SELECT k.{column} FROM SupplierTerms k
                           WHERE k.EnergySupplierId = (SELECT c.EnergySupplierId FROM SupplierContracts c
                                                       WHERE c.Time <= Taxes.Time ORDER BY c.Time DESC LIMIT 1)
                             AND k.Time <= Taxes.Time
                           ORDER BY k.Time DESC LIMIT 1), 0);");

            migrationBuilder.DropTable(name: "SupplierContracts");
            migrationBuilder.DropTable(name: "SupplierTerms");
            migrationBuilder.DropTable(name: "EnergySuppliers");
        }
    }
}
