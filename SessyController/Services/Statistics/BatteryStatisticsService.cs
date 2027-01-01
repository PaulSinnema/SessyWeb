using SessyController.Services.Items;
using SessyData.Model;
using SessyData.Services;
using SessyCommon.Extensions;

namespace SessyController.Services.Statistics
{
    public sealed record BatteryMonth(DateTime Month, double ChargedKWh, double DischargedKWh, double ChargedFromGridKWh, double DischargedToGridKWh,
        double ChargedUnknownKWh, double DischargedUnknownKWh, double? RoundTripPercent, double Cycles, double CumulativeCycles)
    {
        public double ChargedFromSolarKWh => ChargedKWh - ChargedFromGridKWh - ChargedUnknownKWh;

        // Discharge is drawn below the zero line.
        public double ToHouseBelowZeroKWh => DischargedToGridKWh + DischargedUnknownKWh - DischargedKWh;
        public double ToGridBelowZeroKWh => -DischargedToGridKWh;
        public double UnknownBelowZeroKWh => -DischargedUnknownKWh;

        public string Label => Month.ToString("MMM yyyy");
    }

    public sealed record BatteryStatisticsResult(
        List<BatteryMonth> Months,
        double CapacityKWh,
        double TotalCycles,
        int ExpectedCycles,
        double CyclesPerYear,
        DateTime? FirstDay)
    {
    }

    /// <summary>Battery use per month: energy in and out, round-trip efficiency and full-cycle equivalents.</summary>
    public class BatteryStatisticsService
    {
        // A longer gap in the meter readings says nothing about a single quarter.
        private static readonly TimeSpan MaxMeterGap = TimeSpan.FromHours(1);

        private readonly QuarterlyMeasurementDataService _measurementDataService;
        private readonly InvestmentDataService _investmentDataService;
        private readonly InvestmentGroupDataService _investmentGroupDataService;
        private readonly IBatteryContainer _batteryContainer;
        private readonly QuarterlyFactsService _quarterlyFactsService;

        public BatteryStatisticsService(QuarterlyMeasurementDataService measurementDataService,
                                        InvestmentDataService investmentDataService,
                                        InvestmentGroupDataService investmentGroupDataService,
                                        IBatteryContainer batteryContainer,
                                        QuarterlyFactsService quarterlyFactsService)
        {
            _measurementDataService = measurementDataService;
            _investmentDataService = investmentDataService;
            _investmentGroupDataService = investmentGroupDataService;
            _batteryContainer = batteryContainer;
            _quarterlyFactsService = quarterlyFactsService;
        }

        public async Task<BatteryStatisticsResult> GetAsync()
        {
            // Side by side, and only the columns the energy and efficiency figures use.
            var measurementsTask = Task.Run(() => _measurementDataService.GetList(set => Task.FromResult(set
                .Where(m => m.IsReliable)
                .Select(m => new QuarterlyMeasurement
                {
                    Id = m.Id,
                    Time = m.Time,
                    BatteryPowerWatts = m.BatteryPowerWatts,
                    BatteryStateOfChargeWh = m.BatteryStateOfChargeWh
                })
                .ToList())));
            var groupsTask = Task.Run(() => _investmentGroupDataService.GetList(set => Task.FromResult(set.ToList())));
            var investmentsTask = Task.Run(() => _investmentDataService.GetList(set => Task.FromResult(set.ToList())));

            var gridTask = Task.Run(() => _quarterlyFactsService.GetGridByQuarterAsync(DateTime.MinValue, DateTime.MaxValue, MaxMeterGap));

            await Task.WhenAll(measurementsTask, groupsTask, investmentsTask, gridTask);

            // The table holds duplicate quarters; count each one once.
            var measurements = QuarterlyFactsService.NewestPerQuarter(measurementsTask.Result);
            var storageGroupIds = groupsTask.Result.Where(g => g.Category == InvestmentCategory.Storage).Select(g => g.Id).ToHashSet();

            var batteries = investmentsTask.Result
                .Where(i => i.InvestmentGroupId.HasValue && storageGroupIds.Contains(i.InvestmentGroupId.Value) && i.CapacityWh > 0.0)
                .ToList();

            // Configured capacity first; the investments are the fallback.
            var capacityKWh = _batteryContainer.GetTotalCapacity() / 1000.0;
            if (capacityKWh <= 0.0)
                capacityKWh = batteries.Sum(b => b.CapacityWh) / 1000.0;

            return Build(measurements, gridTask.Result, capacityKWh, ExpectedCycles(batteries));
        }

        /// <summary>Capacity-weighted expected cycles of the battery investments; 0 when none are entered.</summary>
        public static int ExpectedCycles(IReadOnlyCollection<Investment> batteries)
        {
            var withCycles = batteries.Where(b => b.ExpectedTotalCycles > 0 && b.CapacityWh > 0.0).ToList();
            var capacity = withCycles.Sum(b => b.CapacityWh);

            return capacity > 0.0 ? (int)Math.Round(withCycles.Sum(b => b.CapacityWh * b.ExpectedTotalCycles) / capacity) : 0;
        }

        public static BatteryStatisticsResult Build(IReadOnlyList<QuarterlyMeasurement> measurements,
            IReadOnlyDictionary<DateTime, (double importWh, double exportWh)> grid, double capacityKWh, int expectedCycles)
        {
            var months = new List<BatteryMonth>();
            var cumulative = 0.0;

            foreach (var month in measurements.GroupBy(m => m.Time.MonthStart()).OrderBy(g => g.Key))
            {
                var list = month.ToList();
                var charged = list.Sum(m => m.BatteryChargedKWh);
                var discharged = list.Sum(m => m.BatteryDischargedKWh);
                // What crossed the meter in the same quarter came from or went to the grid, never more than the battery did.
                var fromGrid = list.Sum(m => Math.Min(m.BatteryChargedKWh, grid.GetValueOrDefault(m.Time).importWh / 1000.0));
                var toGrid = list.Sum(m => Math.Min(m.BatteryDischargedKWh, grid.GetValueOrDefault(m.Time).exportWh / 1000.0));
                var unmetered = list.Where(m => !grid.ContainsKey(m.Time)).ToList();
                var roundTrip = BatteryEfficiencyService.RoundTrip(list);
                var cycles = capacityKWh > 0.0 ? discharged / capacityKWh : 0.0;

                cumulative += cycles;
                months.Add(new BatteryMonth(month.Key, charged, discharged, fromGrid, toGrid,
                    unmetered.Sum(m => m.BatteryChargedKWh), unmetered.Sum(m => m.BatteryDischargedKWh), roundTrip * 100.0, cycles, cumulative));
            }

            DateTime? first = measurements.Count > 0 ? measurements[0].Time.Date : null;
            var years = measurements.Count > 1 ? (measurements[^1].Time - measurements[0].Time).TotalDays / 365.25 : 0.0;

            return new BatteryStatisticsResult(months, capacityKWh, cumulative, expectedCycles,
                years >= 0.1 ? cumulative / years : 0.0, first);
        }
    }
}
