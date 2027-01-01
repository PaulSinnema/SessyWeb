using Microsoft.Extensions.Options;
using SessyCommon.Configurations;
using SessyCommon.Enums;
using SessyCommon.Services;
using SessyController.Interfaces;
using SessyController.Services.Items;
using SessyController.Services.StateMachine;
using SessyController.Services.Statistics;
using SessyData.Model;
using SessyData.Services;
using System.Text.RegularExpressions;
using static SessyController.Services.Items.ChargingModes;
using SessyCommon;
using SessyCommon.Extensions;

namespace SessyController.Services
{
    /// <summary>
    /// Calculates energy and financial statistics for a given period.
    /// Uses QuarterlyMeasurement as the single source of truth.
    ///
    /// Unit conventions:
    ///   QuarterlyMeasurement.GridImportWh/GridExportWh  — Wh per quarter → / 1000 for kWh
    ///   InverterMeasurement.SolarProductionKWh          — kWh per quarter (source of truth)
    ///   SolarData.GlobalRadiation                          — W/m² per hour (KNMI)
    ///   QuarterlyMeasurement.BatteryPowerWatts           — Watts; negative=charging, positive=discharging
    ///   QuarterlyMeasurement.BatteryStateOfChargeWh      — Wh
    /// </summary>
    public class EnergyStatisticsService : IDisposable
    {
        private readonly QuarterlyMeasurementDataService _measurementDataService;
        private readonly InvestmentDataService _investmentDataService;
        private readonly EnergyHistoryDataService _energyHistoryDataService;
        private readonly EPEXPricesDataService _epexDataService;
        private readonly InvestmentGroupDataService _groupService;
        private readonly TimeZoneService _timeZoneService;
        private HeatPumpConfig _heatPumpConfig;
        private Settings _settingsConfig;
        private readonly SettingsService _settingsService;
        private PowerSystemsConfig _powerSystemsConfig;
        private readonly IGasPriceService _epexPricesService;
        private readonly IGasPricesDataService _gasPricesDataService;
        private readonly ConsumptionDataService _consumptionDataService;
        private readonly ICalculationService _calculationService;
        private readonly IBatteryContainer _batteryContainer;
        private readonly IMilpService _milpService;
        private readonly HardwareStatusService _hardwareStatusService;
        private readonly PlanVsActualService _planVsActualService;
        // InverterMeasurements is no longer read here — solar comes through QuarterlyFactsService.
        private readonly SolarDataService _solarDataDataService;
        private readonly QuarterlyFactsService _quarterlyFactsService;
        private readonly LoggingService<EnergyStatisticsService> _logger;

        // Convenience property: total battery capacity in kWh from BatteryContainer.
        private double BatteryCapacityKWh => _batteryContainer.GetTotalCapacity() / 1000.0;

        // Category name constants for per-component savings routing.
        public EnergyStatisticsService(QuarterlyMeasurementDataService measurementDataService,
                                       InvestmentDataService investmentDataService,
                                       EnergyHistoryDataService energyHistoryDataService,
                                       EPEXPricesDataService epexDataService,
                                       InvestmentGroupDataService groupService,
                                       TimeZoneService timeZoneService,
                                       IOptionsMonitor<HeatPumpConfig> heatPumpConfigMonitor,
                                       SettingsService settingsService,
                                       IOptionsMonitor<PowerSystemsConfig> powerSystemsConfigMonitor,
                                       IGasPriceService epexPricesService,
                                       IGasPricesDataService gasPricesDataService,
                                       ConsumptionDataService consumptionDataService,
                                       ICalculationService calculationService,
                                       IBatteryContainer batteryContainer,
                                       IMilpService milpService,
                                       HardwareStatusService hardwareStatusService,
                                       PlanVsActualService planVsActualService,
                                       SolarDataService solarDataDataService,
                                       QuarterlyFactsService quarterlyFactsService,
                                       LoggingService<EnergyStatisticsService> logger)
        {
            _quarterlyFactsService = quarterlyFactsService;
            _logger = logger;
            _measurementDataService = measurementDataService;
            _investmentDataService = investmentDataService;
            _energyHistoryDataService = energyHistoryDataService;
            _epexDataService = epexDataService;
            _groupService = groupService;
            _timeZoneService = timeZoneService;
            _settingsConfig = settingsService.Current;
            _settingsService = settingsService;
            settingsService.SettingsChanged += (s, _) => _settingsConfig = s;

            // IOptionsMonitor, not IOptions: appsettings.json is watched and re-read while the app
            // runs, and IOptions hands out a value frozen at first resolution. A HeatPumpConfig
            // section added or removed then reached every other service but not the figures here,
            // where it silently changes the payback period until the next restart.
            _heatPumpConfig = heatPumpConfigMonitor.CurrentValue;
            _powerSystemsConfig = powerSystemsConfigMonitor.CurrentValue;

            // OnChange returns null when the source cannot be watched (and on a mock in tests).
            Subscribe(heatPumpConfigMonitor.OnChange(config =>
            {
                _heatPumpConfig = config;
                OnConfigurationChanged();
            }));

            Subscribe(powerSystemsConfigMonitor.OnChange(config =>
            {
                _powerSystemsConfig = config;
                OnConfigurationChanged();
            }));

            void Subscribe(IDisposable? subscription)
            {
                if (subscription != null)
                    _configSubscriptions.Add(subscription);
            }
            _epexPricesService = epexPricesService;
            _gasPricesDataService = gasPricesDataService;
            _consumptionDataService = consumptionDataService;
            _calculationService = calculationService;
            _batteryContainer = batteryContainer;
            _milpService = milpService;
            _hardwareStatusService = hardwareStatusService;
            _planVsActualService = planVsActualService;
            _solarDataDataService = solarDataDataService;
        }

        // ── Configuration reload ─────────────────────────────────────────────

        private readonly List<IDisposable> _configSubscriptions = new();

        /// <summary>
        /// Raised after appsettings.json changed, so an open Statistics page
        /// can rebuild instead of showing figures from the previous configuration.
        /// </summary>
        public event Action? ConfigurationChanged;

        private DateTime _lastConfigChange = DateTime.MinValue;

        /// <summary>
        /// File watchers report a single save more than once, and a rebuild here walks the history
        /// month by month, so changes closer together than this are treated as one.
        /// </summary>
        private static readonly TimeSpan ConfigChangeDebounce = TimeSpan.FromSeconds(2);

        private void OnConfigurationChanged()
        {
            var now = _timeZoneService.Now;

            if (now - _lastConfigChange < ConfigChangeDebounce) return;

            _lastConfigChange = now;

            ConfigurationChanged?.Invoke();
        }

        public void Dispose()
        {
            foreach (var subscription in _configSubscriptions)
                subscription.Dispose();

            _configSubscriptions.Clear();
        }

        /// <summary>
        /// Returns the effective gas price in EUR/m³ for savings calculations.
        /// Priority:
        /// 1. Historical average all-in price from GasPrices table (most stable)
        /// 2. Live price from EPEXPricesService (today's value, all-in)
        /// 3. Configured fallback from HeatPumpConfig (appsettings.json)
        /// </summary>
        private async Task<(double price, string source, object[] args)> GetEffectiveGasPriceAsync()
        {
            // Try heating-degree-day weighted historical average — most accurate.
            // Colder days (more heating demand) carry more weight in the average,
            // reflecting actual gas consumption patterns.
            var consumptionData = await _consumptionDataService.GetList(async set =>
                await Task.FromResult(set.ToList()));

            double? avgMarketPrice = consumptionData.Any()
                ? await _gasPricesDataService.GetHeatingWeightedAverageMarketPriceAsync(consumptionData)
                : await _gasPricesDataService.GetAverageMarketPriceAsync();

            if (avgMarketPrice.HasValue)
            {
                // Apply current taxes to the weighted average market price.
                double? allInAvg = await _calculationService.CalculateGasPriceAsync(avgMarketPrice.Value);
                double price = allInAvg ?? avgMarketPrice.Value;
                int days = (await _gasPricesDataService.GetAllAsync()).Count;
                // Format and arguments apart, so the page can show the text in its own language.
                return (price, "Heating-degree-day weighted average of {0} days: market avg={1:F4} EUR/m³, all-in={2:F4} EUR/m³ (incl. energy tax + VAT)",
                        new object[] { days, avgMarketPrice.Value, price });
            }

            // Fall back to today's live price.
            if (_epexPricesService.CurrentGasPriceEurPerM3.HasValue)
            {
                double price = _epexPricesService.CurrentGasPriceEurPerM3.Value;
                return (price, "Live TTF day-ahead via Enever.nl, all-in incl. energy tax + VAT", Array.Empty<object>());
            }

            // Last resort: configured value.
            return (_heatPumpConfig.GasPriceEurPerM3,
                    "Configured fallback (no live feed or history available — add Enever:Token to appsettings.json): € {0:F4}/m³",
                    new object[] { _heatPumpConfig.GasPriceEurPerM3 });
        }

        /// <summary>
        /// Calculates comprehensive energy statistics for the given period.
        /// When StatisticsFromDate is configured, the start date is clamped to that date.
        /// Only complete days are included: the first and last day are excluded when
        /// they contain no data from 00:00 to 23:45, avoiding distorted averages.
        /// </summary>
        public async Task<EnergyStatistics> GetEnergyStatisticsAsync(DateTime start, DateTime end)
        {
            // Settings.StatisticsFromDate cuts off everything before it, whatever period was asked
            // for. That is deliberate — data from before the installation is not comparable — but
            // it was invisible: asking for 2026 quietly gave March onwards, and the resulting total
            // looked like an error next to the Consumption page, which does not clamp.
            bool clamped = false;

            if (_settingsConfig.StatisticsFromDate.HasValue)
            {
                var fromDate = _settingsConfig.StatisticsFromDate.Value;
                if (start == DateTime.MinValue || start < fromDate)
                {
                    clamped = start != fromDate;
                    start = fromDate;
                }
            }

            // The window is the span every source together covers, not the span of one of them.
            // Taking it from the battery telemetry alone cut the period back to the age of that
            // table — on the production database 2026-05-13, while consumption goes back to
            // 2025-07-06 — so the page reported a fraction of the household use the Consumption
            // page showed for the same year.
            var (firstData, lastData) = await _quarterlyFactsService.GetDataRangeAsync(start, end);

            var windowStart = firstData ?? start;
            var windowEnd = lastData ?? end;

            // Exclude incomplete first and last days: a day is complete when it runs from 00:00
            // through 23:45, and a partial one distorts every daily average. Only applied while a
            // complete day is left over.
            if (firstData.HasValue && lastData.HasValue)
            {
                if (windowStart.TimeOfDay > TimeSpan.Zero && windowStart.Date.AddDays(1) <= windowEnd)
                    windowStart = windowStart.Date.AddDays(1);

                if (windowEnd.TimeOfDay < new TimeSpan(23, 45, 0) && windowEnd.Date > windowStart)
                    windowEnd = windowEnd.Date.AddTicks(-1);
            }

            var measurements = await GetMeasurementsAsync(windowStart, windowEnd);

            var stats = new EnergyStatistics
            {
                PeriodStart = start,
                PeriodEnd = end,
                ActualDataStart = windowStart,
                ActualDataEnd = windowEnd,
                ClampedByStatisticsFromDate = clamped,
            };

            // Each total is summed over the table that owns the quantity, across the whole window.
            // Only the combined figures below — self-consumed solar, the financial ones — use the
            // joined quarters, because they multiply one measurement by another.
            var (importKWh, exportKWh) = await _quarterlyFactsService.GetGridTotalsAsync(windowStart, windowEnd);
            stats.TotalGridImportKWh = importKWh;
            stats.TotalGridExportKWh = exportKWh;

            stats.TotalSolarProductionKWh = await _quarterlyFactsService
                .GetSolarProductionKWhAsync(windowStart, windowEnd);

            await CalculateSolarStatsAsync(measurements, stats);
            await CalculateConsumptionStatsAsync(windowStart, windowEnd, measurements.Count, stats);
            CalculateBatteryStats(measurements, stats);
            await CalculateSelfConsumedSolarAsync(measurements, stats);
            CalculateFinancialStats(measurements, stats);

            return stats;
        }

        public async Task<List<MonthlyTrend>> GetMonthlyTrendsAsync(DateTime start, DateTime end)
        {
            var trends = new List<MonthlyTrend>();

            var clampedStart = start == DateTime.MinValue ? await GetEarliestDataDateAsync() : start;
            var clampedEnd = end == DateTime.MaxValue ? _timeZoneService.Now : end;

            var current = clampedStart.MonthStart();

            while (current <= clampedEnd)
            {
                var monthEnd = current.AddMonths(1).AddTicks(-1);
                var periodEnd = monthEnd > clampedEnd ? clampedEnd : monthEnd;

                var stats = await GetEnergyStatisticsAsync(current, periodEnd);

                trends.Add(new MonthlyTrend
                {
                    Year = current.Year,
                    Month = current.Month,
                    SolarProductionKWh = stats.TotalSolarProductionKWh,
                    ConsumptionKWh = stats.TotalConsumptionKWh,
                    GridImportKWh = stats.TotalGridImportKWh,
                    GridExportKWh = stats.TotalGridExportKWh,
                    SavingsEur = stats.TotalSavingsEur,
                    ArbitrageProfitEur = stats.ArbitrageProfitEur,
                    SelfSufficiencyPct = stats.SelfSufficiencyPct,
                    SelfConsumptionPct = stats.SelfConsumptionPct,
                    BatteryCycles = stats.BatteryCycles
                });

                current = current.AddMonths(1);
            }

            return trends;
        }

        /// Returns per-day planned vs realized arbitrage profit for the given period.
        /// Only days with at least one QuarterlyMeasurement are included.
        /// </summary>
        public async Task<List<DailyArbitrageTrend>> GetDailyArbitrageTrendsAsync(DateTime start, DateTime end)
        {
            var clampedStart = start == DateTime.MinValue ? _timeZoneService.Now.AddDays(-30) : start;
            var clampedEnd = end == DateTime.MaxValue ? _timeZoneService.Now : end;

            var measurements = await GetMeasurementsAsync(clampedStart, clampedEnd);

            return measurements
                .GroupBy(m => m.Time.Date)
                .OrderBy(g => g.Key)
                .Select(g =>
                {
                    // Realized arbitrage: self-consumed discharge valued at avoided buy
                    // price, exported discharge at sell price, minus charge cost.
                    double realized = g.Sum(m => m.ArbitrageValueEur);

                    double planned = g.Sum(m => m.PlannedRevenueEur);

                    return new DailyArbitrageTrend
                    {
                        Date = g.Key,
                        RealizedEur = Math.Round(realized, 4),
                        PlannedEur = Math.Round(planned, 4)
                    };
                })
                .Where(d => d.PlannedEur != 0 || d.RealizedEur != 0)
                .ToList();
        }

        /// <summary>Lifetime return on investment, the same figures the Statistics dashboard shows.</summary>
        public async Task<InvestmentStatistics> GetInvestmentStatisticsAsync()
        {
            var now = _timeZoneService.Now;
            var heatPump = await GetHeatPumpStatisticsAsync();
            var dataStart = await GetEarliestDataDateAsync();
            double energySystemAnnualSavings = await GetAnnualSystemSavingsAsync(now);

            return await BuildInvestmentStatisticsAsync(now, dataStart, energySystemAnnualSavings, heatPump.NetAnnualSavingsEur);
        }

        /// <summary>
        /// ROI over all investments. Solar and storage share the energy-system savings by their part of
        /// the combined net investment; the heat pump gets its own savings; anything else its manual estimate.
        /// </summary>
        private async Task<InvestmentStatistics> BuildInvestmentStatisticsAsync(DateTime now, DateTime dataStart,
            double energySystemAnnualSavings, double heatPumpAnnualSavings)
        {
            var investments = await _investmentDataService.GetList(async set =>
                await Task.FromResult(set.ToList()));

            var groups = await _groupService.GetList(async set =>
                await Task.FromResult(set.ToList()));

            var groupCategoryById = groups.ToDictionary(g => g.Id, g => g.Category);

            InvestmentCategory GetCategory(Investment inv) =>
                inv.InvestmentGroupId.HasValue && groupCategoryById.TryGetValue(inv.InvestmentGroupId.Value, out var cat)
                    ? cat : InvestmentCategory.Other;

            static int MonthsSince(DateTime from, DateTime to) => (to.Year - from.Year) * 12 + (to.Month - from.Month);

            double totalAnnualSavings = energySystemAnnualSavings + heatPumpAnnualSavings;
            double totalNetInvestment = investments.Sum(i => i.NetAmountEur);
            var earliestPurchase = investments.Any() ? investments.Min(i => i.PurchaseDate) : now;

            double totalSystemNet = investments
                .Where(i => GetCategory(i) is InvestmentCategory.Solar or InvestmentCategory.Storage)
                .Sum(i => i.NetAmountEur);

            double SystemShare(Investment inv) => totalSystemNet > 0 ? inv.NetAmountEur / totalSystemNet : 1.0;

            // Realized savings: per component, annual savings prorated by months since install.
            double realizedSavings = investments.Sum(inv => GetCategory(inv) switch
            {
                InvestmentCategory.Solar or InvestmentCategory.Storage =>
                    energySystemAnnualSavings / 12.0 * MonthsSince(inv.PurchaseDate, now) * (totalNetInvestment > 0 ? SystemShare(inv) : 1.0),
                InvestmentCategory.HeatPump => heatPumpAnnualSavings / 12.0 * MonthsSince(inv.PurchaseDate, now),
                _ => 0.0
            });

            var componentBreakdown = investments.Select(inv =>
            {
                var cat = GetCategory(inv);

                return new InvestmentCategoryStats
                {
                    Category = inv.Description,
                    Kind = cat,
                    TotalAmountEur = inv.AmountEur,
                    TotalSubsidyEur = inv.SubsidyEur,
                    ExpectedLifetimeYears = inv.ExpectedLifetimeYears,
                    InstallationDate = inv.PurchaseDate,
                    MonthsSinceInstallation = MonthsSince(inv.PurchaseDate, now),
                    AnnualSavingsEur = cat switch
                    {
                        InvestmentCategory.Solar or InvestmentCategory.Storage => energySystemAnnualSavings * SystemShare(inv),
                        InvestmentCategory.HeatPump => heatPumpAnnualSavings,
                        _ => inv.EstimatedAnnualSavingsEur
                    },
                    SavingsSource = cat switch
                    {
                        InvestmentCategory.Solar or InvestmentCategory.Storage =>
                            "Energy system savings (solar + battery combined, prorated by investment share)",
                        InvestmentCategory.HeatPump =>
                            $"{_heatPumpConfig.AnnualGasConsumptionM3} m³ × €{_cachedEffectiveGasPrice:F4}/m³ + €{_heatPumpConfig.GasStandingChargeEurPerYear} vastrecht - {_heatPumpConfig.AnnualElectricityConsumptionKWh} kWh × €{_heatPumpConfig.EffectiveElectricityPriceEurPerKWh:F2}/kWh elektra",
                        _ => inv.SavingsDescription ?? "Manual estimate"
                    }
                };
            }).OrderByDescending(c => c.NetAmountEur).ToList();

            return new InvestmentStatistics
            {
                PeriodStart = earliestPurchase,
                PeriodEnd = now,
                DataAvailableFrom = dataStart,
                TotalNetInvestmentEur = totalNetInvestment,
                TotalRealizedSavingsEur = realizedSavings,
                // Extrapolated from the earliest purchase with the annual savings.
                ProjectedTotalSavingsEur = totalAnnualSavings / 12.0 * MonthsSince(earliestPurchase, now),
                ProjectedAnnualSavingsEur = totalAnnualSavings,
                ProjectedBreakEvenDate = totalAnnualSavings > 0
                    ? earliestPurchase.AddDays(totalNetInvestment / totalAnnualSavings * 365.0)
                    : null,
                ComponentBreakdown = componentBreakdown
            };
        }

        // Cached effective gas price — set by GetHeatPumpStatisticsAsync() before any calculation.
        private double _cachedEffectiveGasPrice;

        /// <summary>
        /// Returns fully resolved heat pump savings statistics.
        /// Resolves the effective gas price from the historical average in GasPrices table,
        /// falling back to the live Enever price or the configured value in appsettings.json.
        /// The view should display these values as-is, without any further calculation or interpretation.
        /// </summary>
        public async Task<HeatPumpStatistics> GetHeatPumpStatisticsAsync()
        {
            var (gasPrice, source, sourceArgs) = await GetEffectiveGasPriceAsync();

            // Cache for use in synchronous callers (GetAnnualSavingsEur, CalculateHeatPumpSavings).
            _cachedEffectiveGasPrice = gasPrice;

            bool isHistoricalAverage = (await _gasPricesDataService.GetAllAsync()).Count > 0;

            // Resolve effective electricity price independently so this method is self-contained.
            // Uses the configured value when set; otherwise falls back to the measured average buy price.
            if (_heatPumpConfig.EffectiveElectricityPriceEurPerKWh == 0)
            {
                if (_heatPumpConfig.ElectricityPriceEurPerKWh > 0)
                {
                    _heatPumpConfig.EffectiveElectricityPriceEurPerKWh = _heatPumpConfig.ElectricityPriceEurPerKWh;
                }
                else
                {
                    var dataStart = await GetEarliestDataDateAsync();
                    var measurements = await GetMeasurementsAsync(dataStart, _timeZoneService.Now);
                    double avgBuyPrice = measurements.Any(m => m.GridImportWh > 0)
                        ? measurements.Where(m => m.GridImportWh > 0).Average(m => m.BuyingPriceEur)
                        : 0.25;
                    _heatPumpConfig.EffectiveElectricityPriceEurPerKWh = avgBuyPrice;
                }
            }

            double gasCostSaved = _heatPumpConfig.AnnualGasConsumptionM3 * gasPrice;
            double netSavings = gasCostSaved
                              + _heatPumpConfig.GasStandingChargeEurPerYear
                              - _heatPumpConfig.AnnualElectricityCostEur;

            return new HeatPumpStatistics
            {
                Config = _heatPumpConfig,
                GasPriceEurPerM3 = gasPrice,
                IsLiveGasPrice = !isHistoricalAverage && _epexPricesService.CurrentGasPriceEurPerM3.HasValue,
                AnnualGasCostSavedEur = gasCostSaved,
                NetAnnualSavingsEur = netSavings,
                GasPriceSource = source,
                GasPriceSourceArgs = sourceArgs,
            };
        }

        /// <summary>Total peak power of all configured panel arrays, in kWp.</summary>
        private double InstalledKWp => _powerSystemsConfig.Endpoints?
            .SelectMany(provider => provider.Value.Values)
            .Where(ep => ep.SolarPanels != null)
            .SelectMany(ep => ep.SolarPanels!.Values)
            .Sum(pv => pv.PeakPowerForArray) / 1000.0 ?? 0.0;

        /// <summary>Measured production against the theoretical yield of the hourly global radiation (W/m²).</summary>
        private static double PerformanceRatio(double measuredKWh, Dictionary<(DateTime Date, int Hour), double> radiationByHour, double kWp)
        {
            double theoreticalKWh = radiationByHour.Values.Sum(r => r / 1000.0 * kWp);
            return theoreticalKWh > 0 ? measuredKWh / theoreticalKWh : 0.0;
        }

        // A longer gap in the meter readings says nothing about a single quarter.
        private static readonly TimeSpan MaxMeterGap = TimeSpan.FromHours(1);

        /// <summary>
        /// Yearly savings of solar and battery together: what the consumption of the last twelve full months
        /// would have cost without them, minus what the meter says it cost, at today's tariffs.
        /// </summary>
        private async Task<double> GetAnnualSystemSavingsAsync(DateTime now)
        {
            var to = now.MonthStart();
            var from = to.AddYears(-1);

            var flowsTask = Task.Run(() => _quarterlyFactsService.GetFlowsAsync(from, to.AddTicks(-1), MaxMeterGap));
            var consumptionTask = Task.Run(() => _quarterlyFactsService.GetConsumptionByQuarterAsync(from, to.AddTicks(-1)));
            await Task.WhenAll(flowsTask, consumptionTask);

            var consumption = consumptionTask.Result;
            var flows = flowsTask.Result.Where(f => consumption.ContainsKey(f.Time)).ToList();
            var prices = await _calculationService.CalculateEnergyPricesAtTariffAsync(flows.Select(f => f.Time), now) ?? new();

            return EnergyCalculator.AnnualSavings(flows
                .Where(f => prices.ContainsKey(f.Time))
                .Select(f => (f.Time, EnergyCalculator.Savings(Units.QuarterKWh(consumption[f.Time]), f.Flow, prices[f.Time], f.RefundableKWh))));
        }

        private async Task<DateTime> GetEarliestDataDateAsync()
        {
            // Use the earlier of QuarterlyMeasurements and EnergyHistory as data start.
            // EnergyHistory contains archived P1 readings back to March 2025.
            var earliestMeasurement = await _measurementDataService.Get(async set =>
            {
                var result = set.OrderBy(m => m.Time).FirstOrDefault();
                return await Task.FromResult(result);
            });

            var earliestHistory = await _energyHistoryDataService.Get(async set =>
            {
                var result = set.OrderBy(h => h.Time).FirstOrDefault();
                return await Task.FromResult(result);
            });

            var candidates = new List<DateTime>();
            if (earliestMeasurement != null) candidates.Add(earliestMeasurement.Time);
            if (earliestHistory != null) candidates.Add(earliestHistory.Time);

            return candidates.Any() ? candidates.Min() : _timeZoneService.Now.AddYears(-1);
        }

        // ── Calculation methods ──────────────────────────────────────────────

        private async Task CalculateSolarStatsAsync(
            List<MeasurementView> measurements, EnergyStatistics stats)
        {
            if (!measurements.Any())
                return;

            var start = measurements.Min(m => m.Time);
            var end = measurements.Max(m => m.Time);

            // Solar production from InverterMeasurements (source of truth).
            var solarByQuarter = await GetSolarByQuarterAsync(start, end);
            stats.TotalSolarProductionKWh = solarByQuarter.Values.Sum();

            stats.PeakDailySolarProductionKWh = measurements
                .GroupBy(m => m.Time.Date)
                .Select(g => g.Sum(m => solarByQuarter.TryGetValue(m.Time, out var kwh) ? kwh : 0.0))
                .DefaultIfEmpty(0)
                .Max();

            // Performance ratio: actual vs theoretical based on KNMI global radiation.
            double solarInstallationKWp = InstalledKWp;

            // Radiation from SolarData — distinct hours to avoid 4x counting.
            var radiationByHour = await GetRadiationByHourAsync(start, end);
            stats.SolarPerformanceRatio = PerformanceRatio(stats.TotalSolarProductionKWh, radiationByHour, solarInstallationKWp);
        }

        /// <summary>
        /// Self-consumed solar calculated per quarter-hour to avoid the circularity problem
        /// of totals (battery charges from solar then discharges to grid, making all export
        /// look like battery export and all solar look self-consumed).
        ///
        /// Per quarter: solar self-consumed = min(solar, consumption_from_own_sources)
        /// where consumption = grid_import + solar + battery_discharge - battery_charge - grid_export
        /// </summary>
        private async Task CalculateSelfConsumedSolarAsync(
            List<MeasurementView> measurements, EnergyStatistics stats)
        {
            if (stats.TotalSolarProductionKWh <= 0)
            {
                stats.SelfConsumedSolarKWh = 0;
                return;
            }

            if (!measurements.Any()) return;
            var start = measurements.Min(m => m.Time);
            var end = measurements.Max(m => m.Time);
            var solarByQuarter = await GetSolarByQuarterAsync(start, end);

            // Per quarter: how much solar went directly to household or battery (not to grid)?
            double selfConsumed = 0.0;
            foreach (var m in measurements)
            {
                var solarKWh = solarByQuarter.TryGetValue(m.Time, out var kwh) ? kwh : 0.0;
                if (solarKWh <= 0) continue;

                // Solar self-consumed = solar minus what went to the grid directly
                selfConsumed += Math.Max(0, solarKWh - m.Flow.SolarExportKWh);
            }

            stats.SelfConsumedSolarKWh = Math.Min(selfConsumed, stats.TotalSolarProductionKWh);
        }

        /// <summary>
        /// Household consumption, read from the measured Consumption table.
        ///
        /// This used to be re-derived here as an energy balance, grid import + solar − export, and
        /// that formula has no battery term: charging from the grid counted as household load and
        /// discharging disappeared from it. ConsumptionMonitorService measures solar + grid +
        /// battery per second and stores the quarter average, which is the same quantity done
        /// right, so the balance is gone and the measurement is the only source.
        ///
        /// Quarters that could not be measured have no row at all, and are skipped rather than
        /// counted as zero — the difference between "used nothing" and "not known".
        /// </summary>
        private async Task CalculateConsumptionStatsAsync(
            DateTime windowStart, DateTime windowEnd, int joinedQuarters, EnergyStatistics stats)
        {
            var totals = await _quarterlyFactsService.GetConsumptionTotalsAsync(windowStart, windowEnd);

            stats.TotalConsumptionKWh = totals.TotalKWh;
            stats.MeasuredConsumptionQuarters = totals.MeasuredQuarters;
            stats.TotalQuarters = Math.Max(joinedQuarters, totals.MeasuredQuarters);

            stats.PeakDailyConsumptionKWh = totals.PeakDailyKWh;
            stats.WeekdayConsumptionKWh = totals.WeekdayKWh;
            stats.WeekendConsumptionKWh = totals.WeekendKWh;
        }

        private void CalculateBatteryStats(
            List<MeasurementView> measurements, EnergyStatistics stats)
        {
            if (!measurements.Any())
                return;

            stats.TotalBatteryChargedKWh = measurements.Sum(m => m.BatteryChargedKWh);
            stats.TotalBatteryDischargedKWh = measurements.Sum(m => m.BatteryDischargedKWh);

            // Reliable records only for round-trip efficiency.
            // Use all measurements — IsReliable filter already excludes unreliable periods.
            var reliable = measurements.Where(m => m.IsReliable).ToList();

            // Fall back to all measurements when no reliable records exist.
            if (!reliable.Any()) reliable = measurements;

            stats.ReliableBatteryChargedKWh = reliable.Sum(m => m.BatteryChargedKWh);
            stats.ReliableBatteryDischargedKWh = reliable.Sum(m => m.BatteryDischargedKWh);

            // Planned-only efficiency: charge from Charging mode, discharge from Discharging mode.
            // Cross-mode: a planned cycle charges in mode 1 and discharges in mode 2.
            stats.PlannedBatteryChargedKWh = reliable
                .Where(m => m.BatteryMode == Modes.Charging)
                .Sum(m => m.BatteryChargedKWh);
            stats.PlannedBatteryDischargedKWh = reliable
                .Where(m => m.BatteryMode == Modes.Discharging)
                .Sum(m => m.BatteryDischargedKWh);

            // SOC at start and end of period for round-trip efficiency correction.
            var withSocOrdered = measurements
                .Where(m => m.BatteryStateOfChargeWh > 0)
                .OrderBy(m => m.Time)
                .ToList();

            stats.StartSocKWh = withSocOrdered.Any() ? withSocOrdered.First().BatteryStateOfChargeWh / 1000.0 : 0.0;
            stats.EndSocKWh = withSocOrdered.Any() ? withSocOrdered.Last().BatteryStateOfChargeWh / 1000.0 : 0.0;

            // Battery cycles: total charged kWh / capacity.
            // CyclesPerDay: use all days (not just complete) for a stable rate.
            // With few complete days the rate would be very noisy otherwise.
            int allDistinctDays = Math.Max(1, measurements
                .Select(m => m.Time.Date)
                .Distinct()
                .Count());

            double measuredCycles = BatteryCapacityKWh > 0
                ? stats.TotalBatteryChargedKWh / BatteryCapacityKWh
                : 0.0;

            stats.BatteryCycles = measuredCycles;
            stats.BatteryCyclesPerDay = measuredCycles / allDistinctDays;

            var withSoc = measurements.Where(m => m.BatteryStateOfChargeWh > 0).ToList();
            stats.AverageSocPct = withSoc.Any()
                ? withSoc.Average(m => m.BatteryStateOfChargeWh) / (BatteryCapacityKWh * 1000.0) * 100.0
                : 0.0;
        }

        private static void CalculateFinancialStats(
            List<MeasurementView> measurements, EnergyStatistics stats)
        {
            if (!measurements.Any())
                return;

            // Cost and baseline over the same quarters: those with a measured consumption.
            var measured = measurements.Where(m => m.HasConsumption).ToList();
            stats.ActualEnergyCostEur = measured.Sum(m => m.CostEur);
            stats.BaselineEnergyCostEur = measured.Sum(m => m.ConsumptionKWh * m.BuyingPriceEur);

            stats.GridExportRevenueEur = measurements.Sum(m => m.ExportRevenueEur);
            stats.ArbitrageProfitEur = measurements.Sum(m => m.ArbitrageValueEur);

            // Planned arbitrage profit from MILP — sum of PlannedRevenueEur per quarter.
            stats.PlannedArbitrageProfitEur = measurements
                .Sum(m => m.PlannedRevenueEur);

            // Weighted average prices — weighted by actual energy flows, not quarter count.
            double totalImportKWh = measurements.Sum(m => m.GridImportKWh);
            double totalExportKWh = measurements.Sum(m => m.GridExportKWh);

            stats.WeightedAvgBuyPriceEurPerKWh = totalImportKWh > 0
                ? measurements.Where(m => m.GridImportWh > 0)
                    .Sum(m => m.BuyingPriceEur * m.GridImportKWh) / totalImportKWh
                : measurements.Average(m => m.BuyingPriceEur);

            stats.WeightedAvgSellPriceEurPerKWh = totalExportKWh > 0
                ? measurements.Where(m => m.GridExportWh > 0)
                    .Sum(m => m.SellingPriceEur * m.GridExportKWh) / totalExportKWh
                : measurements.Average(m => m.SellingPriceEur);
        }

        // ── Data access ──────────────────────────────────────────────────────

        /// <summary>
        /// Returns the single source of truth for the Energy Statistics dashboard.
        ///
        /// Calculation order (enforcing the design rules in DashboardStatistics):
        ///   1. Resolve heat pump electricity price (needs measurements)
        ///   2. Resolve gas price (needs Enever history)
        ///   3. Annual savings (last twelve full months at today's tariffs)
        ///   4. Build investment/ROI statistics (uses the annual savings)
        ///   5. Build period statistics (uses selected period measurements only)
        ///   6. Assemble DashboardStatistics from steps 1–5
        ///
        /// Annual savings always come from step 3.
        /// Period savings always come from period measurements (step 5).
        /// These two values are never mixed or interchanged.
        /// </summary>
        public async Task<DashboardStatistics> GetDashboardStatisticsAsync(DateTime start, DateTime end)
        {
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();

            try
            {
                return await BuildDashboardStatisticsAsync(start, end).ConfigureAwait(false);
            }
            finally
            {
                stopwatch.Stop();

                if (stopwatch.ElapsedMilliseconds >= SlowDashboardMs)
                    _logger.LogInformation($"Statistics dashboard took {stopwatch.ElapsedMilliseconds} ms ({start:d} - {end:d}).");
            }
        }

        /// <summary>Above this the dashboard build is worth a line in the log.</summary>
        private const int SlowDashboardMs = 500;

        private async Task<DashboardStatistics> BuildDashboardStatisticsAsync(DateTime start, DateTime end)
        {
            // ── Step 1: Clamp period ──────────────────────────────────────────
            if (_settingsConfig.StatisticsFromDate.HasValue)
            {
                var fromDate = _settingsConfig.StatisticsFromDate.Value;
                if (start == DateTime.MinValue || start < fromDate)
                    start = fromDate;
            }

            var now = _timeZoneService.Now;

            // ── Step 2: Resolve gas & electricity price ───────────────────────
            var heatPumpStats = await GetHeatPumpStatisticsAsync();

            // ── Steps 3, 5 and 6 are independent of each other ────────────────
            // Each walks its own data on its own contexts, so they run side by side instead of
            // one after the other (Task.Run: the SQLite provider works synchronously).
            var dataStart = await GetEarliestDataDateAsync();

            var annualSavingsTask = Task.Run(() => GetAnnualSystemSavingsAsync(now));
            var periodStatsTask = Task.Run(() => GetEnergyStatisticsAsync(start, end));
            var arbitrageTrendsTask = Task.Run(() => GetDailyArbitrageTrendsAsync(start, end));
            var planVsActualPointsTask = Task.Run(() => BuildPlanVsActualChartPointsAsync(now));
            var planVsActualStatsTask = Task.Run(() => _planVsActualService.GetStatsAsync(now.AddDays(-7), now));
            var planTask = Task.Run(() => _milpService.GetPlanStatisticsAsync(now, _hardwareStatusService.CurrentSocWh));
            var solarHealthTask = Task.Run(() => GetSolarHealthAsync(dataStart, now));

            // ── Step 3: Annual savings ────────────────────────────────────────
            double energySystemAnnualSavings = await annualSavingsTask;
            double heatPumpAnnualSavings = heatPumpStats.NetAnnualSavingsEur;

            // ── Step 4: ROI statistics ────────────────────────────────────────
            var investment = await BuildInvestmentStatisticsAsync(now, dataStart, energySystemAnnualSavings, heatPumpAnnualSavings);

            // ── Steps 5 and 6: Period measurements and daily arbitrage trends ──
            var periodStats = await periodStatsTask;
            var arbitrageTrends = await arbitrageTrendsTask;

            // ── Step 7: Assemble DashboardStatistics ─────────────────────────
            return new DashboardStatistics
            {
                Investment = investment,
                Period = periodStats,
                HeatPump = heatPumpStats,
                EnergySystemAnnualSavingsEur = energySystemAnnualSavings,
                SolarIsConfigured = _powerSystemsConfig.HasSolar,
                HeatPumpIsConfigured = _heatPumpConfig.IsConfigured,
                CycleCostEurPerKWh = _settingsService.CycleCost,
                // Charts
                DailyArbitrageTrends = arbitrageTrends,

                // Plan vs Actual — fixed 7-day window, independent of date chooser.
                PlanVsActualChartPoints = await planVsActualPointsTask,
                PlanVsActualStats = await planVsActualStatsTask,

                // Plan
                Plan = await planTask,
                SolarHealth = await solarHealthTask,
            };
        }

        // ── Plan vs Actual ───────────────────────────────────────────────────

        /// <summary>
        /// Loads the last 7 days of plan vs actual data and converts SOC values to
        /// percentages so the component needs no knowledge of battery capacity.
        /// </summary>
        private async Task<List<PlanVsActualChartPoint>> BuildPlanVsActualChartPointsAsync(
            DateTime now)
        {
            var entries = await _planVsActualService.GetAsync(now.AddDays(-7), now);
            double capacity = _batteryContainer.GetTotalCapacity();

            return entries.Select(e => new PlanVsActualChartPoint
            {
                Time = e.Time,
                PlannedSocPct = capacity > 0 && e.PlannedChargeLeftWh > 0
                                    ? e.PlannedChargeLeftWh / capacity * 100.0
                                    : -1,
                ActualSocPct = capacity > 0 && e.ActualSocWh > 0
                                    ? e.ActualSocWh / capacity * 100.0
                                    : -1,
                CurtailmentMode = e.CurtailmentMode,
                ModeMatch = e.ModeMatch
            }).ToList();
        }

        // ── Data access ──────────────────────────────────────────────────────

        /// <summary>
        /// Every measured quarter in the window. The assembly itself lives in QuarterlyFactsService
        /// so that this service, ChargeCostBasisService and FinancialResultsService all read the
        /// same numbers from the same tables — this method used to carry its own copy of the grid
        /// delta, one of four.
        /// </summary>
        private Task<List<MeasurementView>> GetMeasurementsAsync(DateTime start, DateTime end)
            => _quarterlyFactsService.GetAsync(start, end);

        /// <summary>Total solar production in kWh for the period. One source: InverterMeasurements.</summary>
        private Task<double> GetSolarProductionKWhAsync(DateTime start, DateTime end)
            => _quarterlyFactsService.GetSolarProductionKWhAsync(start, end);

        /// <summary>Solar production in kWh per quarter. One source: InverterMeasurements.</summary>
        /// <summary>Ageing of the panels over all solar data; null without an inverter.</summary>
        private async Task<SolarHealth?> GetSolarHealthAsync(DateTime start, DateTime now)
        {
            if (InstalledKWp <= 0)
                return null;

            var solarTask = GetSolarByQuarterAsync(start, now);
            var radiationTask = GetRadiationByHourAsync(start, now);
            var curtailedTask = GetPossiblyCurtailedHoursAsync(start, now);
            await Task.WhenAll(solarTask, radiationTask, curtailedTask);

            return SolarHealth.Estimate(solarTask.Result, radiationTask.Result, InstalledKWp, now, curtailedTask.Result);
        }

        /// <summary>
        /// Hours with a negative selling price. SessyWeb or the supplier (e.g. Slim Terugleveren) may
        /// have throttled the inverter then, so the production of those hours says nothing about the panels.
        /// </summary>
        private async Task<HashSet<DateTime>> GetPossiblyCurtailedHoursAsync(DateTime start, DateTime end)
        {
            // SellingPriceEur is not stored: price the EPEX quarters of the period instead.
            var times = await _epexDataService.GetList(set =>
                Task.FromResult(set.Where(p => p.Time >= start && p.Time <= end && p.Price.HasValue).ToList()));
            var prices = await _calculationService.CalculateEnergyPricesBatchAsync((times ?? new()).Select(p => p.Time));

            return prices.Where(kv => kv.Value.Selling < 0.0)
                         .Select(kv => kv.Key.DateHour()).ToHashSet();
        }

        private Task<Dictionary<DateTime, double>> GetSolarByQuarterAsync(DateTime start, DateTime end)
            => _quarterlyFactsService.GetSolarByQuarterAsync(start, end);

        /// <summary>
        /// Returns GlobalRadiation (W/m²) grouped by hour for the given period from SolarData.
        /// </summary>
        private async Task<Dictionary<(DateTime Date, int Hour), double>> GetRadiationByHourAsync(DateTime start, DateTime end)
        {
            var solarData = await _solarDataDataService.GetList(async set =>
                await Task.FromResult(set.Where(s => s.Time >= start && s.Time <= end).ToList()));
            return solarData
                .Where(s => s.Time.HasValue)
                .GroupBy(s => (s.Time!.Value.Date, s.Time.Value.Hour))
                .ToDictionary(g => g.Key, g => g.Average(s => s.GlobalRadiation));
        }
    }
}