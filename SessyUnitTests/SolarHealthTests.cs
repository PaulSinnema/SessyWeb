using SessyController.Services.Statistics;
using Xunit;

namespace SessyTests.Services
{
    public class SolarHealthTests
    {
        /// <summary>Hourly radiation and quarterly production over a range, with the panels losing fadePerYear % a year.</summary>
        private static (Dictionary<DateTime, double> Solar, Dictionary<(DateTime, int), double> Radiation) Data(DateTime from, DateTime to, double fadePerYear)
        {
            var solar = new Dictionary<DateTime, double>();
            var radiation = new Dictionary<(DateTime, int), double>();

            for (var day = from; day < to; day = day.AddDays(1))
            {
                var years = (day - from).TotalDays / 365.25;
                var factor = Math.Pow(1.0 - fadePerYear / 100.0, years);

                for (int hour = 8; hour < 18; hour++)
                {
                    radiation[(day, hour)] = 500.0;                         // 0.5 kWh per kWp per hour
                    for (int q = 0; q < 4; q++)
                        solar[day.AddHours(hour).AddMinutes(15 * q)] = 0.5 * 5.0 * 0.8 * factor / 4.0; // 5 kWp, PR 0.8
                }
            }

            return (solar, radiation);
        }

        [Fact]
        public void Estimate_finds_the_year_on_year_fade()
        {
            var (solar, radiation) = Data(new DateTime(2024, 1, 1), new DateTime(2026, 7, 1), fadePerYear: 1.0);

            var health = SolarHealth.Estimate(solar, radiation, kWp: 5.0, now: new DateTime(2026, 7, 15));

            Assert.NotNull(health);
            Assert.InRange(health!.FadePercentPerYear!.Value, -1.1, -0.9);
            Assert.InRange(health.CurrentPercent!.Value, 97.0, 98.0);
            Assert.InRange(health.EndOfLife!.Value.Year, 2045, 2048);
        }

        [Fact]
        public void Estimate_needs_a_year_before_it_can_compare()
        {
            var (solar, radiation) = Data(new DateTime(2026, 1, 1), new DateTime(2026, 7, 1), fadePerYear: 1.0);

            var health = SolarHealth.Estimate(solar, radiation, kWp: 5.0, now: new DateTime(2026, 7, 15));

            Assert.Equal(6, health!.Months.Count);
            Assert.Equal(0, health.ComparedMonths);
            Assert.Null(health.FadePercentPerYear);
        }

        /// <summary>The 12:00 and 13:00 hours of every day from April 2026 throttled to zero (negative prices).</summary>
        private static (Dictionary<DateTime, double> Solar, Dictionary<(DateTime, int), double> Radiation, HashSet<DateTime> Curtailed) Curtailed()
        {
            var (solar, radiation) = Data(new DateTime(2024, 1, 1), new DateTime(2026, 7, 1), fadePerYear: 1.0);
            var curtailed = new HashSet<DateTime>();

            for (var day = new DateTime(2026, 4, 1); day < new DateTime(2026, 7, 1); day = day.AddDays(1))
                foreach (int hour in new[] { 12, 13 })
                {
                    curtailed.Add(day.AddHours(hour));
                    for (int q = 0; q < 4; q++) solar[day.AddHours(hour).AddMinutes(15 * q)] = 0.0;
                }

            return (solar, radiation, curtailed);
        }

        [Fact]
        public void Curtailed_hours_look_like_ageing_when_not_excluded()
        {
            var (solar, radiation, _) = Curtailed();

            var health = SolarHealth.Estimate(solar, radiation, kWp: 5.0, now: new DateTime(2026, 7, 15));

            Assert.True(health!.FadePercentPerYear!.Value < -2.0, $"fade {health.FadePercentPerYear:F2}");
        }

        [Fact]
        public void Excluded_curtailed_hours_leave_the_fade_intact()
        {
            var (solar, radiation, curtailed) = Curtailed();

            var health = SolarHealth.Estimate(solar, radiation, kWp: 5.0, now: new DateTime(2026, 7, 15), curtailed);

            Assert.InRange(health!.FadePercentPerYear!.Value, -1.1, -0.9);
        }

        [Fact]
        public void Excluding_hours_without_curtailment_changes_nothing()
        {
            var (solar, radiation) = Data(new DateTime(2024, 1, 1), new DateTime(2026, 7, 1), fadePerYear: 1.0);
            var some = new HashSet<DateTime> { new DateTime(2025, 6, 1, 12, 0, 0), new DateTime(2026, 5, 3, 9, 0, 0) };

            var plain = SolarHealth.Estimate(solar, radiation, kWp: 5.0, now: new DateTime(2026, 7, 15));
            var excluded = SolarHealth.Estimate(solar, radiation, kWp: 5.0, now: new DateTime(2026, 7, 15), some);

            // Only the day-to-day ageing inside the two months shifts a little; the fade stays the same.
            Assert.Equal(plain!.FadePercentPerYear!.Value, excluded!.FadePercentPerYear!.Value, 3);
        }
    }
}
