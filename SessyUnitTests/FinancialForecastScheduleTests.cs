using SessyController.Services;
using Xunit;

namespace SessyTests.Services
{
    /// <summary>When the yearly forecast replay is due: weekly, or SettleTime after a tariff change.</summary>
    public class FinancialForecastScheduleTests
    {
        private static readonly DateTime Now = new(2026, 12, 11, 13, 0, 0);

        [Fact]
        public void No_replay_yet_is_due_now() =>
            Assert.Equal(TimeSpan.Zero, FinancialForecastSimulationService.DueIn(Now, null, null));

        [Fact]
        public void Without_change_waits_for_the_week() =>
            Assert.Equal(TimeSpan.FromDays(5), FinancialForecastSimulationService.DueIn(Now, Now.AddDays(-2), null));

        [Fact]
        public void Week_old_replay_is_due_now() =>
            Assert.Equal(TimeSpan.Zero, FinancialForecastSimulationService.DueIn(Now, Now.AddDays(-8), null));

        [Fact]
        public void Change_waits_for_the_settle_time()
        {
            var changed = Now.AddMinutes(-2);
            Assert.Equal(FinancialForecastSimulationService.SettleTime - TimeSpan.FromMinutes(2),
                FinancialForecastSimulationService.DueIn(Now, Now.AddDays(-2), changed));
        }

        [Fact]
        public void Settled_change_is_due_now() =>
            Assert.Equal(TimeSpan.Zero, FinancialForecastSimulationService.DueIn(Now, Now.AddDays(-2), Now.AddMinutes(-6)));

        [Fact]
        public void Later_edit_restarts_the_settle_time() =>
            Assert.Equal(FinancialForecastSimulationService.SettleTime,
                FinancialForecastSimulationService.DueIn(Now, Now.AddDays(-2), Now));
    }
}
