using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SessyData.Helpers;
using SessyData.Model;
using SessyData.Services;
using Xunit;

namespace SessyTests.Services
{
    /// <summary>
    /// Diagnostic: runs the supplier migration on a copy of the local production database and checks
    /// that every old Taxes row is now priced with exactly the same supplier terms. Skips itself when
    /// the database is not there; the original is never touched.
    /// </summary>
    [Trait("Category", "Probe")]
    [Collection("Database")]
    public class SupplierMigrationProbeTests
    {
        private const string DatabasePath = @"C:\Projects\Sessy\SessyWeb\SessyController\Data\Sessy.db";

        private readonly ITestOutputHelper _output;
        public SupplierMigrationProbeTests(ITestOutputHelper output) => _output = output;

        [Fact]
        public async Task Production_copy_keeps_every_supplier_term()
        {
            if (!File.Exists(DatabasePath)) return;

            var copy = $"./sessy_prodcopy_{Guid.NewGuid():N}.db";
            try
            {
                // Backup API: consistent copy incl. the WAL, without touching the original.
                using (var source = new SqliteConnection($"Data Source={DatabasePath};Mode=ReadOnly"))
                using (var target = new SqliteConnection($"Data Source={copy}"))
                {
                    source.Open();
                    target.Open();
                    source.BackupDatabase(target);
                }

                var old = new List<(DateTime Time, double Purchase, double Return, double Bonus)>();
                bool alreadyMigrated;
                using (var connection = new SqliteConnection($"Data Source={copy}"))
                {
                    connection.Open();
                    using var check = connection.CreateCommand();
                    check.CommandText = "SELECT count(*) FROM pragma_table_info('Taxes') WHERE name = 'PurchaseCompensation'";
                    alreadyMigrated = Convert.ToInt32(check.ExecuteScalar()) == 0;

                    if (!alreadyMigrated)
                    {
                        using var cmd = connection.CreateCommand();
                        cmd.CommandText = "SELECT Time, PurchaseCompensation, ReturnDeliveryCompensation, SolarBonusPercentage FROM Taxes ORDER BY Time";
                        using var r = cmd.ExecuteReader();
                        while (r.Read()) old.Add((DateTime.Parse(r.GetString(0)), r.GetDouble(1), r.GetDouble(2), r.GetDouble(3)));
                    }
                }

                var services = new ServiceCollection();
                services.AddDbContext<ModelContext>(options => options.UseSqlite($"Data Source={copy}"));
                services.AddScoped<DbHelper>();
                using var provider = services.BuildServiceProvider();
                using (var scope = provider.CreateScope())
                    scope.ServiceProvider.GetRequiredService<ModelContext>().Database.Migrate();

                var factory = provider.GetRequiredService<IServiceScopeFactory>();
                var timeline = await new TariffTimelineService(new TaxesDataService(factory), new EnergySupplierDataService(factory),
                    new SupplierTermsDataService(factory), new SupplierContractDataService(factory)).LoadAsync();

                _output.WriteLine(alreadyMigrated ? "copy was already migrated" : $"old tax rows: {old.Count}");

                foreach (var row in old)
                {
                    var supplier = timeline.TermsAt(row.Time);
                    _output.WriteLine($"{row.Time:dd-MM-yyyy}  purchase {row.Purchase:F5}  return {row.Return:F5}  bonus {row.Bonus:F1}  →  {timeline.SupplierAt(row.Time)?.Name} (terms from {supplier.Time:dd-MM-yyyy})");

                    Assert.Equal(row.Purchase, supplier.PurchaseCompensation, 9);
                    Assert.Equal(row.Return, supplier.ReturnDeliveryCompensation, 9);
                    Assert.Equal(row.Bonus, supplier.SolarBonusPercentage, 9);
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
