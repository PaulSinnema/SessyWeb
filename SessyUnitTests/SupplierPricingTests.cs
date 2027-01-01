using SessyController.Services;
using SessyData.Model;
using SessyData.Services;
using Xunit;

namespace SessyTests.Services
{
    /// <summary>
    /// Supplier terms (SupplierTerms) priced together with Taxes, and which taxes and supplier terms
    /// apply at a moment (TariffTimeline). The terms are data, so every supplier rule is tested
    /// through the generic fields, not per supplier.
    /// </summary>
    public class SupplierPricingTests
    {
        private const double Market = 0.10;
        private const double Vat = 1.21;

        private static Taxes Taxes(bool netting, DateTime? time = null, double energyTax = 0.0880) => new()
        {
            Time = time ?? new DateTime(2027, 1, 1),
            EnergyTax = energyTax,
            ValueAddedTax = 21.0,
            Netting = netting
        };

        private static SupplierTerms Supplier(double purchase = 0.015, double ret = 0.0105, double bonus = 0.0,
                                              bool bonusOnBattery = false, bool curtails = false, bool taxCorrection = false,
                                              int supplierId = 1, DateTime? from = null,
                                              bool bonusIncludesCompensation = true, bool compensationDaylightOnly = false) => new()
        {
            EnergySupplierId = supplierId,
            Time = from ?? new DateTime(2000, 1, 1),
            PurchaseCompensation = purchase,
            ReturnDeliveryCompensation = ret,
            SolarBonusPercentage = bonus,
            BonusIncludesCompensation = bonusIncludesCompensation,
            ReturnCompensationDaylightOnly = compensationDaylightOnly,
            SolarBonusOnBatteryExport = bonusOnBattery,
            SupplierCurtails = curtails,
            BatteryTaxCorrection = taxCorrection
        };

        // ── Buying and selling come from the supplier ───────────────────────

        [Fact]
        public void Buy_uses_the_suppliers_purchase_compensation()
        {
            double buy = EnergyPriceCalculator.Buy(Taxes(false), Supplier(purchase: 0.02), Market);

            Assert.Equal((Market + 0.0880 + 0.02) * Vat, buy, 9);
        }

        [Fact]
        public void Sell_without_netting_is_market_minus_return_costs()
        {
            double sell = EnergyPriceCalculator.Sell(Taxes(false), Supplier(ret: 0.0105), Market, isDaylight: false);

            Assert.Equal(Market - 0.0105, sell, 9);
        }

        [Fact]
        public void Negative_return_costs_are_a_compensation()
        {
            double sell = EnergyPriceCalculator.Sell(Taxes(false), Supplier(ret: -0.01504), Market, isDaylight: false);

            Assert.Equal(Market + 0.01504, sell, 9);
        }

        [Fact]
        public void Sell_with_netting_includes_energy_tax_and_vat()
        {
            double sell = EnergyPriceCalculator.Sell(Taxes(true), Supplier(ret: 0.0105), Market, isDaylight: false);

            Assert.Equal((Market + 0.0880 - 0.0105) * Vat, sell, 9);
        }

        // ── Solar bonus ──────────────────────────────────────────────────────

        [Fact]
        public void Solar_bonus_applies_in_daylight_on_market_plus_compensation()
        {
            var supplier = Supplier(ret: -0.01504, bonus: 15.0);

            double sell = EnergyPriceCalculator.Sell(Taxes(false), supplier, Market, isDaylight: true);

            Assert.Equal((Market + 0.01504) * 1.15, sell, 9);
        }

        [Fact]
        public void Solar_bonus_not_at_night_nor_at_a_negative_market_price()
        {
            var supplier = Supplier(ret: -0.01504, bonus: 15.0);

            Assert.Equal(Market + 0.01504, EnergyPriceCalculator.Sell(Taxes(false), supplier, Market, isDaylight: false), 9);
            Assert.Equal(-0.05 + 0.01504, EnergyPriceCalculator.Sell(Taxes(false), supplier, -0.05, isDaylight: true), 9);
        }

        [Fact]
        public void Bonus_over_market_price_alone_when_the_compensation_is_not_included()
        {
            // Frank: (market + ~15%) + compensation; no bonus when the bare market price is not positive.
            var frank = Supplier(ret: -0.01504, bonus: 15.0, bonusIncludesCompensation: false);

            Assert.Equal(Market * 1.15 + 0.01504, EnergyPriceCalculator.Sell(Taxes(false), frank, Market, isDaylight: true), 9);
            Assert.Equal(-0.01 + 0.01504, EnergyPriceCalculator.Sell(Taxes(false), frank, -0.01, isDaylight: true), 9);
        }

        [Fact]
        public void Bonus_condition_includes_the_compensation_when_the_bonus_does()
        {
            // Zonneplan: market -0.01 + compensation 0.0165 is positive, so the 10% applies.
            var zonneplan = Supplier(ret: -0.0165, bonus: 10.0);

            Assert.Equal((-0.01 + 0.0165) * 1.10, EnergyPriceCalculator.Sell(Taxes(false), zonneplan, -0.01, isDaylight: true), 9);
        }

        [Fact]
        public void Compensation_in_daylight_only_is_not_paid_at_night()
        {
            // Zonneplan from 2027: the compensation is part of the daytime Zonnebonus.
            var zonneplan = Supplier(ret: -0.0165, bonus: 10.0, compensationDaylightOnly: true);

            Assert.Equal(Market, EnergyPriceCalculator.Sell(Taxes(false), zonneplan, Market, isDaylight: false), 9);
            Assert.Equal((Market + 0.0165) * 1.10, EnergyPriceCalculator.Sell(Taxes(false), zonneplan, Market, isDaylight: true), 9);
        }

        [Fact]
        public void Battery_export_gets_no_bonus_unless_the_supplier_grants_it()
        {
            var noBattery = Supplier(ret: -0.0165, bonus: 10.0, bonusOnBattery: false);
            var withBattery = Supplier(ret: -0.0165, bonus: 10.0, bonusOnBattery: true);

            Assert.Equal(Market + 0.0165, EnergyPriceCalculator.BatterySell(Taxes(false), noBattery, Market, isDaylight: true), 9);
            Assert.Equal((Market + 0.0165) * 1.10, EnergyPriceCalculator.BatterySell(Taxes(false), withBattery, Market, isDaylight: true), 9);
        }

        [Fact]
        public void Battery_export_equals_solar_export_without_a_bonus()
        {
            var supplier = Supplier(ret: 0.0105);

            Assert.Equal(EnergyPriceCalculator.Sell(Taxes(false), supplier, Market, true),
                         EnergyPriceCalculator.BatterySell(Taxes(false), supplier, Market, true), 9);
        }

        // ── Storage tax refund (dubbele energiebelasting) ────────────────────

        [Fact]
        public void Storage_refund_is_energy_tax_incl_vat_without_netting_and_with_correction()
        {
            double refund = EnergyPriceCalculator.StorageTaxRefund(Taxes(false), Supplier(taxCorrection: true));

            Assert.Equal(0.0880 * Vat, refund, 9);
        }

        [Fact]
        public void No_storage_refund_while_netting()
        {
            Assert.Equal(0.0, EnergyPriceCalculator.StorageTaxRefund(Taxes(true), Supplier(taxCorrection: true)));
        }

        [Fact]
        public void No_storage_refund_when_the_supplier_does_not_correct()
        {
            Assert.Equal(0.0, EnergyPriceCalculator.StorageTaxRefund(Taxes(false), Supplier(taxCorrection: false)));
        }

        [Fact]
        public void Prices_bundles_every_price_consistently()
        {
            var taxes = Taxes(false);
            var supplier = Supplier(ret: -0.01504, bonus: 15.0, taxCorrection: true);

            var prices = EnergyPriceCalculator.Prices(taxes, supplier, Market, isDaylight: true);

            Assert.Equal(EnergyPriceCalculator.Buy(taxes, supplier, Market), prices.Buying, 9);
            Assert.Equal(EnergyPriceCalculator.Sell(taxes, supplier, Market, true), prices.Selling, 9);
            Assert.Equal(EnergyPriceCalculator.BatterySell(taxes, supplier, Market, true), prices.BatterySelling, 9);
            Assert.Equal(EnergyPriceCalculator.StorageTaxRefund(taxes, supplier), prices.StorageTaxRefund, 9);
        }

        [Fact]
        public void Overhead_only_affects_buying_and_netted_selling()
        {
            var supplier = Supplier();

            Assert.Equal(EnergyPriceCalculator.Buy(Taxes(false), supplier, Market) + 0.01 * Vat,
                         EnergyPriceCalculator.Buy(Taxes(false), supplier, Market, overhead: 0.01), 9);
            Assert.Equal(EnergyPriceCalculator.Sell(Taxes(false), supplier, Market, false),
                         EnergyPriceCalculator.Sell(Taxes(false), supplier, Market, false, overhead: 0.01), 9);
        }

        [Fact]
        public void EnergyPrice_two_argument_constructor_prices_battery_like_solar()
        {
            var price = new EnergyPrice(0.30, 0.10);

            Assert.Equal(0.10, price.BatterySelling);
            Assert.Equal(0.0, price.StorageTaxRefund);
        }

        [Fact]
        public void No_supplier_means_no_compensation()
        {
            double buy = EnergyPriceCalculator.Buy(Taxes(false), TariffTimeline.NoTerms, Market);
            double sell = EnergyPriceCalculator.Sell(Taxes(false), TariffTimeline.NoTerms, Market, true);

            Assert.Equal((Market + 0.0880) * Vat, buy, 9);
            Assert.Equal(Market, sell, 9);
        }

        // ── Which taxes and supplier terms apply when ───────────────────────

        private static readonly EnergySupplier Frank = new() { Id = 1, Name = "Frank Energie" };
        private static readonly EnergySupplier Zonneplan = new() { Id = 2, Name = "Zonneplan" };

        private static SupplierContract Contract(DateTime time, EnergySupplier supplier) =>
            new() { Time = time, EnergySupplierId = supplier.Id };

        private static TariffTimeline Timeline(IEnumerable<Taxes> taxes, IEnumerable<SupplierTerms> terms, params SupplierContract[] contracts) =>
            new(taxes, new[] { Frank, Zonneplan }, terms, contracts);

        [Fact]
        public void Taxes_and_terms_each_follow_their_own_date()
        {
            var taxes2026 = Taxes(true, new DateTime(2026, 1, 1), 0.0916);
            var taxes2027 = Taxes(false, new DateTime(2027, 1, 1), 0.0880);
            var standard = Supplier(supplierId: 1, ret: 0.0105, from: new DateTime(2025, 1, 1));
            var slim = Supplier(supplierId: 1, ret: -0.01504, bonus: 15.0, curtails: true, from: new DateTime(2027, 1, 15));

            var timeline = Timeline(new[] { taxes2027, taxes2026 }, new[] { slim, standard }, Contract(new DateTime(2025, 1, 1), Frank));

            Assert.Same(taxes2026, timeline.TaxesAt(new DateTime(2026, 12, 31, 23, 45, 0)));
            Assert.Same(taxes2027, timeline.TaxesAt(new DateTime(2027, 1, 1)));
            Assert.Same(standard, timeline.TermsAt(new DateTime(2027, 1, 14, 23, 45, 0)));
            Assert.Same(slim, timeline.TermsAt(new DateTime(2027, 1, 15)));
            Assert.Same(Frank, timeline.SupplierAt(new DateTime(2027, 6, 1)));
        }

        [Fact]
        public void New_terms_of_the_same_supplier_need_no_new_contract()
        {
            var timeline = Timeline(new[] { Taxes(false) },
                new[] { Supplier(supplierId: 1, ret: 0.0105, from: new DateTime(2025, 1, 1)),
                        Supplier(supplierId: 1, ret: -0.01504, bonus: 15.0, from: new DateTime(2027, 3, 1)) },
                Contract(new DateTime(2025, 1, 1), Frank));

            var before = new DateTime(2027, 2, 28, 12, 0, 0);
            var after = new DateTime(2027, 3, 1, 12, 0, 0);

            Assert.Equal(Market - 0.0105, EnergyPriceCalculator.Sell(timeline.TaxesAt(before)!, timeline.TermsAt(before), Market, true), 9);
            Assert.Equal((Market + 0.01504) * 1.15, EnergyPriceCalculator.Sell(timeline.TaxesAt(after)!, timeline.TermsAt(after), Market, true), 9);
        }

        [Fact]
        public void Switching_supplier_uses_the_new_suppliers_terms()
        {
            var frankTerms = Supplier(supplierId: 1, ret: 0.0105);
            var zonneplanTerms = Supplier(supplierId: 2, ret: -0.0165, bonus: 10.0);

            var timeline = Timeline(new[] { Taxes(false) }, new[] { frankTerms, zonneplanTerms },
                Contract(new DateTime(2025, 1, 1), Frank), Contract(new DateTime(2027, 4, 1), Zonneplan));

            Assert.Same(frankTerms, timeline.TermsAt(new DateTime(2027, 3, 31, 23, 45, 0)));
            Assert.Same(zonneplanTerms, timeline.TermsAt(new DateTime(2027, 4, 1)));
            Assert.Same(Zonneplan, timeline.SupplierAt(new DateTime(2027, 4, 1)));
        }

        [Fact]
        public void Terms_of_a_supplier_without_contract_are_never_used()
        {
            // Zonneplan changes its terms while Frank is contracted: nothing changes.
            var frankTerms = Supplier(supplierId: 1, ret: 0.0105);
            var timeline = Timeline(new[] { Taxes(false) },
                new[] { frankTerms, Supplier(supplierId: 2, ret: -0.0165, bonus: 10.0, from: new DateTime(2027, 2, 1)) },
                Contract(new DateTime(2025, 1, 1), Frank));

            Assert.Same(frankTerms, timeline.TermsAt(new DateTime(2027, 6, 1)));
        }

        [Fact]
        public void Before_the_first_contract_or_terms_there_is_no_supplier()
        {
            var timeline = Timeline(new[] { Taxes(false, new DateTime(2027, 1, 1)) },
                new[] { Supplier(supplierId: 1, from: new DateTime(2027, 2, 1)) },
                Contract(new DateTime(2027, 1, 1), Frank));

            Assert.Null(timeline.TaxesAt(new DateTime(2026, 6, 1)));
            Assert.Null(timeline.SupplierAt(new DateTime(2026, 6, 1)));
            Assert.Same(TariffTimeline.NoTerms, timeline.TermsAt(new DateTime(2026, 6, 1)));
            // Contracted, but the supplier's first terms start later.
            Assert.Same(Frank, timeline.SupplierAt(new DateTime(2027, 1, 15)));
            Assert.Same(TariffTimeline.NoTerms, timeline.TermsAt(new DateTime(2027, 1, 15)));
        }

        [Fact]
        public void Records_without_a_date_are_ignored()
        {
            var terms = Supplier(supplierId: 1);
            var timeline = Timeline(new[] { new Taxes { Time = null } },
                new[] { terms, new SupplierTerms { EnergySupplierId = 1, Time = null, ReturnDeliveryCompensation = 9.0 } },
                new SupplierContract { Time = null, EnergySupplierId = 2 }, Contract(new DateTime(2025, 1, 1), Frank));

            Assert.False(timeline.HasTaxes);
            Assert.Same(terms, timeline.TermsAt(new DateTime(2026, 6, 1)));
        }

        [Fact]
        public void A_contract_for_an_unknown_supplier_has_no_terms()
        {
            var timeline = new TariffTimeline(new[] { Taxes(false) }, Array.Empty<EnergySupplier>(),
                new[] { Supplier(supplierId: 1) }, new[] { new SupplierContract { Time = new DateTime(2025, 1, 1), EnergySupplierId = 5 } });

            Assert.Null(timeline.SupplierAt(new DateTime(2026, 1, 1)));
            Assert.Same(TariffTimeline.NoTerms, timeline.TermsAt(new DateTime(2026, 1, 1)));
        }

        [Fact]
        public void SupplierContract_update_copies_date_and_supplier_only()
        {
            var target = new SupplierContract { Id = 7, Time = new DateTime(2026, 1, 1), EnergySupplierId = 1 };
            var source = new SupplierContract { Id = 99, Time = new DateTime(2027, 1, 1), EnergySupplierId = 3, EnergySupplier = Frank };

            target.Update(source);

            Assert.Equal(7, target.Id);
            Assert.Equal(new DateTime(2027, 1, 1), target.Time);
            Assert.Equal(3, target.EnergySupplierId);
            Assert.Null(target.EnergySupplier);
        }

        [Fact]
        public void SupplierTerms_update_copies_every_value_but_not_the_identity()
        {
            var target = new SupplierTerms { Id = 4, EnergySupplierId = 1 };
            var source = Supplier(purchase: 0.02, ret: -0.03, bonus: 12.0, bonusOnBattery: true, curtails: true, taxCorrection: true,
                                  supplierId: 2, from: new DateTime(2027, 5, 1), bonusIncludesCompensation: false, compensationDaylightOnly: true);
            source.Id = 77;
            source.EnergySupplier = Zonneplan;

            target.Update(source);

            Assert.Equal(4, target.Id);
            Assert.Null(target.EnergySupplier);
            Assert.Equal(2, target.EnergySupplierId);
            Assert.Equal(new DateTime(2027, 5, 1), target.Time);
            Assert.Equal((0.02, -0.03, 12.0, true, true, true),
                (target.PurchaseCompensation, target.ReturnDeliveryCompensation, target.SolarBonusPercentage,
                 target.SolarBonusOnBatteryExport, target.SupplierCurtails, target.BatteryTaxCorrection));
            Assert.Equal((false, true), (target.BonusIncludesCompensation, target.ReturnCompensationDaylightOnly));
        }

        [Fact]
        public void EnergySupplier_update_copies_the_name_only()
        {
            var target = new EnergySupplier { Id = 1, Name = "Old" };
            target.Update(new EnergySupplier { Id = 9, Name = "New" });

            Assert.Equal((1, "New"), (target.Id, target.Name));
        }
    }
}
