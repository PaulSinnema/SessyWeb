using SessyController.Services.Items;
using SessyData.Model;
using SessyData.Services;
using SessyCommon;
using SessyCommon.Extensions;

namespace SessyController.Services
{
    /// <summary>One measured quarter: its energy flow and the battery export that earns the storage tax refund.</summary>
    public readonly record struct QuarterFlow(DateTime Time, EnergyFlow Flow, double RefundableKWh);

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
    /// This class loads and joins; every calculation on the result is EnergyCalculator's.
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
            // The refund needs the grid electricity already in store, so these two start before the window.
            var flowsStart = RunUpStart(start);
            var rowsTask = Task.Run(() => GetMeasurementRowsAsync(flowsStart, end));
            var gridTask = Task.Run(() => GetGridByQuarterAsync(flowsStart, end));
            var solarTask = Task.Run(() => GetSolarByQuarterAsync(start, end));
            var consumptionTask = Task.Run(() => GetConsumptionByQuarterAsync(start, end));

            // One row per quarter, whatever the table holds. QuarterlyMeasurements is written by
            // two services (EnergyMonitorService creates it, BatteriesService updates it) and the
            // unique index on Time that migration RepairQuarterlyMeasurements created in raw SQL
            // is gone — a later EF table rebuild took it with it. The production database has 268
            // duplicate quarters as a result, and every one of them counted its battery energy and
            // its consumption twice. Keep the highest Id: that is the most recently written row.
            var rows = NewestPerQuarter(await rowsTask);
            var measurements = rows.Where(m => m.Time >= start).ToList();

            // Pricing needs the quarters, and runs while the other reads finish.
            var pricesTask = _calculationService.CalculateEnergyPricesBatchAsync(measurements.Select(m => m.Time));

            await Task.WhenAll(gridTask, solarTask, consumptionTask, pricesTask);

            var gridByTime = gridTask.Result;
            var refundableByTime = BuildFlows(gridByTime, rows).ToDictionary(f => f.Time, f => f.RefundableKWh);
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
                    RefundableKWh = refundableByTime.GetValueOrDefault(m.Time),
                    SolarProductionKWh = solarByTime.TryGetValue(m.Time, out double kwh) ? kwh : 0.0,
                    ConsumptionAverageW = hasConsumption ? consumptionW : 0.0,
                    HasConsumption = hasConsumption,
                    BuyingPriceEur = price?.Buying ?? 0.0,
                    SellingPriceEur = price?.Selling ?? 0.0,
                    BatterySellingPriceEur = price?.BatterySelling ?? 0.0,
                    StorageTaxRefundEur = price?.StorageTaxRefund ?? 0.0
                };
            }).ToList();
        }

        /// <summary>How far before a window the battery's grid electricity is followed; long enough for a full cycle.</summary>
        private static readonly TimeSpan RunUp = TimeSpan.FromDays(2);

        private static DateTime RunUpStart(DateTime start) => start > DateTime.MinValue + RunUp ? start - RunUp : start;

        private Task<List<QuarterlyMeasurement>> GetMeasurementRowsAsync(DateTime start, DateTime end)
            => _measurementDataService.GetList(set => Task.FromResult(set.Where(m => m.Time >= start && m.Time <= end).ToList()));

        /// <summary>
        /// Every quarter with a meter reading in [start, end]: where its energy came from and went, and how
        /// much of the battery export earns the storage tax refund. Also covers the time before the battery
        /// measurements; the battery counts as idle there.
        /// </summary>
        /// <param name="maxInterval">When set, longer gaps in the readings are left out instead of spread.</param>
        public async Task<List<QuarterFlow>> GetFlowsAsync(DateTime start, DateTime end, TimeSpan? maxInterval = null)
        {
            var flowsStart = RunUpStart(start);
            var rowsTask = Task.Run(() => GetMeasurementRowsAsync(flowsStart, end));
            var gridTask = Task.Run(() => GetGridByQuarterAsync(flowsStart, end, maxInterval));

            await Task.WhenAll(rowsTask, gridTask);

            return BuildFlows(gridTask.Result, NewestPerQuarter(rowsTask.Result)).Where(f => f.Time >= start).ToList();
        }

        /// <summary>Joins meter and battery per quarter and follows the grid electricity in store through time.</summary>
        public static List<QuarterFlow> BuildFlows(
            IReadOnlyDictionary<DateTime, (double importWh, double exportWh)> grid, IEnumerable<QuarterlyMeasurement> measurements)
        {
            var batteryByTime = measurements.ToDictionary(m => m.Time);
            var flows = new List<QuarterFlow>(grid.Count);
            double gridStockKWh = 0.0;

            foreach (var (time, (importWh, exportWh)) in grid.OrderBy(kv => kv.Key))
            {
                batteryByTime.TryGetValue(time, out var battery);

                var flow = EnergyCalculator.FromMeter(importWh / 1000.0, exportWh / 1000.0,
                    battery?.BatteryChargedKWh ?? 0.0, battery?.BatteryDischargedKWh ?? 0.0);
                double refundableKWh = EnergyCalculator.Refundable(ref gridStockKWh, flow, 1.0, 1.0);

                // The measured charge takes care of the losses: there is never more grid electricity than that.
                if (battery?.BatteryStateOfChargeWh > 0.0)
                    gridStockKWh = Math.Min(gridStockKWh, battery.BatteryStateOfChargeWh / 1000.0);

                flows.Add(new QuarterFlow(time, flow, refundableKWh));
            }

            return flows;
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

            return EnergyCalculator.GridDeltas(histories, maxInterval)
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

            return EnergyCalculator.SolarByQuarter(inverterMeasurements);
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
                .GroupBy(c => c.Time.DateFloorQuarter())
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
