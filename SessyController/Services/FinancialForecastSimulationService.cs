using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using SessyCommon.Configurations;
using SessyCommon.Extensions;
using SessyCommon.Services;
using SessyController.Services.Items;
using SessyController.Services.Optimization;
using SessyController.Services.Optimization.Strategies;
using SessyData.Model;
using SessyData.Services;
using SessyCommon;

namespace SessyController.Services
{
    /// <summary>Outcome of a yearly replay, as the Statistics page reads it.</summary>
    public sealed record FinancialForecastSimulation(DateTime CalculatedAt, int Days, FinancialForecast Forecast);

    /// <summary>
    /// Replays the last 12 full months through the real planner with next year's tariffs: measured
    /// house load, solar, temperature and market prices, one 48-hour solve per day (the first 24 hours
    /// kept), SOC carried from day to day. The grid flows that plan implies are priced like the other
    /// forecast columns. Runs in the background when the newest stored replay is a week old or there
    /// is none, or a few minutes after a tariff change (RequestRecalculation), and stores one row per run in FinancialForecastReplays; the Statistics page only reads
    /// the newest row.
    /// </summary>
    public class FinancialForecastSimulationService : BackgroundService
    {

        /// <summary>At most one replay per week.</summary>
        private static readonly TimeSpan RecalculateAfter = TimeSpan.FromDays(7);

        /// <summary>Quiet time after the last tariff change, so a series of edits costs one replay.</summary>
        public static readonly TimeSpan SettleTime = TimeSpan.FromMinutes(5);

        private readonly SemaphoreSlim _wake = new(0, 1);
        private readonly object _lock = new();
        private DateTime? _changedAt; // newest tariff change not yet replayed

        private readonly IServiceScope _scope;
        private readonly LoggingService<FinancialForecastSimulationService> _logger;
        private readonly TimeZoneService _timeZoneService;
        private readonly SettingsService _settingsService;
        private readonly FinancialForecastReplayDataService _replayDataService;

        public FinancialForecastSimulation? Result { get; private set; }

        /// <summary>Days done in the running replay, or null when idle.</summary>
        public int? ProgressDays { get; private set; }

        /// <summary>A tariff change is waiting for its replay.</summary>
        public bool RecalculationPending { get { lock (_lock) return _changedAt != null; } }

        /// <summary>Taxes, contracts or supplier terms changed: replay once the edits have settled.</summary>
        public void RequestRecalculation()
        {
            lock (_lock) _changedAt = _timeZoneService.Now;
            if (_wake.CurrentCount == 0) _wake.Release();
        }

        /// <summary>Time until the next replay is due; zero = now. Weekly, or SettleTime after a change, whichever is first.</summary>
        public static TimeSpan DueIn(DateTime now, DateTime? calculatedAt, DateTime? changedAt)
        {
            if (calculatedAt == null) return TimeSpan.Zero;
            var due = calculatedAt.Value + RecalculateAfter;
            if (changedAt != null && changedAt.Value + SettleTime < due) due = changedAt.Value + SettleTime;
            var wait = due - now;
            return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
        }

        public FinancialForecastSimulationService(
            IServiceScopeFactory scopeFactory,
            LoggingService<FinancialForecastSimulationService> logger,
            TimeZoneService timeZoneService,
            SettingsService settingsService,
            FinancialForecastReplayDataService replayDataService)
        {
            _scope = scopeFactory.CreateScope();
            _logger = logger;
            _timeZoneService = timeZoneService;
            _settingsService = settingsService;
            _replayDataService = replayDataService;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await _settingsService.WaitForReadyAsync().ConfigureAwait(false);

            while (!stoppingToken.IsCancellationRequested)
            {
                var wait = TimeSpan.FromHours(1);
                try
                {
                    // Inside the loop so a failed read is retried an hour later instead of stopping the service.
                    if (Result == null)
                    {
                        var latest = await _replayDataService.GetLatestAsync().ConfigureAwait(false);
                        Result = latest == null ? null : ToSimulation(latest);
                    }

                    DateTime? changedAt;
                    lock (_lock) changedAt = _changedAt;
                    var due = DueIn(_timeZoneService.Now, Result?.CalculatedAt, changedAt);

                    if (due == TimeSpan.Zero)
                    {
                        var before = Result?.CalculatedAt;
                        await RunAsync(stoppingToken).ConfigureAwait(false);

                        // A change made during the run stays pending and gets its own replay.
                        lock (_lock) if (_changedAt == changedAt) _changedAt = null;

                        if (Result?.CalculatedAt != before) wait = TimeSpan.Zero; // re-evaluate at once
                    }
                    else if (due < wait)
                    {
                        wait = due;
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError($"Financial forecast simulation failed: {ex.ToDetailedString()}");
                }
                finally
                {
                    ProgressDays = null;
                }

                if (wait == TimeSpan.Zero) continue;

                try
                {
                    // Woken early by RequestRecalculation.
                    await _wake.WaitAsync(wait, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        private async Task RunAsync(CancellationToken ct)
        {
            var sp = _scope.ServiceProvider;
            var now = _timeZoneService.Now;
            var to = now.MonthStart();
            var from = to.AddYears(-1);
            var sw = System.Diagnostics.Stopwatch.StartNew();

            // ── Tariffs of next year ──────────────────────────────────────────
            var tariffs = await sp.GetRequiredService<TariffTimelineService>().LoadAsync().ConfigureAwait(false);


            var nextYearStart = new DateTime(now.Year + 1, 1, 1);
            var tx = tariffs.TaxesAt(nextYearStart);
            var supplier = tariffs.TermsAt(nextYearStart);
            if (tx == null) return;

            // ── Measured inputs ───────────────────────────────────────────────
            var horizonEnd = to.AddDays(1);
            var prices = (await sp.GetRequiredService<EPEXPricesDataService>().GetList(async set =>
                    await Task.FromResult(set.Where(p => p.Time >= from && p.Time < horizonEnd && p.Price.HasValue).ToList())).ConfigureAwait(false))
                .FirstPer(p => p.Time, p => p.Price!.Value);

            var consumption = (await sp.GetRequiredService<ConsumptionDataService>().GetList(async set =>
                    await Task.FromResult(set.Where(c => c.Time >= from && c.Time < horizonEnd).ToList())).ConfigureAwait(false))
                .GroupBy(c => c.Time.DateFloorQuarter())
                .ToDictionary(g => g.Key, g => (Watts: g.Average(c => c.ConsumptionWh), TempC: g.Average(c => c.Temperature)));

            var solarKWh = (await sp.GetRequiredService<InverterMeasurementDataService>().GetList(async set =>
                    await Task.FromResult(set.Where(m => m.Time >= from && m.Time < horizonEnd).ToList())).ConfigureAwait(false))
                .GroupBy(m => m.Time.DateFloorQuarter())
                .ToDictionary(g => g.Key, g => g.Sum(m => m.SolarProductionKWh));

            // ── Battery as the planner sees it now ────────────────────────────
            var cfg = sp.GetRequiredService<IOptionsMonitor<SessyBatteryConfig>>().CurrentValue;
            var throttle = sp.GetRequiredService<ThrottleAnalysisService>();
            var efficiencyService = sp.GetRequiredService<BatteryEfficiencyService>();
            double capKWh = sp.GetRequiredService<BatteryContainer>().GetTotalCapacity() / 1000.0;
            if (capKWh <= 0.0) return;

            double maxChargeKW = cfg.TotalRawChargingCapacity / 1000.0;
            double maxDischargeKW = cfg.TotalRawDischargingCapacity / 1000.0;
            var (chargeEff, dischargeEff) = await efficiencyService.GetEfficienciesAsync().ConfigureAwait(false);
            var efficiency = await efficiencyService.GetEfficiencyCurveAsync().ConfigureAwait(false);
            var taper = await throttle.GetChargeTaperAsync().ConfigureAwait(false);
            var dischargeCapability = await throttle.GetDischargeCapabilityAsync(cfg.TotalRawDischargingCapacity).ConfigureAwait(false);
            var floor = await throttle.GetChargeCapabilityFloorAsync(cfg.TotalRawChargingCapacity).ConfigureAwait(false);
            var chargeCapability = await throttle.GetChargeCapabilityAsync(cfg.TotalRawChargingCapacity).ConfigureAwait(false);

            var settings = _settingsService.Current;
            double fallback = PowerLimits.FallbackRatio(settings.ThrottleFallbackPct);
            double baseChargeKW = PowerLimits.BaseChargeKW(maxChargeKW, taper, fallback);
            double baseDischargeKW = PowerLimits.BaseDischargeKW(maxDischargeKW, dischargeCapability, fallback);
            double minSocKWh = capKWh * Math.Clamp(settings.FixedNightReservePct, 0.0, 100.0) / 100.0;

            double replacementCost = await sp.GetRequiredService<ReplacementCostService>().GetReplacementCostAsync().ConfigureAwait(false);
            if (replacementCost <= 0.0)
                replacementCost = Math.Max(0.0, (await sp.GetRequiredService<ChargeCostBasisService>().GetSnapshotAsync().ConfigureAwait(false)).AverageCostBasisEur);

            var opt = new SessyOptions(
                QuarterMinutes: 15,
                CycleCostEurPerKWh: _settingsService.CycleCost,
                FutureValueDiscountPerHour: settings.FutureValueDiscountPerHour,
                ReservationPriceEurPerKWh: replacementCost,
                AllowCarryForward: settings.CarryForwardEnabled,
                AllowShift: settings.ShiftDischargeEnabled);

            var strategy = GreedyStrategy.For(settings.Strategy);

            double socKWh = minSocKWh;
            var flows = new List<GridFlow>();
            int days = 0;

            for (var day = from; day < to; day = day.AddDays(1))
            {
                ct.ThrowIfCancellationRequested();

                // 48-hour horizon like the live planner; only the first day is kept.
                var points = new List<PricePoint>();
                var netLoads = new List<double>();
                var marketPrices = new List<double>();
                var daylights = new List<bool>();

                for (var t = day; t < day.AddDays(2) && t < horizonEnd; t = t.AddMinutes(15))
                {
                    double? p = PriceAt(prices, t);
                    if (!p.HasValue) break;

                    // Missing load: the quarter is unknown, take the day's average rather than zero.
                    var load = consumption.TryGetValue(t, out var c) ? c : DayAverage(consumption, t);
                    double netLoadWh = load.Watts * Units.QuarterHours - solarKWh.GetValueOrDefault(t) * 1000.0;

                    bool daylight = _timeZoneService.GetSunlightLevel(t, settings.Latitude, settings.Longitude) == SolCalc.Data.SunlightLevel.Daylight;
                    var quarterPrices = EnergyPriceCalculator.Prices(tx, supplier, p.Value, daylight);


                    points.Add(new PricePoint(t, quarterPrices.Buying, quarterPrices.Selling, netLoadWh, netLoadWh < 0.0 ? -netLoadWh : 0.0,
                        MaxChargeKW: baseChargeKW < maxChargeKW ? baseChargeKW : null,
                        MaxDischargeKW: baseDischargeKW < maxDischargeKW ? baseDischargeKW : null,
                        TemperatureC: load.TempC, Temperature48hC: load.TempC,
                        BatterySellEurPerKWh: quarterPrices.BatterySelling,
                        StorageTaxRefundEurPerKWh: quarterPrices.StorageTaxRefund));
                    netLoads.Add(netLoadWh);
                    marketPrices.Add(p.Value);
                    daylights.Add(daylight);
                }

                if (points.Count < 96) continue;   // incomplete day (missing prices)

                var spec = new BatterySpec(capKWh, socKWh, maxChargeKW, maxDischargeKW, chargeEff, dischargeEff,
                    ChargeTaper: taper, Efficiency: efficiency, DischargeCapability: dischargeCapability,
                    ChargeFloor: floor, ChargeCapability: chargeCapability);
                var bounds = points.Select(p => new SocBound(p.Start, minSocKWh, capKWh)).ToList();

                var result = await strategy.SolveAsync(new SolveContext(points, spec, opt, bounds)).ConfigureAwait(false);
                if (result == null || result.Plan.Count < 96) continue;

                for (int i = 0; i < 96; i++)
                {
                    var step = result.Plan[i];
                    double gridWh = netLoads[i] + (step.ChargeKW - step.DischargeKW) * Units.QuarterHours * 1000.0;
                    flows.Add(new GridFlow(step.Start, Math.Max(0.0, gridWh) / 1000.0, Math.Max(0.0, -gridWh) / 1000.0, marketPrices[i], daylights[i],
                        step.ChargeKW * Units.QuarterHours, step.DischargeKW * Units.QuarterHours));
                }

                socKWh = Math.Clamp(result.Plan[95].SocEndKWh, 0.0, capKWh);
                days++;
                ProgressDays = days;

                // Let the live services breathe between days.
                await Task.Yield();
            }

            if (days == 0) return;

            var forecast = FinancialForecastService.Calculate($"{nextYearStart.Year}, planner replay",
                nextYearStart, nextYearStart.AddYears(1), flows, _ => tx, _ => supplier);

            var row = ToRow(_timeZoneService.Now, days, forecast);
            await _replayDataService.AddRange([row]).ConfigureAwait(false);
            Result = ToSimulation(row);

            _logger.LogWarning($"Financial forecast simulation: {days} days in {sw.Elapsed.TotalSeconds:F0} s, " +
                               $"import {forecast.ImportKWh:F0} kWh, export {forecast.ExportKWh:F0} kWh, total €{forecast.TotalEur:F0}.");
        }

        private static double? PriceAt(Dictionary<DateTime, double> prices, DateTime t)
        {
            if (prices.TryGetValue(t, out var p)) return p;
            if (prices.TryGetValue(new DateTime(t.Year, t.Month, t.Day, t.Hour, 0, 0), out var ph)) return ph;
            return null;
        }

        private static (double Watts, double TempC) DayAverage(Dictionary<DateTime, (double Watts, double TempC)> consumption, DateTime t)
        {
            var sameDay = consumption.Where(kv => kv.Key.Date == t.Date).Select(kv => kv.Value).ToList();
            if (sameDay.Count == 0) return (consumption.Count > 0 ? consumption.Values.Average(v => v.Watts) : 0.0, ChargeTaper.RefTemperatureC);
            return (sameDay.Average(v => v.Watts), sameDay.Average(v => v.TempC));
        }

        private static FinancialForecastReplay ToRow(DateTime calculatedAt, int days, FinancialForecast f) => new()
        {
            CalculatedAt = calculatedAt,
            Days = days,
            Label = f.Label,
            From = f.From,
            To = f.To,
            Netting = f.Netting,
            ImportKWh = f.ImportKWh,
            ExportKWh = f.ExportKWh,
            ImportCostEur = f.ImportCostEur,
            ExportRevenueEur = f.ExportRevenueEur,
            EnergyTaxEur = f.EnergyTaxEur,
            FixedCostsEur = f.FixedCostsEur,
            TaxReductionEur = f.TaxReductionEur,
            StorageTaxRefundEur = f.StorageTaxRefundEur
        };

        private static FinancialForecastSimulation ToSimulation(FinancialForecastReplay r) =>
            new(r.CalculatedAt, r.Days, new FinancialForecast(r.Label, r.From, r.To, r.Netting,
                r.ImportKWh, r.ExportKWh, r.ImportCostEur, r.ExportRevenueEur, r.EnergyTaxEur, r.FixedCostsEur, r.TaxReductionEur, r.StorageTaxRefundEur));

        public override void Dispose()
        {
            _scope.Dispose();
            base.Dispose();
        }
    }
}
