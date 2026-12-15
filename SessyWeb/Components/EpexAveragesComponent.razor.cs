using Microsoft.AspNetCore.Components;
using SessyController.Services;
using SessyData.Services;
using static SessyWeb.Components.DateChooserComponent;

namespace SessyWeb.Components
{
    /// <summary>EPEX price averages, extremes and trend for the period chosen in the page's date chooser.</summary>
    public partial class EpexAveragesComponent : BaseComponent
    {
        [Inject]
        private EPEXPricesDataService? EpexPricesDataService { get; set; }

        [Inject]
        private TariffTimelineService? TariffTimelineService { get; set; }

        [Parameter]
        public DateArgs? Selection { get; set; }

        /// <summary>One point on the category axis: an hour, a day or a month.</summary>
        public sealed record Bucket(string Label, double Average, double Lowest, double Highest, double Trend);

        public sealed record HourRow(string Hour, double Average);

        private bool _includeTaxes;
        private string? _loadedKey;
        private PeriodsEnums _period;
        private List<Bucket> _buckets = new();
        private List<HourRow> _hours = new();
        private double _average, _lowest, _highest, _dailySpread, _negativePct;

        protected override async Task OnParametersSetAsync()
        {
            if (Selection?.Start == null || Selection.End == null) return;

            var key = $"{Selection.PeriodChosen}|{Selection.Start:O}|{Selection.End:O}";
            if (key == _loadedKey) return;

            _loadedKey = key;
            await LoadAsync();
        }

        private async Task IncludeTaxesChanged(bool value)
        {
            _includeTaxes = value;
            await LoadAsync();
        }

        private async Task LoadAsync()
        {
            if (EpexPricesDataService == null || TariffTimelineService == null || Selection?.Start == null || Selection.End == null) return;

            var from = Selection.Start.Value;
            var to = Selection.End.Value;
            var period = Selection.PeriodChosen;

            await WhileLoadingAsync(async () =>
            {
                var rows = await EpexPricesDataService.GetList(set =>
                    Task.FromResult(set.Where(p => p.Time >= from && p.Time < to && p.Price != null).OrderBy(p => p.Time).ToList())).ConfigureAwait(true);

                var tariffs = _includeTaxes ? await TariffTimelineService.LoadAsync().ConfigureAwait(true) : null;

                var prices = new List<(DateTime Time, double Price)>();
                var seen = new HashSet<DateTime>();

                foreach (var row in rows)
                {
                    if (!seen.Add(row.Time)) continue; // first row per quarter

                    double price = row.Price!.Value;

                    if (tariffs != null)
                    {
                        var taxes = tariffs.TaxesAt(row.Time);
                        if (taxes == null) continue; // before the first tax record

                        price = EnergyPriceCalculator.Buy(taxes, tariffs.TermsAt(row.Time), price);
                    }

                    prices.Add((row.Time, price));
                }

                Build(prices, period);
            });
        }

        private void Build(List<(DateTime Time, double Price)> prices, PeriodsEnums period)
        {
            _period = period;
            _buckets = new();
            _hours = new();

            if (prices.Count == 0) return;

            Func<DateTime, DateTime> bucketOf = period switch
            {
                PeriodsEnums.Day => t => t.Date.AddHours(t.Hour),
                PeriodsEnums.Year or PeriodsEnums.All => t => new DateTime(t.Year, t.Month, 1),
                _ => t => t.Date
            };

            string format = period switch
            {
                PeriodsEnums.Day => "HH:mm",
                PeriodsEnums.Week => "ddd dd-MM",
                PeriodsEnums.Year or PeriodsEnums.All => "MMM yyyy",
                _ => "dd-MM"
            };

            var groups = prices
                .GroupBy(p => bucketOf(p.Time))
                .OrderBy(g => g.Key)
                .Select(g => (Key: g.Key, Average: g.Average(p => p.Price), Lowest: g.Min(p => p.Price), Highest: g.Max(p => p.Price)))
                .ToList();

            // Least squares over the bucket index.
            double xMean = (groups.Count - 1) / 2.0;
            double yMean = groups.Average(g => g.Average);
            double sxx = groups.Select((g, i) => (i - xMean) * (i - xMean)).Sum();
            double sxy = groups.Select((g, i) => (i - xMean) * (g.Average - yMean)).Sum();
            double slope = sxx > 0.0 ? sxy / sxx : 0.0;

            _buckets = groups
                .Select((g, i) => new Bucket(g.Key.ToString(format, GetFormatProvider()), g.Average, g.Lowest, g.Highest, yMean + slope * (i - xMean)))
                .ToList();

            if (period != PeriodsEnums.Day)
            {
                _hours = prices
                    .GroupBy(p => p.Time.Hour)
                    .OrderBy(g => g.Key)
                    .Select(g => new HourRow($"{g.Key:00}:00", g.Average(p => p.Price)))
                    .ToList();
            }

            _average = prices.Average(p => p.Price);
            _lowest = prices.Min(p => p.Price);
            _highest = prices.Max(p => p.Price);
            _dailySpread = prices.GroupBy(p => p.Time.Date).Average(g => g.Max(p => p.Price) - g.Min(p => p.Price));
            _negativePct = 100.0 * prices.Count(p => p.Price < 0.0) / prices.Count;
        }

        private string ChartTitle => _period switch
        {
            PeriodsEnums.Day => T("Price per hour"),
            PeriodsEnums.Year or PeriodsEnums.All => T("Price per month"),
            _ => T("Price per day")
        };

        private string Euro(double value) => $"€ {value.ToString("0.000", GetFormatProvider())}";

        private string FormatEuro(object value) => value is double d ? d.ToString("0.000", GetFormatProvider()) : string.Empty;
    }
}
