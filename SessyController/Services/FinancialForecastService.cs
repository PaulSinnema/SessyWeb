using SessyCommon.Services;
using SessyData.Model;
using SessyData.Services;
using SessyCommon.Extensions;

namespace SessyController.Services
{
    /// <summary>
    /// One measured interval: grid import/export (kWh), its EPEX price (EUR/kWh), whether it was daylight
    /// (solar bonus) and what the battery charged and discharged (AC kWh), to tell battery energy from solar.
    /// </summary>
    public readonly record struct GridFlow(DateTime Time, double ImportKWh, double ExportKWh, double MarketPrice, bool IsDaylight = false,
                                           double BatteryChargeKWh = 0.0, double BatteryDischargeKWh = 0.0);

    /// <summary>Yearly electricity bill broken down per line, all amounts incl. VAT (EUR).</summary>
    public sealed record FinancialForecast(
        string Label,
        DateTime From,
        DateTime To,
        bool Netting,
        double ImportKWh,
        double ExportKWh,
        double ImportCostEur,
        double ExportRevenueEur,
        double EnergyTaxEur,
        double FixedCostsEur,
        double TaxReductionEur,
        double StorageTaxRefundEur = 0.0)
    {
        public double NetKWh => ImportKWh - ExportKWh;

        public double TotalEur => ImportCostEur - ExportRevenueEur + EnergyTaxEur + FixedCostsEur - TaxReductionEur - StorageTaxRefundEur;
    }

    /// <summary>
    /// Financial forecast for next year: the measured grid flows of the last 12 full months, priced
    /// once with the tariffs that applied and once with next year's tariffs (the Taxes row and the
    /// supplier contract valid on 1 January). Same usage and same market prices in both, so the
    /// difference is the tariff change (e.g. the end of netting). The planner adapts its behaviour
    /// to new tariffs, so the next-year figure is an upper bound.
    /// </summary>
    public class FinancialForecastService
    {
        private readonly EnergyHistoryDataService _energyHistoryDataService;
        private readonly EPEXPricesDataService _epexPricesDataService;
        private readonly TariffTimelineService _tariffTimelineService;
        private readonly TimeZoneService _timeZoneService;
        private readonly SettingsService _settingsService;
        private readonly QuarterlyMeasurementDataService _measurementDataService;

        public FinancialForecastService(
            QuarterlyMeasurementDataService measurementDataService,
            EnergyHistoryDataService energyHistoryDataService,
            EPEXPricesDataService epexPricesDataService,
            TariffTimelineService tariffTimelineService,
            TimeZoneService timeZoneService,
            SettingsService settingsService)
        {
            _settingsService = settingsService;
            _measurementDataService = measurementDataService;
            _energyHistoryDataService = energyHistoryDataService;
            _epexPricesDataService = epexPricesDataService;
            _tariffTimelineService = tariffTimelineService;
            _timeZoneService = timeZoneService;
        }

        /// <summary>(last 12 months at their own tariffs, same usage at next year's tariffs); null without data.</summary>
        public async Task<(FinancialForecast LastYear, FinancialForecast NextYear)?> GetForecastAsync()
        {
            var now = _timeZoneService.Now;
            var to = now.MonthStart();
            var from = to.AddYears(-1);

            var flows = await LoadFlowsAsync(from, to).ConfigureAwait(false);
            if (flows.Count == 0) return null;

            var tariffs = await _tariffTimelineService.LoadAsync().ConfigureAwait(false);
            if (!tariffs.HasTaxes) return null;

            var nextYearStart = new DateTime(now.Year + 1, 1, 1);
            var nextYearTaxes = tariffs.TaxesAt(nextYearStart);
            if (nextYearTaxes == null) return null;
            var nextYearSupplier = tariffs.TermsAt(nextYearStart);

            var lastYear = Calculate($"Last 12 months ({from:MM-yyyy} – {to.AddDays(-1):MM-yyyy})",
                from, to, flows, tariffs.TaxesAt, tariffs.TermsAt);
            var nextYear = Calculate($"{nextYearStart.Year}, same usage",
                nextYearStart, nextYearStart.AddYears(1), flows, _ => nextYearTaxes, _ => nextYearSupplier);

            return (lastYear, nextYear);
        }

        /// <summary>
        /// Prices the flows with the taxes and supplier in force per moment. With netting the energy
        /// tax and VAT apply to the net import over the period (not below zero); without it every
        /// imported kWh carries tax and VAT and an exported kWh earns market price plus the (negative)
        /// return compensation. Fixed costs and the tax reduction are pro rata per day. Pure for tests.
        ///
        /// Battery energy: export up to the battery's discharge counts as battery export, the rest as
        /// solar; the solar bonus goes to solar export only, unless the supplier grants it on battery
        /// energy. A running stock tracks which share of the battery came from the grid (import up to
        /// the charge); that share of battery export earns the storage tax refund, never stored solar.
        /// </summary>
        internal static FinancialForecast Calculate(
            string label, DateTime from, DateTime to, IReadOnlyList<GridFlow> flows,
            Func<DateTime, Taxes?> taxesAt, Func<DateTime, SupplierTerms> supplierAt)
        {
            double importKWh = 0, exportKWh = 0;
            double importExcl = 0, exportExcl = 0;     // supply part, excl. VAT
            double netTaxBase = 0;                     // netting: energy tax on net kWh, excl. VAT
            double importTaxNoNetting = 0;             // no netting: energy tax on import, excl. VAT
            double refundExcl = 0;                     // energy tax refunded on stored grid electricity, excl. VAT
            double vatFactorSum = 0; int vatCount = 0;
            bool anyNetting = false;
            var stock = new BatteryStock();

            foreach (var f in flows)
            {
                var tx = taxesAt(f.Time);
                if (tx == null) continue;
                var supplier = supplierAt(f.Time);

                double vat = tx.VatFactor;
                vatFactorSum += vat; vatCount++;

                var battery = stock.Step(f);
                double bonusKWh = supplier.SolarBonusOnBatteryExport ? f.ExportKWh : f.ExportKWh - battery.ExportKWh;
                double exportValue = bonusKWh * (f.MarketPrice + SellCompensation(f, supplier, supplier.SolarBonusPercentage))
                                   + (f.ExportKWh - bonusKWh) * (f.MarketPrice + SellCompensation(f, supplier, 0.0));

                importKWh += f.ImportKWh;
                exportKWh += f.ExportKWh;
                importExcl += f.ImportKWh * (f.MarketPrice + supplier.PurchaseCompensation);

                if (tx.Netting)
                {
                    anyNetting = true;
                    exportExcl += exportValue;
                    netTaxBase += (f.ImportKWh - f.ExportKWh) * tx.EnergyTax;
                }
                else
                {
                    // Export without netting: no tax, no VAT (see EnergyPriceCalculator).
                    exportExcl += exportValue / vat;
                    importTaxNoNetting += f.ImportKWh * tx.EnergyTax;
                }

                // Same rule as the planner: EnergyPriceCalculator.StorageTaxRefund, here excl. VAT.
                refundExcl += battery.GridExportKWh * EnergyPriceCalculator.StorageTaxRefund(tx, supplier) / vat;
            }

            double avgVat = vatCount > 0 ? vatFactorSum / vatCount : 1.21;

            // Fixed costs and reduction: yearly amounts, pro rata per day at that day's tariffs.
            double fixedExcl = 0, reductionExcl = 0;
            for (var day = from.Date; day < to.Date; day = day.AddDays(1))
            {
                var tx = taxesAt(day);
                if (tx == null) continue;

                double daysInYear = DateTime.IsLeapYear(day.Year) ? 366.0 : 365.0;
                fixedExcl += (tx.NetManagementCost + tx.FixedTransportFee + tx.CapacityTransportFee) / daysInYear;
                reductionExcl += tx.TaxReduction / daysInYear;
            }

            double energyTaxExcl = Math.Max(0.0, netTaxBase) + importTaxNoNetting;

            return new FinancialForecast(
                label, from, to, anyNetting,
                importKWh, exportKWh,
                ImportCostEur: importExcl * avgVat,
                ExportRevenueEur: exportExcl * avgVat,
                EnergyTaxEur: energyTaxExcl * avgVat,
                FixedCostsEur: fixedExcl * avgVat,
                TaxReductionEur: reductionExcl * avgVat,
                StorageTaxRefundEur: refundExcl * avgVat);
        }

        private static double SellCompensation(GridFlow f, SupplierTerms supplier, double bonusPercentage)
            => EnergyPriceCalculator.SellCompensation(f.MarketPrice, supplier.SignedReturnDeliveryCompensation, bonusPercentage, f.IsDaylight,
                                                      supplier.ReturnCompensationDaylightOnly, supplier.BonusIncludesCompensation);

        /// <summary>
        /// Where the battery's energy came from: grid and solar kWh in stock (AC, as charged). A discharge
        /// takes from both in proportion, so the grid share of battery export follows the mix in store.
        /// Conversion losses are ignored; only the share matters.
        /// </summary>
        internal sealed class BatteryStock
        {
            public double GridKWh { get; private set; }
            public double SolarKWh { get; private set; }

            public double GridShare => GridKWh + SolarKWh > 0.0 ? GridKWh / (GridKWh + SolarKWh) : 0.0;

            /// <summary>Folds one interval in; returns the battery's export and the grid part of it (kWh).</summary>
            public (double ExportKWh, double GridExportKWh) Step(GridFlow f)
            {
                double gridCharge = Math.Min(f.ImportKWh, f.BatteryChargeKWh);
                GridKWh += gridCharge;
                SolarKWh += f.BatteryChargeKWh - gridCharge;

                double share = GridShare;
                double export = Math.Min(f.ExportKWh, f.BatteryDischargeKWh);
                double taken = Math.Min(f.BatteryDischargeKWh, GridKWh + SolarKWh);
                GridKWh -= taken * share;
                SolarKWh -= taken * (1.0 - share);

                return (export, export * share);
            }
        }

        /// <summary>
        /// Grid flows from the P1 meter readings (EnergyHistory), per meter, priced at the EPEX price
        /// of the interval. A gap in the readings is kept as one interval at the average price over it,
        /// so the totals still match the meter.
        /// </summary>
        private async Task<List<GridFlow>> LoadFlowsAsync(DateTime from, DateTime to)
        {
            var history = await _energyHistoryDataService.GetList(async set =>
                await Task.FromResult(set
                    .Where(h => h.Time >= from && h.Time <= to)
                    .ToList())).ConfigureAwait(false);

            var prices = (await _epexPricesDataService.GetList(async set =>
                    await Task.FromResult(set
                        .Where(p => p.Time >= from.AddDays(-1) && p.Time <= to && p.Price.HasValue)
                        .ToList())).ConfigureAwait(false))
                .FirstPer(p => p.Time, p => p.Price!.Value);

            var sortedPrices = prices.OrderBy(p => p.Key).ToList();

            var battery = QuarterlyFactsService.NewestPerQuarter(await _measurementDataService.GetList(async set =>
                    await Task.FromResult(set.Where(m => m.Time >= from && m.Time <= to).ToList())).ConfigureAwait(false))
                .ToDictionary(m => m.Time.DateFloorQuarter(), m => (m.BatteryChargedKWh, m.BatteryDischargedKWh));

            var flows = new List<GridFlow>();

            foreach (var interval in QuarterlyFactsService.GridIntervals(history))
            {
                double importKWh = interval.ImportWh / 1000.0;
                double exportKWh = interval.ExportWh / 1000.0;

                double? price = PriceFor(prices, sortedPrices, interval.Start, interval.End);
                if (price.HasValue && (importKWh > 0.0 || exportKWh > 0.0))
                {
                    var (charged, discharged) = BatteryOver(battery, interval.Start, interval.End);
                    flows.Add(new GridFlow(interval.Start, importKWh, exportKWh, price.Value, IsDaylight(interval.Start), charged, discharged));
                }
            }

            return flows;
        }

        /// <summary>Battery charge and discharge (kWh) over the quarters of an interval.</summary>
        private static (double Charged, double Discharged) BatteryOver(
            Dictionary<DateTime, (double Charged, double Discharged)> battery, DateTime start, DateTime end)
        {
            double charged = 0.0, discharged = 0.0;
            for (var q = start.DateFloorQuarter(); q < end; q = q.AddMinutes(15))
            {
                if (!battery.TryGetValue(q, out var b)) continue;
                charged += b.Charged;
                discharged += b.Discharged;
            }
            return (charged, discharged);
        }

        /// <summary>True between sunrise and sunset at the configured location (solar bonus).</summary>
        private bool IsDaylight(DateTime time)
            => _timeZoneService.GetSunlightLevel(time, _settingsService.Current.Latitude, _settingsService.Current.Longitude)
               == SolCalc.Data.SunlightLevel.Daylight;

        /// <summary>Price of the quarter (or hour) at <paramref name="start"/>; over a gap the average price.</summary>
        private static double? PriceFor(Dictionary<DateTime, double> prices, List<KeyValuePair<DateTime, double>> sorted,
            DateTime start, DateTime end)
        {
            if ((end - start).TotalMinutes <= 60.0)
            {
                if (prices.TryGetValue(start, out var p)) return p;
                if (prices.TryGetValue(new DateTime(start.Year, start.Month, start.Day, start.Hour, 0, 0), out var ph)) return ph;
                return null;
            }

            var span = sorted.Where(x => x.Key >= start && x.Key < end).Select(x => x.Value).ToList();
            return span.Count > 0 ? span.Average() : null;
        }
    }
}
