using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using SessyData.Helpers;
using SessyData.Model;
using SessyData.Services;
using Xunit;

namespace SessyTests.Services
{
    /// <summary>
    /// Migration 20261209100000_AddSupplierContracts on a real SQLite file: the old supplier terms in
    /// Taxes become contracts with the same dates, matched to the seeded suppliers where the terms are
    /// equal and to an "Imported" supplier with exactly those terms where not, so no price changes.
    /// Down restores them.
    /// </summary>
    [Collection("Database")]
    public class SupplierMigrationTests : IDisposable
    {
        private const string Before = "20261124120000_AddLanguageSetting";

        // Relative and starting with a dot, see AppVersionRecordingTests.
        private readonly string _databasePath = $"./sessy_supplier_{Guid.NewGuid():N}.db";
        private readonly ServiceProvider _provider;

        public SupplierMigrationTests()
        {
            var services = new ServiceCollection();
            services.AddDbContext<ModelContext>(options => options.UseSqlite($"Data Source={_databasePath}"));
            services.AddScoped<DbHelper>();
            _provider = services.BuildServiceProvider();
        }

        private void MigrateTo(string? target)
        {
            using var scope = _provider.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<ModelContext>();
            context.GetService<IMigrator>().Migrate(target);
        }

        private void Execute(string sql)
        {
            using var scope = _provider.CreateScope();
            scope.ServiceProvider.GetRequiredService<ModelContext>().Database.ExecuteSqlRaw(sql);
        }

        private static string OldTaxRow(string date, double purchase, double ret, double bonus) =>
            $@"INSERT INTO Taxes (Time, EnergyTax, ValueAddedTax, PurchaseCompensation, ReturnDeliveryCompensation, SolarBonusPercentage,
                                  TaxReduction, NetManagementCost, FixedTransportFee, CapacityTransportFee, Netting,
                                  GasEnergyTaxEurPerM3, GasValueAddedTaxPct, GasSupplierMarkupEurPerM3)
               VALUES ('{date} 00:00:00', 0.09157, 21, {Inv(purchase)}, {Inv(ret)}, {Inv(bonus)}, 520, 300, 18, 70, 1, 0.6, 21, 0);";

        private static string Inv(double v) => v.ToString(System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>The schema just before the migration, without the tax rows earlier migrations seed.</summary>
        private void EmptyBefore()
        {
            MigrateTo(Before);
            Execute("DELETE FROM Taxes;");
        }

        /// <summary>Old Taxes rows: two Frank Energie, one Zonneplan, two with the same unknown terms.</summary>
        private void SeedOldTaxes()
        {
            EmptyBefore();
            Execute(OldTaxRow("2025-01-01", 0.01504, 0.0105, 0.0));
            Execute(OldTaxRow("2026-01-01", 0.01504, 0.0105, 0.0));
            Execute(OldTaxRow("2026-06-01", 0.01653, -0.01653, 10.0));
            Execute(OldTaxRow("2026-09-01", 0.02, 0.03, 0.0));
            Execute(OldTaxRow("2026-10-01", 0.02, 0.03, 0.0));
        }

        private TariffTimeline Load()
        {
            var factory = _provider.GetRequiredService<IServiceScopeFactory>();
            return new TariffTimelineService(new TaxesDataService(factory), new EnergySupplierDataService(factory),
                new SupplierTermsDataService(factory), new SupplierContractDataService(factory)).LoadAsync().Result;
        }

        private List<T> All<T>(Func<IServiceScopeFactory, ServiceBase<T>> service, Func<IQueryable<T>, IOrderedQueryable<T>> order) where T : class, new() =>
            service(_provider.GetRequiredService<IServiceScopeFactory>()).GetList(set => Task.FromResult(order(set.AsQueryable()).ToList())).Result;

        private List<EnergySupplier> Suppliers() => All(f => new EnergySupplierDataService(f), q => q.OrderBy(s => s.Id));
        private List<SupplierTerms> Terms() => All(f => new SupplierTermsDataService(f), q => q.OrderBy(t => t.EnergySupplierId).ThenBy(t => t.Time));
        private List<SupplierContract> Contracts() => All(f => new SupplierContractDataService(f), q => q.OrderBy(c => c.Time));

        private static void AssertTerms(SupplierTerms t, double purchase, double ret, double bonus, bool taxCorrection)
        {
            Assert.Equal(purchase, t.PurchaseCompensation, 9);
            Assert.Equal(ret, t.ReturnDeliveryCompensation, 9);
            Assert.Equal(bonus, t.SolarBonusPercentage, 9);
            Assert.False(t.SolarBonusOnBatteryExport);
            Assert.False(t.SupplierCurtails);
            Assert.Equal(taxCorrection, t.BatteryTaxCorrection);
        }

        [Fact]
        public void Fresh_database_gets_both_known_suppliers_with_one_terms_row_and_no_contracts()
        {
            EmptyBefore();
            MigrateTo(null);

            var suppliers = Suppliers();
            var terms = Terms();

            Assert.Equal(new[] { "Zonneplan", "Frank Energie" }, suppliers.Select(s => s.Name));
            Assert.Empty(Contracts());
            Assert.Equal(2, terms.Count);
            Assert.All(terms, t => Assert.Equal(new DateTime(2025, 1, 1), t.Time));

            AssertTerms(terms.Single(t => t.EnergySupplierId == suppliers[0].Id), 0.01653, -0.01653, 10.0, true);
            AssertTerms(terms.Single(t => t.EnergySupplierId == suppliers[1].Id), 0.01504, 0.0105, 0.0, true);
        }

        [Fact]
        public void Known_terms_start_at_the_first_tax_date()
        {
            SeedOldTaxes();
            MigrateTo(null);

            Assert.All(Terms().Where(t => t.EnergySupplierId <= 2), t => Assert.Equal(new DateTime(2025, 1, 1), t.Time));
        }

        [Fact]
        public void Old_taxes_become_contracts_with_the_same_dates()
        {
            SeedOldTaxes();
            MigrateTo(null);

            var suppliers = Suppliers().ToDictionary(s => s.Id, s => s.Name);
            var contracts = Contracts();

            Assert.Equal(new[] { "2025-01-01", "2026-01-01", "2026-06-01", "2026-09-01", "2026-10-01" },
                         contracts.Select(c => c.Time!.Value.ToString("yyyy-MM-dd")));
            Assert.Equal(new[] { "Frank Energie", "Frank Energie", "Zonneplan", "Imported", "Imported" },
                         contracts.Select(c => suppliers[c.EnergySupplierId]));
        }

        [Fact]
        public void Unknown_terms_go_to_one_imported_supplier_with_terms_per_date()
        {
            SeedOldTaxes();
            MigrateTo(null);

            var imported = Suppliers().Single(s => s.Name == "Imported");
            var terms = Terms().Where(t => t.EnergySupplierId == imported.Id).ToList();

            Assert.Equal(3, Suppliers().Count);
            Assert.Equal(new[] { new DateTime(2026, 9, 1), new DateTime(2026, 10, 1) }, terms.Select(t => t.Time!.Value));
            Assert.All(terms, t => AssertTerms(t, 0.02, 0.03, 0.0, false));
        }

        [Fact]
        public void No_imported_supplier_when_every_row_matches()
        {
            EmptyBefore();
            Execute(OldTaxRow("2025-01-01", 0.01504, 0.0105, 0.0));
            Execute(OldTaxRow("2027-01-01", 0.01504, 0.0105, 0.0));
            MigrateTo(null);

            Assert.Equal(2, Suppliers().Count);
            Assert.Equal(2, Terms().Count);
            Assert.Equal(2, Contracts().Count);
        }

        [Fact]
        public void Every_old_row_is_priced_with_its_old_terms()
        {
            SeedOldTaxes();
            var expected = new[] { (0.01504, 0.0105, 0.0), (0.01504, 0.0105, 0.0), (0.01653, -0.01653, 10.0), (0.02, 0.03, 0.0), (0.02, 0.03, 0.0) };
            var dates = new[] { "2025-01-01", "2026-01-01", "2026-06-01", "2026-09-01", "2026-10-01" };
            MigrateTo(null);

            var timeline = Load();

            for (var i = 0; i < dates.Length; i++)
            {
                // Check the first and the last quarter each row was in force.
                var from = DateTime.Parse(dates[i]);
                var until = i + 1 < dates.Length ? DateTime.Parse(dates[i + 1]).AddMinutes(-15) : from.AddYears(1);
                foreach (var t in new[] { from, until })
                {
                    var terms = timeline.TermsAt(t);
                    Assert.Equal(expected[i], (Math.Round(terms.PurchaseCompensation, 9), Math.Round(terms.ReturnDeliveryCompensation, 9), Math.Round(terms.SolarBonusPercentage, 9)));
                }
            }
            Assert.Same(TariffTimeline.NoTerms, timeline.TermsAt(new DateTime(2024, 12, 31)));
        }

        [Fact]
        public void Taxes_lose_the_supplier_columns_and_keep_the_rest()
        {
            SeedOldTaxes();
            MigrateTo(null);

            var factory = _provider.GetRequiredService<IServiceScopeFactory>();
            var taxes = new TaxesDataService(factory).GetList(set => Task.FromResult(set.OrderBy(t => t.Time).ToList())).Result;

            Assert.Equal(5, taxes.Count);
            Assert.All(taxes, t => Assert.Equal(0.09157, t.EnergyTax, 9));
            Assert.All(taxes, t => Assert.True(t.Netting));

            using var connection = new SqliteConnection($"Data Source={_databasePath}");
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT name FROM pragma_table_info('Taxes')";
            var columns = new List<string>();
            using (var r = cmd.ExecuteReader()) while (r.Read()) columns.Add(r.GetString(0));

            Assert.DoesNotContain("PurchaseCompensation", columns);
            Assert.DoesNotContain("ReturnDeliveryCompensation", columns);
            Assert.DoesNotContain("SolarBonusPercentage", columns);
        }

        [Fact]
        public void Down_restores_the_terms_into_taxes()
        {
            SeedOldTaxes();
            MigrateTo(null);
            MigrateTo(Before);

            using var connection = new SqliteConnection($"Data Source={_databasePath}");
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT PurchaseCompensation, ReturnDeliveryCompensation, SolarBonusPercentage FROM Taxes ORDER BY Time";
            var rows = new List<(double, double, double)>();
            using (var r = cmd.ExecuteReader()) while (r.Read()) rows.Add((r.GetDouble(0), r.GetDouble(1), r.GetDouble(2)));

            Assert.Equal(new[] { (0.01504, 0.0105, 0.0), (0.01504, 0.0105, 0.0), (0.01653, -0.01653, 10.0), (0.02, 0.03, 0.0), (0.02, 0.03, 0.0) }, rows);

            cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE name IN ('EnergySuppliers', 'SupplierTerms', 'SupplierContracts')";
            Assert.Equal(0L, (long)cmd.ExecuteScalar()!);
        }

        public void Dispose()
        {
            _provider.Dispose();
            SqliteConnection.ClearAllPools();
            if (File.Exists(_databasePath)) File.Delete(_databasePath);
        }
    }
}
