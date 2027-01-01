using SessyCommon.Services;
using SessyData.Model;
using SessyData.Services;
using SessyCommon.Extensions;

namespace SessyController.Services
{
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
        private readonly QuarterlyFactsService _quarterlyFactsService;
        private readonly EPEXPricesDataService _epexPricesDataService;
        private readonly TariffTimelineService _tariffTimelineService;
        private readonly TimeZoneService _timeZoneService;
        private readonly SettingsService _settingsService;
        private readonly BatteryEfficiencyService _batteryEfficiencyService;

        public FinancialForecastService(
            QuarterlyFactsService quarterlyFactsService,
            BatteryEfficiencyService batteryEfficiencyService,
            EPEXPricesDataService epexPricesDataService,
            TariffTimelineService tariffTimelineService,
            TimeZoneService timeZoneService,
            SettingsService settingsService)
        {
            _settingsService = settingsService;
            _quarterlyFactsService = quarterlyFactsService;
            _batteryEfficiencyService = batteryEfficiencyService;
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

            var roundTrip = await _batteryEfficiencyService.GetRoundTripEfficiencyAsync().ConfigureAwait(false);

            var lastYear = EnergyCalculator.YearlyBill($"Last 12 months ({from:MM-yyyy} – {to.AddDays(-1):MM-yyyy})",
                from, to, flows, tariffs.TaxesAt, tariffs.TermsAt, roundTrip);
            var nextYear = EnergyCalculator.YearlyBill($"{nextYearStart.Year}, same usage",
                nextYearStart, nextYearStart.AddYears(1), flows, _ => nextYearTaxes, _ => nextYearSupplier, roundTrip);

            return (lastYear, nextYear);
        }

        /// <summary>The measured quarters of the period, each at its market price.</summary>
        private async Task<List<GridFlow>> LoadFlowsAsync(DateTime from, DateTime to)
        {
            var quarters = await _quarterlyFactsService.GetFlowsAsync(from, to.AddTicks(-1)).ConfigureAwait(false);

            var prices = (await _epexPricesDataService.GetList(async set =>
                    await Task.FromResult(set
                        .Where(p => p.Time >= from && p.Time <= to && p.Price.HasValue)
                        .ToList())).ConfigureAwait(false))
                .FirstPer(p => p.Time, p => p.Price!.Value);

            var settings = _settingsService.Current;
            var flows = new List<GridFlow>(quarters.Count);

            foreach (var (time, flow, _) in quarters)
            {
                if (EnergyCalculator.MarketPriceAt(prices, time) is not double price) continue;

                flows.Add(new GridFlow(time, flow.ImportKWh, flow.ExportKWh, price,
                    _timeZoneService.IsDaylight(time, settings.Latitude, settings.Longitude), flow.ChargeKWh, flow.DischargeKWh));
            }

            return flows;
        }
    }
}