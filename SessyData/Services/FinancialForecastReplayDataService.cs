using Microsoft.Extensions.DependencyInjection;
using SessyData.Model;

namespace SessyData.Services
{
    public class FinancialForecastReplayDataService : ServiceBase<FinancialForecastReplay>
    {
        public FinancialForecastReplayDataService(IServiceScopeFactory serviceScopeFactory) : base(serviceScopeFactory) { }

        /// <summary>Label of the replay at the tariffs that applied, stored next to the next-year replay of the same run.</summary>
        public const string BaselineLabel = "Baseline replay";

        /// <summary>Newest stored replay at next year's tariffs (baseline false) or at the tariffs that applied (true); null when none.</summary>
        public async Task<FinancialForecastReplay?> GetLatestAsync(bool baseline) =>
            await Get(async set =>
                await Task.FromResult((baseline ? set.Where(r => r.Label == BaselineLabel) : set.Where(r => r.Label != BaselineLabel))
                    .OrderByDescending(r => r.CalculatedAt).FirstOrDefault()));
    }
}
