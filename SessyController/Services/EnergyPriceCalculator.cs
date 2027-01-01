using SessyData.Model;

namespace SessyController.Services
{
    /// <summary>
    /// Pure, side-effect-free energy price formulas. Kept separate from CalculationService
    /// (which handles caching and data access) so the price rules can be unit-tested
    /// directly and are defined in exactly one place. Taxes come from Taxes, everything the
    /// supplier charges or pays from EnergySupplier; no supplier is special-cased in code.
    ///
    /// Buying (always):
    ///   (marketPrice + overhead + energyTax + purchaseCompensation) * vatFactor
    ///
    /// Selling WITH netting (until 01-01-2027):
    ///   (marketPrice + overhead + energyTax + returnCompensation) * vatFactor
    ///   (returnCompensation is stored as a negative value)
    ///
    /// Selling WITHOUT netting (from 01-01-2027):
    ///   marketPrice + returnCompensation
    ///   (no energy tax, no overhead, no VAT)
    ///
    /// Solar bonus: while selling in daylight, the bonus percentage is added to the compensation before
    /// either formula above runs. Its base follows the supplier: market price + compensation, paid when
    /// that sum is positive (Zonneplan: €0.08 + €0.02 = €0.10, 10% = €0.01), or the market price alone,
    /// paid when it is positive (Frank). A supplier can also pay the compensation in daylight only
    /// (Zonneplan from 2027: part of the Zonnebonus). 0% (the default) leaves both formulas unchanged.
    ///
    /// Battery export: the same selling price, but the bonus only when the supplier grants it on
    /// battery energy, and without netting the energy tax of grid electricity that was stored and
    /// returned can be refunded (StorageTaxRefund) when the supplier corrects it.
    /// </summary>
    public static class EnergyPriceCalculator
    {
        /// <summary>Every price of one quarter at the given taxes and supplier terms.</summary>
        public static EnergyPrice Prices(Taxes taxes, SupplierTerms supplier, double marketPrice, bool isDaylight, double overhead = 0.0)
            => new(Buy(taxes, supplier, marketPrice, overhead),
                   Sell(taxes, supplier, marketPrice, isDaylight, overhead),
                   BatterySell(taxes, supplier, marketPrice, isDaylight, overhead),
                   StorageTaxRefund(taxes, supplier));

        /// <summary>Buying price (EUR/kWh) at the given tariffs.</summary>
        public static double Buy(Taxes taxes, SupplierTerms supplier, double marketPrice, double overhead = 0.0)
            => Calculate(marketPrice, overhead, taxes.EnergyTax, supplier.PurchaseCompensation, taxes.VatFactor,
                         buying: true, netting: taxes.Netting);

        /// <summary>Selling price (EUR/kWh) of returned solar energy, incl. the solar bonus in daylight.</summary>
        public static double Sell(Taxes taxes, SupplierTerms supplier, double marketPrice, bool isDaylight, double overhead = 0.0)
            => SellAt(taxes, supplier, marketPrice, isDaylight, overhead, supplier.SolarBonusPercentage);

        /// <summary>Selling price (EUR/kWh) of energy the battery returns: the bonus only where the supplier grants it on battery energy.</summary>
        public static double BatterySell(Taxes taxes, SupplierTerms supplier, double marketPrice, bool isDaylight, double overhead = 0.0)
            => SellAt(taxes, supplier, marketPrice, isDaylight, overhead,
                      supplier.SolarBonusOnBatteryExport ? supplier.SolarBonusPercentage : 0.0);

        /// <summary>
        /// Energy tax incl. VAT refunded per kWh of grid electricity that was stored in the battery
        /// and returned. 0 with netting (netting already clears it) or when the supplier does not correct it.
        /// </summary>
        public static double StorageTaxRefund(Taxes taxes, SupplierTerms supplier)
            => !taxes.Netting && supplier.BatteryTaxCorrection ? taxes.EnergyTax * taxes.VatFactor : 0.0;

        private static double SellAt(Taxes taxes, SupplierTerms supplier, double marketPrice, bool isDaylight, double overhead, double bonusPercentage)
            => Calculate(marketPrice, overhead, taxes.EnergyTax, supplier.SignedReturnDeliveryCompensation, taxes.VatFactor,
                         buying: false, netting: taxes.Netting, bonusPercentage, isDaylight,
                         supplier.ReturnCompensationDaylightOnly, supplier.BonusIncludesCompensation);

        /// <summary>
        /// Return compensation incl. the solar bonus. Outside daylight no bonus, and no compensation when the
        /// supplier pays it in daylight only. In daylight the bonus is taken over market price + compensation
        /// (or the market price alone) when that base is positive.
        /// </summary>
        public static double SellCompensation(double marketPrice, double compensation, double solarBonusPercentage, bool isDaylight,
                                              bool compensationDaylightOnly = false, bool bonusIncludesCompensation = true)
        {
            if (!isDaylight)
                return compensationDaylightOnly ? 0.0 : compensation;

            double bonusBase = bonusIncludesCompensation ? marketPrice + compensation : marketPrice;

            return bonusBase > 0.0 && solarBonusPercentage > 0.0
                ? compensation + bonusBase * solarBonusPercentage / 100.0
                : compensation;
        }

        /// <param name="marketPrice">EPEX market price (EUR/kWh).</param>
        /// <param name="overhead">Supplier overhead cost (EUR/kWh), 0 when not included.</param>
        /// <param name="energyTax">Energy tax (EUR/kWh).</param>
        /// <param name="compensation">Purchase compensation (buying) or return-delivery
        /// compensation (selling, stored negative).</param>
        /// <param name="vatFactor">1 + VAT fraction (e.g. 1.21).</param>
        /// <param name="buying">True for the buying price, false for the selling price.</param>
        /// <param name="netting">True while net-metering applies.</param>
        /// <param name="solarBonusPercentage">Bonus percentage (0 = none).</param>
        /// <param name="isDaylight">True when it's between sunrise and sunset.</param>
        /// <param name="compensationDaylightOnly">The return compensation is only paid in daylight.</param>
        /// <param name="bonusIncludesCompensation">Bonus over market price + compensation instead of the market price alone.</param>
        public static double Calculate(
            double marketPrice,
            double overhead,
            double energyTax,
            double compensation,
            double vatFactor,
            bool buying,
            bool netting,
            double solarBonusPercentage = 0.0,
            bool isDaylight = false,
            bool compensationDaylightOnly = false,
            bool bonusIncludesCompensation = true)
        {
            if (!buying)
                compensation = SellCompensation(marketPrice, compensation, solarBonusPercentage, isDaylight,
                                                compensationDaylightOnly, bonusIncludesCompensation);

            if (buying)
                return (marketPrice + overhead + energyTax + compensation) * vatFactor;

            // Selling without netting: market price minus return compensation only.
            if (!netting)
                return marketPrice + compensation;

            // Selling with netting: same build-up as buying, incl. energy tax and VAT.
            return (marketPrice + overhead + energyTax + compensation) * vatFactor;
        }
    }
}
