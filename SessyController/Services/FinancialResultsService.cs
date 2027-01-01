using SessyController.Services.Items;

namespace SessyController.Services
{
    /// <summary>Financial results per quarter: the measured energy flows at the prices of that quarter.</summary>
    public class FinancialResultsService
    {
        private readonly QuarterlyFactsService _quarterlyFactsService;
        private readonly CalculationService _calculationService;

        public FinancialResultsService(QuarterlyFactsService quarterlyFactsService, CalculationService calculationService)
        {
            _quarterlyFactsService = quarterlyFactsService;
            _calculationService = calculationService;
        }

        public async Task<decimal> GetFinancialResultForDate(DateTime date)
        {
            var results = await GetFinancialMonthResults(date.Date, date.Date.AddDays(1));
            return results.Sum(r => r.TotalCost);
        }

        public async Task<IQueryable<FinancialMonthResult>> GetFinancialMonthResults(
            DateTime start, DateTime end)
        {
            var monthResults = new List<FinancialMonthResult>();

            var flows = await _quarterlyFactsService.GetFlowsAsync(start, end.AddTicks(-1));
            var prices = await _calculationService.CalculateEnergyPricesBatchAsync(flows.Select(f => f.Time));

            foreach (var (time, flow, refundableKWh) in flows)
            {
                // Positive = you pay, negative = you receive. The buy price is the headline price.
                prices.TryGetValue(time, out var price);
                var cost = price == null ? 0.0 : EnergyCalculator.Cost(flow, price, refundableKWh);

                AddResult(monthResults, time, flow.ImportKWh * 1000.0, flow.ExportKWh * 1000.0, (decimal)(price?.Buying ?? 0.0), (decimal)cost);
            }

            // Sort each month's results by time.
            foreach (var mr in monthResults)
                mr.FinancialResultsList = mr.FinancialResultsList!.OrderBy(r => r.Time).ToList();

            return monthResults
                .OrderBy(mr => mr.Year)
                .ThenBy(mr => mr.Month)
                .AsQueryable();
        }

        // ── Helpers ──────────────────────────────────────────────────────────

        private static void AddResult(
            List<FinancialMonthResult> monthResults,
            DateTime time,
            double consumed,
            double produced,
            decimal price,
            decimal cost)
        {
            var monthResult = monthResults
                .FirstOrDefault(mr => mr.Year == time.Year && mr.Month == time.Month);

            if (monthResult == null)
            {
                monthResult = new FinancialMonthResult { Year = time.Year, Month = time.Month };
                monthResults.Add(monthResult);
            }

            monthResult.FinancialResultsList.Add(new FinancialResult
            {
                Time = time,
                Consumed = consumed,
                Produced = produced,
                Price = price,
                Cost = cost
            });
        }
    }
}