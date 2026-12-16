using Microsoft.Data.Sqlite;
using Xunit;

namespace SessyTests.Services
{
    /// <summary>
    /// One-off diagnostic: monthly EPEX price, plain and weighted by grid import, plus the energy tax per Taxes row,
    /// to see whether the price rise in the database is a trend or season. Delete once answered.
    /// </summary>
    [Trait("Category", "Probe")]
    [Collection("Database")]
    public class PriceTrendProbeTests
    {
        private const string DatabasePath = @"C:\Projects\Sessy\SessyWeb\SessyController\Data\Sessy.db";

        private readonly ITestOutputHelper _output;
        public PriceTrendProbeTests(ITestOutputHelper output) => _output = output;

        [Fact]
        public void Monthly_prices()
        {
            if (!File.Exists(DatabasePath)) return;

            using var c = new SqliteConnection($"Data Source={DatabasePath};Mode=ReadOnly");
            c.Open();

            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT Time, EnergyTax, ValueAddedTax, Netting FROM Taxes ORDER BY Time";
                using var r = cmd.ExecuteReader();
                while (r.Read()) _output.WriteLine($"Taxes {r.GetString(0)[..10]}  EB {r.GetDouble(1):F5}  btw {r.GetDouble(2):F0}  netting {r.GetInt64(3)}");
            }

            // Grid import per hour from meter deltas, to weight the price by what was actually bought.
            var import = new Dictionary<string, double>();
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = @"
                    WITH d AS (
                      SELECT MeterId, Time,
                             (ConsumedTariff1 + ConsumedTariff2)
                             - LAG(ConsumedTariff1 + ConsumedTariff2) OVER (PARTITION BY MeterId ORDER BY Time) AS imp
                      FROM EnergyHistory)
                    SELECT strftime('%Y-%m-%d %H:00:00', Time), SUM(imp) FROM d
                    WHERE imp > 0 AND imp < 20 GROUP BY 1";
                using var r = cmd.ExecuteReader();
                while (r.Read()) import[r.GetString(0)] = r.GetDouble(1);
            }

            var months = new SortedDictionary<string, (double Sum, int N, double WSum, double W)>();
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT strftime('%Y-%m', Time), strftime('%Y-%m-%d %H:00:00', Time), Price FROM EPEXPrices WHERE Price IS NOT NULL";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var m = r.GetString(0);
                    double p = r.GetDouble(2);
                    double w = import.GetValueOrDefault(r.GetString(1));
                    var a = months.GetValueOrDefault(m);
                    months[m] = (a.Sum + p, a.N + 1, a.WSum + p * w, a.W + w);
                }
            }

            _output.WriteLine("Month    EPEX avg   EPEX import-weighted   same month a year earlier");
            foreach (var (m, a) in months)
            {
                var prev = $"{int.Parse(m[..4]) - 1}{m[4..]}";
                string yoy = months.TryGetValue(prev, out var p) && p.N > 0
                    ? $"{p.Sum / p.N:F4} ({(a.Sum / a.N) / (p.Sum / p.N) - 1:P0})" : "–";
                string weighted = a.W > 0 ? (a.WSum / a.W).ToString("F4") : "–";
                _output.WriteLine($"{m}  {a.Sum / a.N:F4}     {weighted}               {yoy}");
            }
        }
    }
}
