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

        private static SupplierTerms Supplier(double returnCompensation = 0.02, double bonus = 0.0) => new()
        {
            PurchaseCompensation = 0.02,
            ReturnDeliveryCompensation = returnCompensation,
            SolarBonusPercentage = bonus
        };

        private static readonly List<GridFlow> Flows =
        [
            new(new DateTime(2026, 1, 1, 12, 0, 0), 10.0, 0.0, 0.10),
            new(new DateTime(2026, 1, 1, 18, 0, 0), 0.0, 4.0, 0.30)
        ];

        private static FinancialForecast Run(bool netting, SupplierTerms? supplier = null)
            => FinancialForecastService.Calculate("t", new DateTime(2026, 1, 1), new DateTime(2026, 1, 2), Flows,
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
            var f = FinancialForecastService.Calculate("t", new DateTime(2026, 1, 1), new DateTime(2026, 1, 2), Flows,
                _ => Tariffs(false), t => t < switchAt ? Supplier() : Supplier(returnCompensation: -0.02));

            Assert.Equal(4.0 * 0.32, f.ExportRevenueEur, 6);
            Assert.Equal(10.0 * 0.12 * 1.21, f.ImportCostEur, 6);
        }
    }
}
