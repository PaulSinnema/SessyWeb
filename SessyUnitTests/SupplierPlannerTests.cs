using SessyController.Services;
using SessyController.Services.Items;
using SessyController.Services.Optimization;
using SessyData.Model;
using Xunit;

namespace SessyTests.Services
{
    /// <summary>
    /// The planner side of the supplier terms: battery export priced on its own (no solar bonus
    /// where the supplier withholds it) and the storage tax refund on grid electricity that is
    /// stored and returned, but never on stored solar.
    /// </summary>
    public class SupplierPlannerTests
    {
        private const double CapacityKWh = 10.0;
        private const double Refund = 0.0880 * 1.21;    // 2027 energy tax incl. VAT
        private static readonly DateTime Start = new(2027, 1, 12, 0, 0, 0);

        private static SessyOptions Options(double stockGridShare = 0.0) =>
            new(QuarterMinutes: 15, CycleCostEurPerKWh: 0.01, StockGridShare: stockGridShare);

        private static BatterySpec Spec(double initialSocKWh = 0.0) =>
            new(CapacityKWh, initialSocKWh, MaxChargeKW: 4.0, MaxDischargeKW: 4.0, ChargeEfficiency: 0.95, DischargeEfficiency: 0.95);

        private static List<SocBound> Bounds(List<PricePoint> prices) =>
            prices.Select(p => new SocBound(p.Start, 0.0, CapacityKWh)).ToList();

        private static PricePoint Q(int i, double buy, double sell, double netLoadWh = 0.0, double? batterySell = null, double refund = 0.0) =>
            new(Start.AddMinutes(15 * i), buy, sell, netLoadWh, netLoadWh < 0 ? -netLoadWh : 0.0,
                BatterySellEurPerKWh: batterySell, StorageTaxRefundEurPerKWh: refund);

        private static PlanResult Solve(List<PricePoint> prices, double initialSocKWh = 0.0, double stockGridShare = 0.0)
            => BatteryGreedyPlanner.Solve(prices, Spec(initialSocKWh), Options(stockGridShare), Bounds(prices))!;

        private static double Charged(PlanResult plan) => plan.Plan.Sum(p => p.ChargeKW) * 0.25;
        private static double Discharged(PlanResult plan) => plan.Plan.Sum(p => p.DischargeKW) * 0.25;

        /// <summary>Night at 0,30 all-in, evening export at 0,30: without the refund the round trip loses money.</summary>
        private static List<PricePoint> GridTrade(double refund)
        {
            var prices = new List<PricePoint>();
            for (int i = 0; i < 8; i++) prices.Add(Q(i, buy: 0.30, sell: 0.20, refund: refund));
            for (int i = 8; i < 12; i++) prices.Add(Q(i, buy: 0.45, sell: 0.30, refund: refund));
            return prices;
        }

        [Fact]
        public void Without_refund_grid_charge_for_export_does_not_pay()
        {
            var plan = Solve(GridTrade(refund: 0.0));

            Assert.True(Charged(plan) < 0.01, $"charged {Charged(plan):F2} kWh");
            Assert.True(Discharged(plan) < 0.01);
        }

        [Fact]
        public void Refund_makes_grid_charge_for_export_pay()
        {
            var plan = Solve(GridTrade(refund: Refund));

            Assert.True(Charged(plan) > 1.0, $"charged only {Charged(plan):F2} kWh");
            Assert.Contains(plan.Plan.Take(8), p => p.Mode == ActionMode.Charge);
            Assert.Contains(plan.Plan.Skip(8), p => p.Mode == ActionMode.Discharge);
        }

        [Fact]
        public void Objective_includes_the_refund()
        {
            var withRefund = Solve(GridTrade(refund: Refund));

            // Same schedule scored without the refund would lose money; the reported objective is positive.
            Assert.True(withRefund.ObjectiveEur > 0.0, $"objective {withRefund.ObjectiveEur:F4}");
        }

        [Fact]
        public void Stored_solar_earns_no_refund()
        {
            // Midday surplus sells at 0,20 now; the battery could return it at 0,19 in the evening.
            // Only a refund wrongly granted on solar would make storing it look profitable.
            var prices = new List<PricePoint>();
            // Grid charging costs more than export plus refund earns, so only solar could be stored.
            for (int i = 0; i < 8; i++) prices.Add(Q(i, buy: 0.40, sell: 0.20, netLoadWh: -1000.0, refund: Refund));
            for (int i = 8; i < 12; i++) prices.Add(Q(i, buy: 0.40, sell: 0.19, refund: Refund));
            var withoutRefund = prices.Select(p => p with { StorageTaxRefundEurPerKWh = 0.0 }).ToList();

            var plan = Solve(prices);

            var reference = Solve(withoutRefund);

            // The refund on offer changes neither the plan nor what it is worth.
            Assert.Equal(Charged(reference), Charged(plan), 6);
            Assert.Equal(Discharged(reference), Discharged(plan), 6);
            Assert.Equal(reference.ObjectiveEur, plan.ObjectiveEur, 6);
        }

        [Fact]
        public void Battery_export_without_bonus_can_make_a_trade_unprofitable()
        {
            // Solar export would earn 0,33 incl. bonus; battery energy only 0,27.
            List<PricePoint> Prices(double? batterySell)
            {
                var prices = new List<PricePoint>();
                for (int i = 0; i < 8; i++) prices.Add(Q(i, buy: 0.25, sell: 0.10, batterySell: batterySell));
                for (int i = 8; i < 12; i++) prices.Add(Q(i, buy: 0.45, sell: 0.33, batterySell: batterySell == null ? null : 0.27));
                return prices;
            }

            Assert.True(Charged(Solve(Prices(batterySell: null))) > 1.0, "with the bonus on battery energy the trade pays");
            Assert.True(Charged(Solve(Prices(batterySell: 0.10))) < 0.01, "without it the trade must not be made");
        }

        [Fact]
        public void Battery_sell_defaults_to_the_selling_price()
        {
            var p = Q(0, buy: 0.30, sell: 0.20);

            Assert.Equal(0.20, p.BatterySell());
            Assert.Equal(0.15, (p with { BatterySellEurPerKWh = 0.15 }).BatterySell());
        }

        /// <summary>Stock that only pays when returned with the refund: sell price below the wear floor.</summary>
        private static List<PricePoint> StockExport()
        {
            var prices = new List<PricePoint>();
            for (int i = 0; i < 8; i++) prices.Add(Q(i, buy: 0.60, sell: 0.005, refund: Refund));
            return prices;
        }

        [Fact]
        public void Grid_charged_stock_is_returned_for_the_refund()
        {
            var plan = Solve(StockExport(), initialSocKWh: 5.0, stockGridShare: 1.0);

            Assert.True(Discharged(plan) > 1.0, $"returned only {Discharged(plan):F2} kWh");
        }

        [Fact]
        public void Solar_stock_is_not_returned_for_a_refund_it_does_not_earn()
        {
            var plan = Solve(StockExport(), initialSocKWh: 5.0, stockGridShare: 0.0);

            Assert.True(Discharged(plan) < 0.01, $"returned {Discharged(plan):F2} kWh of solar stock");
        }

        /// <summary>Market prices and house load of 2 January 2027, 14:00-24:00.</summary>
        private static readonly double[] EveningMarket =
        [
            0.116, 0.127, 0.135, 0.148, 0.139, 0.150, 0.152, 0.159, 0.154, 0.162, 0.162, 0.164, 0.167, 0.169, 0.170, 0.171, 0.169, 0.169, 0.168, 0.167,
            0.170, 0.170, 0.167, 0.166, 0.164, 0.162, 0.160, 0.154, 0.153, 0.152, 0.150, 0.144, 0.152, 0.150, 0.150, 0.146, 0.145, 0.140, 0.131, 0.114
        ];

        private static readonly double[] EveningLoadWh =
        [
            101, 76, 73, 103, 88, 102, 134, 191, 203, 325, 325, 359, 286, 243, 243, 216, 243, 243, 246, 286,
            224, 224, 224, 224, 233, 233, 233, 233, 226, 226, 226, 226, 236, 236, 236, 236, 220, 220, 220, 220
        ];

        private static readonly SupplierTerms Frank = new()
        {
            PurchaseCompensation = 0.015, ReturnDeliveryCompensation = -0.01504, BatteryTaxCorrection = true, BonusIncludesCompensation = false
        };

        private static readonly SupplierTerms Zonneplan = new()
        {
            PurchaseCompensation = 0.01653, ReturnDeliveryCompensation = -0.01653, SolarBonusPercentage = 10.0,
            BatteryTaxCorrection = true, ReturnCompensationDaylightOnly = true
        };

        /// <summary>kWh the battery returns to the grid that evening, with a full, mostly grid-charged store.</summary>
        private static double EveningExportKWh(SupplierTerms supplier, bool taxCorrection)
        {
            var taxes = new Taxes { EnergyTax = 0.088, ValueAddedTax = 21.0, Netting = false };
            var start = new DateTime(2027, 1, 2, 14, 0, 0);
            var prices = EveningMarket.Select((market, i) =>
            {
                var time = start.AddMinutes(15 * i);
                bool daylight = time.TimeOfDay < new TimeSpan(16, 38, 0);
                var price = EnergyCalculator.Prices(taxes, supplier, market, daylight);

                return new PricePoint(time, price.Buying, price.Selling, EveningLoadWh[i], 0.0,
                    BatterySellEurPerKWh: price.BatterySelling, StorageTaxRefundEurPerKWh: taxCorrection ? price.StorageTaxRefund : 0.0);
            }).ToList();

            // Measured curve: covering the house at 900 W loses some 30 %, full power 9 %.
            var spec = new BatterySpec(16.2, 14.8, 6.0, 5.1, 0.92, 0.91, Efficiency: new EfficiencyCurve(0.931, 0.167, 0.958, 0.229, 388));
            var options = new SessyOptions(15, 0.0, FutureValueDiscountPerHour: 0.003, ReservationPriceEurPerKWh: 0.211,
                AllowCarryForward: true, StockGridShare: 0.83);
            var bounds = prices.Select(p => new SocBound(p.Start, 0.162, 16.2)).ToList();

            var plan = BatteryGreedyPlanner.Solve(prices, spec, options, bounds)!;

            return plan.Plan.Select((p, i) => Math.Max(0.0, p.DischargeKW * 0.25 - EveningLoadWh[i] / 1000.0)).Sum();
        }

        [Fact]
        public void Evening_peak_sells_grid_stock_when_the_supplier_refunds_the_tax()
        {
            // Full power with the refund beats covering the house at low power all evening.
            Assert.True(EveningExportKWh(Frank, taxCorrection: true) > 5.0, $"Frank {EveningExportKWh(Frank, true):F2} kWh");
            Assert.True(EveningExportKWh(Zonneplan, taxCorrection: true) > 5.0, $"Zonneplan {EveningExportKWh(Zonneplan, true):F2} kWh");
        }

        [Fact]
        public void Evening_peak_is_kept_when_the_supplier_does_not_refund_the_tax()
        {
            Assert.True(EveningExportKWh(Frank, taxCorrection: false) < 0.5, $"Frank {EveningExportKWh(Frank, false):F2} kWh");
            Assert.True(EveningExportKWh(Zonneplan, taxCorrection: false) < 0.5, $"Zonneplan {EveningExportKWh(Zonneplan, false):F2} kWh");
        }

        [Fact]
        public void House_cover_is_not_disturbed_by_the_refund()
        {
            // A house deficit at a high price is still covered first: the refund is only for export.
            var prices = new List<PricePoint>();
            for (int i = 0; i < 4; i++) prices.Add(Q(i, buy: 0.60, sell: 0.10, netLoadWh: 500.0, refund: Refund));

            var plan = Solve(prices, initialSocKWh: 3.0, stockGridShare: 1.0);

            Assert.All(plan.Plan, p => Assert.NotEqual(ActionMode.Charge, p.Mode));
            Assert.True(Discharged(plan) > 1.99, $"covered only {Discharged(plan):F2} kWh of the house");
        }
    }
}
