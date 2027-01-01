using System;
using System.Collections.Generic;
using SessyController.Services;
using SessyData.Model;
using Xunit;

namespace SessyTests.Services
{
    public class FinancialForecastTests
    {
        private static Taxes Tariffs(bool netting) => new()
        {
            Time = new DateTime(2026, 1, 1),
            EnergyTax = 0.10,
            ValueAddedTax = 21.0,
            TaxReduction = 365.0,
            NetManagementCost = 365.0,
            FixedTransportFee = 0.0,
            CapacityTransportFee = 0.0,
            Netting = netting
        };

        private static SupplierTerms Supplier(double returnCompensation = 0.02, double bonus = 0.0,
                                              bool taxCorrection = false, bool bonusOnBattery = false) => new()
        {
            PurchaseCompensation = 0.02,
            ReturnDeliveryCompensation = returnCompensation,
            SolarBonusPercentage = bonus,
            BatteryTaxCorrection = taxCorrection,
            SolarBonusOnBatteryExport = bonusOnBattery
        };

        private static readonly List<GridFlow> Flows =
        [
            new(new DateTime(2026, 1, 1, 12, 0, 0), 10.0, 0.0, 0.10),
            new(new DateTime(2026, 1, 1, 18, 0, 0), 0.0, 4.0, 0.30)
        ];

        private static FinancialForecast Run(bool netting, SupplierTerms? supplier = null)
            => EnergyCalculator.YearlyBill("t", new DateTime(2026, 1, 1), new DateTime(2026, 1, 2), Flows,
                _ => Tariffs(netting), _ => supplier ?? Supplier());

        [Fact]
        public void Netting_TaxOnNetAndVatOnExport()
        {
            var f = Run(netting: true);

            Assert.Equal(10.0 * 0.12 * 1.21, f.ImportCostEur, 6);
            Assert.Equal(4.0 * 0.28 * 1.21, f.ExportRevenueEur, 6);
            Assert.Equal(6.0 * 0.10 * 1.21, f.EnergyTaxEur, 6);
            Assert.Equal(1.0 * 1.21, f.FixedCostsEur, 6);
            Assert.Equal(1.0 * 1.21, f.TaxReductionEur, 6);
        }

        [Fact]
        public void NegativeReturnDeliveryCosts_AreACompensation()
        {
            var compensation = Run(netting: true, Supplier(returnCompensation: -0.02));

            Assert.Equal(4.0 * 0.32 * 1.21, compensation.ExportRevenueEur, 6);
        }

        [Fact]
        public void NoNetting_TaxOnImportAndNoVatOnExport()
        {
            var f = Run(netting: false);

            Assert.Equal(4.0 * 0.28, f.ExportRevenueEur, 6);
            Assert.Equal(10.0 * 0.10 * 1.21, f.EnergyTaxEur, 6);
            Assert.True(f.TotalEur > Run(netting: true).TotalEur);
        }

        [Fact]
        public void SupplierChange_MidPeriod_PricesEachFlowAtItsOwnSupplier()
        {
            // Export at 18:00 falls under the second supplier, which pays instead of charging.
            var switchAt = new DateTime(2026, 1, 1, 15, 0, 0);
            var f = EnergyCalculator.YearlyBill("t", new DateTime(2026, 1, 1), new DateTime(2026, 1, 2), Flows,
                _ => Tariffs(false), t => t < switchAt ? Supplier() : Supplier(returnCompensation: -0.02));

            Assert.Equal(4.0 * 0.32, f.ExportRevenueEur, 6);
            Assert.Equal(10.0 * 0.12 * 1.21, f.ImportCostEur, 6);
        }

        // ── Battery energy: storage tax refund and solar bonus ─────────────

        private static readonly DateTime Day = new(2026, 1, 1);

        private static FinancialForecast Battery(bool netting, SupplierTerms supplier, params GridFlow[] flows)
            => EnergyCalculator.YearlyBill("t", Day, Day.AddDays(1), flows, _ => Tariffs(netting), _ => supplier);

        // Night: 5 kWh from the grid into the battery. Evening: battery returns 4 kWh to the grid.
        private static readonly GridFlow GridCharge = new(Day.AddHours(3), 5.0, 0.0, 0.10, false, BatteryChargeKWh: 5.0);
        private static readonly GridFlow BatteryExport = new(Day.AddHours(19), 0.0, 4.0, 0.30, false, BatteryDischargeKWh: 4.0);

        [Fact]
        public void Grid_charged_battery_export_earns_the_refund()
        {
            var f = Battery(false, Supplier(taxCorrection: true), GridCharge, BatteryExport);

            Assert.Equal(4.0 * 0.10 * 1.21, f.StorageTaxRefundEur, 6);
            Assert.Equal(Battery(false, Supplier(), GridCharge, BatteryExport).TotalEur - f.StorageTaxRefundEur, f.TotalEur, 6);
        }

        [Fact]
        public void No_refund_with_netting_or_without_the_correction()
        {
            Assert.Equal(0.0, Battery(true, Supplier(taxCorrection: true), GridCharge, BatteryExport).StorageTaxRefundEur);
            Assert.Equal(0.0, Battery(false, Supplier(taxCorrection: false), GridCharge, BatteryExport).StorageTaxRefundEur);
        }

        [Fact]
        public void Stored_solar_earns_no_refund()
        {
            // Midday: 5 kWh solar into the battery while exporting the rest, no import.
            var solarCharge = new GridFlow(Day.AddHours(12), 0.0, 1.0, 0.05, true, BatteryChargeKWh: 5.0);
            var f = Battery(false, Supplier(taxCorrection: true), solarCharge, BatteryExport);

            Assert.Equal(0.0, f.StorageTaxRefundEur, 9);
        }

        [Fact]
        public void Mixed_stock_refunds_no_more_than_was_charged_from_the_grid()
        {
            // 3 kWh grid + 1 kWh solar in store, all 4 kWh returned: 3 kWh was taxed.
            var grid = new GridFlow(Day.AddHours(3), 3.0, 0.0, 0.10, false, BatteryChargeKWh: 3.0);
            var solar = new GridFlow(Day.AddHours(12), 0.0, 0.0, 0.05, true, BatteryChargeKWh: 1.0);

            var f = Battery(false, Supplier(taxCorrection: true), grid, solar, BatteryExport);

            Assert.Equal(3.0 * 0.10 * 1.21, f.StorageTaxRefundEur, 6);
        }

        [Fact]
        public void Losses_are_not_refunded()
        {
            var taxes = Tariffs(false);
            var supplier = Supplier(taxCorrection: true);
            var drained = new GridFlow(Day.AddHours(19), 0.0, 5.0, 0.30, false, BatteryDischargeKWh: 5.0);

            var f = EnergyCalculator.YearlyBill("t", Day, Day.AddDays(1), [GridCharge, drained], _ => taxes, _ => supplier, roundTrip: 0.8);

            Assert.Equal(5.0 * 0.8 * 0.10 * 1.21, f.StorageTaxRefundEur, 6);
        }

        [Fact]
        public void Battery_covering_the_house_earns_no_refund()
        {
            // Discharge to the house only: nothing crosses the meter outwards.
            var house = new GridFlow(Day.AddHours(19), 0.0, 0.0, 0.30, false, BatteryDischargeKWh: 4.0);

            Assert.Equal(0.0, Battery(false, Supplier(taxCorrection: true), GridCharge, house).StorageTaxRefundEur, 9);
        }

        [Fact]
        public void Charging_with_more_than_the_import_counts_the_rest_as_solar()
        {
            // 2 kWh imported while charging 4 kWh: half grid, half solar.
            var charge = new GridFlow(Day.AddHours(10), 2.0, 0.0, 0.10, true, BatteryChargeKWh: 4.0);
            var export = new GridFlow(Day.AddHours(19), 0.0, 4.0, 0.30, false, BatteryDischargeKWh: 4.0);

            Assert.Equal(4.0 * 0.5 * 0.10 * 1.21, Battery(false, Supplier(taxCorrection: true), charge, export).StorageTaxRefundEur, 6);
        }

        [Fact]
        public void The_house_draws_on_the_grid_electricity_first()
        {
            // 3 kWh grid in store: 1 kWh to the house, then 2.5 kWh exported, of which 2 kWh is left to refund.
            double stock = 3.0;
            double refundable = EnergyCalculator.Refundable(ref stock, EnergyCalculator.FromMeter(0.0, 2.5, 0.0, 3.5), 1.0, 1.0);

            Assert.Equal(2.0, refundable, 9);
            Assert.Equal(0.0, stock, 9);
        }

        [Fact]
        public void Solar_bonus_goes_to_solar_export_only()
        {
            // Daylight: 3 kWh exported, 1 kWh of it from the battery.
            var flow = new GridFlow(Day.AddHours(13), 0.0, 3.0, 0.10, true, BatteryDischargeKWh: 1.0);

            var f = Battery(false, Supplier(returnCompensation: -0.02, bonus: 10.0), flow);

            double solar = 2.0 * (0.10 + 0.02) * 1.10, battery = 1.0 * (0.10 + 0.02);
            Assert.Equal(solar + battery, f.ExportRevenueEur, 6);
        }

        [Fact]
        public void Solar_bonus_on_battery_export_when_the_supplier_grants_it()
        {
            var flow = new GridFlow(Day.AddHours(13), 0.0, 3.0, 0.10, true, BatteryDischargeKWh: 1.0);

            var f = Battery(false, Supplier(returnCompensation: -0.02, bonus: 10.0, bonusOnBattery: true), flow);

            Assert.Equal(3.0 * (0.10 + 0.02) * 1.10, f.ExportRevenueEur, 6);
        }
    }
}
