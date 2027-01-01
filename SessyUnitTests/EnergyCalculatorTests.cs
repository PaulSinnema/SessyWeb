using SessyController.Services;
using SessyData.Model;
using Xunit;

namespace SessyTests.Services
{
    /// <summary>The energy flows, costs and savings every part of the application shares.</summary>
    public class EnergyCalculatorTests
    {
        private static readonly DateTime T0 = new(2027, 1, 1);
        private static readonly EnergyPrice Price = new(Buying: 0.30, Selling: 0.15, BatterySelling: 0.14, StorageTaxRefund: 0.10);

        [Fact]
        public void Meter_and_plan_agree_on_the_same_quarter()
        {
            // House 0.25 kWh, battery delivers 1.0: 0.75 exported.
            var planned = EnergyCalculator.FromPlan(0.0, 1.0, 0.25);

            Assert.Equal(planned, EnergyCalculator.FromMeter(planned.ImportKWh, planned.ExportKWh, 0.0, 1.0));

            // Surplus 0.5 kWh, battery charges 1.0: 0.5 imported.
            planned = EnergyCalculator.FromPlan(1.0, 0.0, -0.5);

            Assert.Equal(planned, EnergyCalculator.FromMeter(planned.ImportKWh, planned.ExportKWh, 1.0, 0.0));
        }

        [Fact]
        public void Cost_prices_solar_and_battery_export_apart()
        {
            var flow = EnergyCalculator.FromMeter(importKWh: 1.0, exportKWh: 3.0, chargeKWh: 0.0, dischargeKWh: 2.0);

            Assert.Equal(1.0 * 0.30 - 1.0 * 0.15 - 2.0 * 0.14 - 2.0 * 0.10, EnergyCalculator.Cost(flow, Price, refundableKWh: 2.0), 9);
            Assert.Equal(1.0 * 0.15 + 2.0 * 0.14 + 2.0 * 0.10, EnergyCalculator.ExportRevenue(flow, Price, refundableKWh: 2.0), 9);
        }

        [Fact]
        public void Savings_are_zero_without_solar_and_battery()
        {
            var flow = EnergyCalculator.FromMeter(importKWh: 2.0, exportKWh: 0.0, chargeKWh: 0.0, dischargeKWh: 0.0);

            Assert.Equal(0.0, EnergyCalculator.Savings(2.0, flow, Price, 0.0), 9);
        }

        [Fact]
        public void Savings_count_the_battery_once()
        {
            // The battery covers the whole house with 1 kWh bought earlier at the same price: nothing gained.
            var charge = EnergyCalculator.FromMeter(1.0, 0.0, 1.0, 0.0);
            var cover = EnergyCalculator.FromMeter(0.0, 0.0, 0.0, 1.0);

            Assert.Equal(0.0, EnergyCalculator.Savings(0.0, charge, Price, 0.0) + EnergyCalculator.Savings(1.0, cover, Price, 0.0), 9);
        }

        [Fact]
        public void Annual_savings_weigh_every_month_equally_and_ignore_a_month_that_just_began()
        {
            var january = Enumerable.Range(0, 96 * 31).Select(i => (T0.AddMinutes(15 * i), 0.01));
            var july = Enumerable.Range(0, 96 * 5).Select(i => (new DateTime(2026, 7, 1).AddMinutes(15 * i), 0.03));
            var august = Enumerable.Range(0, 10).Select(i => (new DateTime(2026, 8, 1).AddMinutes(15 * i), 99.0));

            Assert.Equal(0.02 * 96 * 365.25, EnergyCalculator.AnnualSavings(january.Concat(july).Concat(august)), 6);
        }

        [Fact]
        public void Measured_charge_caps_the_grid_electricity_in_store()
        {
            // 2 kWh charged, 1.6 kWh stored after losses: no more than that can be refunded.
            QuarterlyMeasurement Row(int q, double watts, double socWh) =>
                new() { Time = T0.AddMinutes(15 * q), BatteryPowerWatts = watts, BatteryStateOfChargeWh = socWh };

            var grid = new Dictionary<DateTime, (double importWh, double exportWh)> { [T0] = (2000, 0), [T0.AddMinutes(15)] = (0, 2000) };
            var flows = QuarterlyFactsService.BuildFlows(grid, [Row(0, -8000, 1600), Row(1, 8000, 0)]);

            Assert.Equal(1.6, flows[1].RefundableKWh, 9);
        }

        [Fact]
        public void Market_price_falls_back_to_the_hour()
        {
            var prices = new Dictionary<DateTime, double> { [T0] = 0.10, [T0.AddMinutes(15)] = 0.12 };

            Assert.Equal(0.12, EnergyCalculator.MarketPriceAt(prices, T0.AddMinutes(15)));
            Assert.Equal(0.10, EnergyCalculator.MarketPriceAt(prices, T0.AddMinutes(30)));
            Assert.Null(EnergyCalculator.MarketPriceAt(prices, T0.AddHours(1)));
        }
    }
}
