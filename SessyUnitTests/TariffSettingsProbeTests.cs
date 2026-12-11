using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SessyCommon.Services;
using SessyData.Helpers;
using SessyData.Model;
using SessyData.Services;
using Xunit;

namespace SessyTests.Services
{
    /// <summary>
    /// Diagnostic: prints the tariff configuration of the local production database (taxes, suppliers,
    /// terms, contracts), what TariffTimeline resolves for now and next 1 January, and the newest
    /// forecast replay. Works on a copy; skips itself when the database is not there.
    /// </summary>
    [Trait("Category", "Probe")]
    [Collection("Database")]
    public class TariffSettingsProbeTests
    {
        private const string DatabasePath = @"C:\Projects\Sessy\SessyWeb\SessyController\Data\Sessy.db";

        private readonly ITestOutputHelper _output;
        public TariffSettingsProbeTests(ITestOutputHelper output) => _output = output;

        [Fact]
        public async Task Print_tariff_configuration()
        {
            if (!File.Exists(DatabasePath)) return;

            var copy = $"./sessy_tariffcopy_{Guid.NewGuid():N}.db";
            try
            {
                // Backup API: consistent copy incl. the WAL, original untouched.
                using (var source = new SqliteConnection($"Data Source={DatabasePath};Mode=ReadOnly"))
                using (var target = new SqliteConnection($"Data Source={copy}"))
                {
                    source.Open();
                    target.Open();
                    source.BackupDatabase(target);
                }

                var services = new ServiceCollection();
                services.AddDbContext<ModelContext>(options => options.UseSqlite($"Data Source={copy}"));
                services.AddScoped<DbHelper>();
                using var provider = services.BuildServiceProvider();

                using (var scope = provider.CreateScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<ModelContext>();

                    _output.WriteLine("── Taxes ──");
                    foreach (var t in db.Set<Taxes>().AsNoTracking().OrderBy(t => t.Time).ToList())
                        _output.WriteLine($"{t.Time:dd-MM-yyyy}  EB {t.EnergyTax:F5}  btw {t.ValueAddedTax:F0}%  saldering {t.Netting}  korting {t.TaxReduction:F2}  netbeheer {t.NetManagementCost:F2}  vastrecht {t.FixedTransportFee:F2}  capaciteit {t.CapacityTransportFee:F2}");

                    var suppliers = db.Set<EnergySupplier>().AsNoTracking().ToDictionary(s => s.Id, s => s.Name);

                    _output.WriteLine("── Suppliers + terms ──");
                    foreach (var terms in db.Set<SupplierTerms>().AsNoTracking().OrderBy(t => t.EnergySupplierId).ThenBy(t => t.Time).ToList())
                        _output.WriteLine($"{suppliers.GetValueOrDefault(terms.EnergySupplierId, "?")}  from {terms.Time:dd-MM-yyyy}  inkoop {terms.PurchaseCompensation:F5}  terug {terms.ReturnDeliveryCompensation:F5}  bonus {terms.SolarBonusPercentage:F1}%  bonusBatterij {terms.SolarBonusOnBatteryExport}  regeltAf {terms.SupplierCurtails}  ebCorrectie {terms.BatteryTaxCorrection}");
                    foreach (var name in suppliers.Values)
                        _output.WriteLine($"supplier: {name}");

                    _output.WriteLine("── Contracts ──");
                    foreach (var c in db.Set<SupplierContract>().AsNoTracking().OrderBy(c => c.Time).ToList())
                        _output.WriteLine($"{c.Time:dd-MM-yyyy}  {suppliers.GetValueOrDefault(c.EnergySupplierId, "?")}");

                    _output.WriteLine("── Newest replay ──");
                    var replay = db.Set<FinancialForecastReplay>().AsNoTracking().OrderByDescending(r => r.CalculatedAt).FirstOrDefault();
                    if (replay != null)
                        _output.WriteLine($"{replay.CalculatedAt:dd-MM-yyyy HH:mm}  {replay.Label}  {replay.From:dd-MM-yyyy}–{replay.To:dd-MM-yyyy}  days {replay.Days}  saldering {replay.Netting}  import {replay.ImportKWh:F0}  export {replay.ExportKWh:F0}  inkoop {replay.ImportCostEur:F2}  terug {replay.ExportRevenueEur:F2}  EB {replay.EnergyTaxEur:F2}  refund {replay.StorageTaxRefundEur:F2}");
                }

                var factory = provider.GetRequiredService<IServiceScopeFactory>();
                var timeline = await new TariffTimelineService(new TaxesDataService(factory), new EnergySupplierDataService(factory),
                    new SupplierTermsDataService(factory), new SupplierContractDataService(factory)).LoadAsync();

                _output.WriteLine("── Resolved ──");
                var now = new TimeZoneService().Now;
                foreach (var moment in new[] { now.Date, new DateTime(now.Year + 1, 1, 1) })
                {
                    var tax = timeline.TaxesAt(moment);
                    var terms = timeline.TermsAt(moment);
                    _output.WriteLine($"{moment:dd-MM-yyyy}: taxes from {tax?.Time:dd-MM-yyyy} (EB {tax?.EnergyTax:F5}, saldering {tax?.Netting})  supplier {timeline.SupplierAt(moment)?.Name ?? "none"}  terms from {terms.Time:dd-MM-yyyy} (terug {terms.ReturnDeliveryCompensation:F5}, bonus {terms.SolarBonusPercentage:F1}%, regeltAf {terms.SupplierCurtails}, ebCorrectie {terms.BatteryTaxCorrection})");
                }
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                if (File.Exists(copy)) File.Delete(copy);
            }
        }
    }
}
