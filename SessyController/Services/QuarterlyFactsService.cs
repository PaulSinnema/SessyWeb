using SessyController.Services.Items;
using SessyData.Model;
using SessyData.Services;
using SessyCommon;

namespace SessyController.Services
{
    /// <summary>Grid import and export (Wh) between two consecutive readings of one meter.</summary>
    public readonly record struct GridInterval(DateTime Start, DateTime End, double ImportWh, double ExportWh);

    /// <summary>
    /// The one place a measured quarter is assembled. Every reader of measured energy goes through
    /// here, so each physical quantity has exactly one authoritative table:
    ///
    ///   grid import/export  ← EnergyHistory   (delta between consecutive cumulative meter readings)
    ///   solar production    ← InverterMeasurements
    ///   household load      ← Consumption     (measured solar + grid + battery)
    ///   battery power/SOC   ← QuarterlyMeasurements
    ///   prices              ← EPEXPrices + Taxes, via CalculationService
    ///
    /// Before this existed the grid delta was implemented four separate times (the statistics
    /// service, ChargeCostBasisService, GridPower and a month-boundary variant), two of which
    /// clamped negative deltas and one of which did not, and household consumption existed twice:
    /// measured in the Consumption table and re-derived as an energy balance that left the battery
    /// out altogether, so charging from the grid counted as household load.
    /// </summary>
    public class QuarterlyFactsService
    {
        private readonly QuarterlyMeasurementDataService _measurementDataService;
        private readonly EnergyHistoryDataService _energyHistoryDataService;
        private readonly InverterMeasurementDataService _inverterMeasurementDataService;
        private readonly ConsumptionDataService _consumptionDataService;
        private readonly ICalculationService _calculationService;

        public QuarterlyFactsService(
            QuarterlyMeasurementDataService measurementDataService,
            EnergyHistoryDataService energyHistoryDataService,
            InverterMeasurementDataService inverterMeasurementDataService,
            ConsumptionDataService consumptionDataService,
            ICalculationService calculationService)
        {
            _measurementDataService = measurementDataService;
            _energyHistoryDataService = energyHistoryDataService;
            _inverterMeasurementDataService = inverterMeasurementDataService;
            _consumptionDataService = consumptionDataService;
            _calculationService = calculationService;
        }

        private static readonly TimeSpan Quarter = TimeSpan.FromMinutes(15);

        // ── Pure helpers ─────────────────────────────────────────────────────

        /// <summary>
        /// Grid import and export in Wh over the interval between two consecutive meter readings.
        ///
        /// Both are clamped at zero: the registers only ever count up, so a negative delta means a
        /// meter reset or a gap in the history, never energy flowing the other way. GridPower used
        /// to skip that clamp, which turned a reset into revenue on the financial page.
        /// </summary>
        public static (double importWh, double exportWh) GridDelta(EnergyHistory previous, EnergyHistory current)
        {
            double importWh = (current.ConsumedTariff1 - previous.ConsumedTariff1)
                            + (current.ConsumedTariff2 - previous.ConsumedTariff2);

            double exportWh = (current.ProducedTariff1 - previous.ProducedTariff1)
                            + (current.ProducedTariff2 - previous.ProducedTariff2);

            return (Math.Max(0.0, importWh), Math.Max(0.0, exportWh));
        }

        /// <summary>
        /// Grid import and export per quarter, keyed on the quarter's START like every other table.
        /// Readings are handled per meter and then summed; a gap is spread evenly over its quarters.
        /// </summary>
        /// <param name="maxInterval">When set, intervals longer than this (gaps) are left out.</param>
        public static Dictionary<DateTime, (double importWh, double exportWh)> GridDeltas(
            IEnumerable<EnergyHistory> histories, TimeSpan? maxInterval = null)
        {
            var result = new Dictionary<DateTime, (double importWh, double exportWh)>();

            foreach (var interval in GridIntervals(histories))
            {
                if (maxInterval.HasValue && interval.End - interval.Start > maxInterval.Value)
                    continue;

                int quarters = Math.Max(1, (int)Math.Round((interval.End - interval.Start) / Quarter));

                for (int i = 0; i < quarters; i++)
                {
                    var time = interval.Start + i * Quarter;
                    result.TryGetValue(time, out var running);
                    result[time] = (running.importWh + interval.ImportWh / quarters, running.exportWh + interval.ExportWh / quarters);
                }
            }

            return result;
        }

        /// <summary>
        /// Every interval between two consecutive readings of the same meter, with its clamped
        /// import and export. The one place the meter registers are differenced.
        /// </summary>
        public static IEnumerable<GridInterval> GridIntervals(IEnumerable<EnergyHistory> histories)
        {
            foreach (var perMeter in histories.GroupBy(h => h.MeterId))
            {
                EnergyHistory? previous = null;

                foreach (var current in perMeter.OrderBy(h => h.Time))
                {
                    if (previous != null)
                    {
                        var (importWh, exportWh) = GridDelta(previous, current);
                        yield return new GridInterval(previous.Time, current.Time, importWh, exportWh);
                    }

                    previous = current;
                }
            }
        }

        /// <summary>
        /// One row per quarter: QuarterlyMeasurements has duplicates (see GetAsync), keep the highest Id.
        /// </summary>
        public static List<QuarterlyMeasurement> NewestPerQuarter(IEnumerable<QuarterlyMeasurement> rows)
            => rows
                .GroupBy(m => m.Time)
                .Select(g => g.OrderByDescending(m => m.Id).First())
                .OrderBy(m => m.Time)
                .ToList();

        // ── Assembly ─────────────────────────────────────────────────────────

        /// <summary>
        /// Every measured quarter in [start, end], one MeasurementView each.
        ///
        /// The spine is QuarterlyMeasurements, because that is the table with a row per quarter the
        /// system was actually running. A quarter without such a row carries no battery state, and
        /// including it would silently report a household that ran on nothing.
        /// </summary>
        public async Task<List<MeasurementView>> GetAsync(DateTime start, DateTime end)
        {
            // The four tables are independent: read them at the same time, each on its own context.
            // Task.Run because the SQLite provider does its work synchronously, so a plain call
            // would run the whole query before the next one even starts.
            var rowsTask = Task.Run(() => _measurementDataService.GetList(set =>
                Task.FromResult(set.Where(m => m.Time >= start && m.Time <= end).ToList())));
            var gridTask = Task.Run(() => GetGridByQuarterAsync(start, end));
            var solarTask = Task.Run(() => GetSolarByQuarterAsync(start, end));
            var consumptionTask = Task.Run(() => GetConsumptionByQuarterAsync(start, end));

            // One row per quarter, whatever the table holds. QuarterlyMeasurements is written by
            // two services (EnergyMonitorService creates it, BatteriesService updates it) and the
            // unique index on Time that migration RepairQuarterlyMeasurements created in raw SQL
            // is gone — a later EF table rebuild took it with it. The production database has 268
            // duplicate quarters as a result, and every one of them counted its battery energy and
            // its consumption twice. Keep the highest Id: that is the most recently written row.
            var measurements = NewestPerQuarter(await rowsTask);

            // Pricing needs the quarters, and runs while the other reads finish.
            var pricesTask = _calculationService.CalculateEnergyPricesBatchAsync(measurements.Select(m => m.Time));

            await Task.WhenAll(gridTask, solarTask, consumptionTask, pricesTask);

            var gridByTime = gridTask.Result;
            var solarByTime = solarTask.Result;
            var consumptionByTime = consumptionTask.Result;
            var prices = pricesTask.Result;

            return measurements.Select(m =>
            {
                gridByTime.TryGetValue(m.Time, out var grid);
                prices.TryGetValue(m.Time, out var price);

                bool hasConsumption = consumptionByTime.TryGetValue(m.Time, out double consumptionW);

                return new MeasurementView
                {
                    Time = m.Time,
                    BatteryPowerWatts = m.BatteryPowerWatts,
                    BatteryStateOfChargeWh = m.BatteryStateOfChargeWh,
                    BatteryMode = m.BatteryMode,
                    IsReliable = m.IsReliable,
                    PlannedRevenueEur = m.PlannedRevenueEur,
                    GridImportWh = grid.importWh,
                    GridExportWh = grid.exportWh,
                    SolarProductionKWh = solarByTime.TryGetValue(m.Time, out double kwh) ? kwh : 0.0,
                    ConsumptionAverageW = hasConsumption ? consumptionW : 0.0,
                    HasConsumption = hasConsumption,
                    BuyingPriceEur = price?.Buying ?? 0.0,
                    SellingPriceEur = price?.Selling ?? 0.0
                };
            }).ToList();
        }

        /// <summary>Grid import and export (Wh) of every quarter that starts in [start, end].</summary>
        /// <param name="maxInterval">When set, longer gaps in the readings are left out instead of spread.</param>
        public async Task<Dictionary<DateTime, (double importWh, double exportWh)>> GetGridByQuarterAsync(DateTime start, DateTime end, TimeSpan? maxInterval = null)
        {
            // One reading extra on both sides; "all data" (MinValue/MaxValue) has no room for that.
            var from = start > DateTime.MinValue + Quarter ? start - Quarter : start;
            var to = end < DateTime.MaxValue - Quarter ? end + Quarter : end;

            var histories = await _energyHistoryDataService.GetList(async set =>
                await Task.FromResult(set.Where(h => h.Time >= from && h.Time <= to).ToList()));

            return GridDeltas(histories, maxInterval)
                .Where(kv => kv.Key >= start && kv.Key <= end)
                .ToDictionary(kv => kv.Key, kv => kv.Value);
        }

        /// <summary>
        /// Solar production per quarter in kWh, summed over every inverter and provider — there is
        /// one InverterMeasurements row per inverter per quarter.
        /// </summary>
        public async Task<Dictionary<DateTime, double>> GetSolarByQuarterAsync(DateTime start, DateTime end)
        {
            var inverterMeasurements = await _inverterMeasurementDataService.GetList(async set =>
                await Task.FromResult(set.Where(m => m.Time >= start && m.Time <= end).ToList()));

            return inverterMeasurements
                .GroupBy(m => m.Time)
                .ToDictionary(g => g.Key, g => g.Sum(m => m.SolarProductionKWh));
        }

        /// <summary>
        /// Measured household load per quarter, in Watts averaged over that quarter — the unit
        /// Consumption.ConsumptionWh actually holds, whatever its name says. Rows that failed to
        /// measure are not stored at all, so a missing key means "unknown", not "zero".
        /// </summary>
        public async Task<Dictionary<DateTime, double>> GetConsumptionByQuarterAsync(DateTime start, DateTime end)
        {
            var consumption = await _consumptionDataService.GetList(async set =>
                await Task.FromResult(set.Where(c => c.Time >= start && c.Time <= end).ToList()));

            return consumption
                .GroupBy(c => c.Time)
                .ToDictionary(g => g.Key, g => g.Average(c => c.ConsumptionWh));
        }

        /// <summary>Total solar production in kWh over the period, straight from InverterMeasurements.</summary>
        public async Task<double> GetSolarProductionKWhAsync(DateTime start, DateTime end)
        {
            var solarByTime = await GetSolarByQuarterAsync(start, end);
            return solarByTime.Values.Sum();
        }

        // ── Period totals ────────────────────────────────────────────────────
        //
        // A total is summed over the table that owns the quantity, across the whole period — never
        // over the joined quarters. The join needs a QuarterlyMeasurements row on both sides, and
        // that table starts much later than the others: on the production database it begins
        // 2026-05-13 while Consumption goes back to 2025-07-06, so the statistics page reported
        // 1167 kWh of household use where the Consumption page showed 3389 kWh for the year. Both
        // numbers were right about their own window; only the join made them look inconsistent.
        //
        // Only genuinely combined figures — arbitrage value, self-consumed solar — need the join,
        // because they multiply one measurement by another.

        /// <summary>Grid import and export in kWh over the period, from the meter readings alone.</summary>
        public async Task<(double importKWh, double exportKWh)> GetGridTotalsAsync(DateTime start, DateTime end)
        {
            var deltas = await GetGridByQuarterAsync(start, end);

            return (deltas.Values.Sum(d => d.importWh) / 1000.0,
                    deltas.Values.Sum(d => d.exportWh) / 1000.0);
        }

        /// <summary>Measured household load over the period, from the Consumption table alone.</summary>
        public async Task<ConsumptionTotals> GetConsumptionTotalsAsync(DateTime start, DateTime end)
        {
            var byQuarter = await GetConsumptionByQuarterAsync(start, end);

            return new ConsumptionTotals
            {
                TotalKWh = byQuarter.Values.Sum(Units.QuarterKWh),
                MeasuredQuarters = byQuarter.Count,

                PeakDailyKWh = byQuarter
                    .GroupBy(kv => kv.Key.Date)
                    .Select(g => g.Sum(kv => Units.QuarterKWh(kv.Value)))
                    .DefaultIfEmpty(0.0)
                    .Max(),

                WeekdayKWh = byQuarter
                    .Where(kv => kv.Key.DayOfWeek != DayOfWeek.Saturday &&
                                 kv.Key.DayOfWeek != DayOfWeek.Sunday)
                    .Sum(kv => Units.QuarterKWh(kv.Value)),

                WeekendKWh = byQuarter
                    .Where(kv => kv.Key.DayOfWeek == DayOfWeek.Saturday ||
                                 kv.Key.DayOfWeek == DayOfWeek.Sunday)
                    .Sum(kv => Units.QuarterKWh(kv.Value))
            };
        }

        /// <summary>
        /// The span actually covered by measured data in the window, over every source together.
        /// Taking it from QuarterlyMeasurements alone shortened the reported period to the age of
        /// the battery telemetry and divided every daily average by the wrong number of days.
        /// </summary>
        public async Task<(DateTime? first, DateTime? last)> GetDataRangeAsync(DateTime start, DateTime end)
        {
            var times = new List<DateTime>();

            void Add(DateTime? t) { if (t.HasValue) times.Add(t.Value); }

            var consumption = await GetConsumptionByQuarterAsync(start, end);
            if (consumption.Count > 0) { Add(consumption.Keys.Min()); Add(consumption.Keys.Max()); }

            var solar = await GetSolarByQuarterAsync(start, end);
            if (solar.Count > 0) { Add(solar.Keys.Min()); Add(solar.Keys.Max()); }

            var histories = await _energyHistoryDataService.GetList(async set =>
                await Task.FromResult(set
                    .Where(h => h.Time >= start && h.Time <= end)
                    .ToList()));
            if (histories.Count > 0) { Add(histories.Min(h => h.Time)); Add(histories.Max(h => h.Time)); }

            var measurements = await _measurementDataService.GetList(async set =>
                await Task.FromResult(set
                    .Where(m => m.Time >= start && m.Time <= end)
                    .ToList()));
            if (measurements.Count > 0) { Add(measurements.Min(m => m.Time)); Add(measurements.Max(m => m.Time)); }

            if (times.Count == 0) return (null, null);

            return (times.Min(), times.Max());
        }

        /// <summary>Household load over a period, all of it from the Consumption table.</summary>
        public sealed class ConsumptionTotals
        {
            public double TotalKWh { get; init; }
            public int MeasuredQuarters { get; init; }
            public double PeakDailyKWh { get; init; }
            public double WeekdayKWh { get; init; }
            public double WeekendKWh { get; init; }
        }
    }
}
