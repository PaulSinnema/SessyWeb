using SessyCommon.Extensions;
using SessyData.Model;

namespace SessyController.Services
{
    /// <summary>Grid import and export (Wh) between two consecutive readings of one meter.</summary>
    public readonly record struct GridInterval(DateTime Start, DateTime End, double ImportWh, double ExportWh);

    /// <summary>
    /// One measured interval: grid import/export (kWh), its EPEX price (EUR/kWh), whether it was daylight
    /// (solar bonus) and what the battery charged and discharged (AC kWh), to tell battery energy from solar.
    /// </summary>
    public readonly record struct GridFlow(DateTime Time, double ImportKWh, double ExportKWh, double MarketPrice, bool IsDaylight = false,
                                           double BatteryChargeKWh = 0.0, double BatteryDischargeKWh = 0.0)
    {
        /// <summary>Where the energy came from and went.</summary>
        public EnergyFlow Flow => EnergyCalculator.FromMeter(ImportKWh, ExportKWh, BatteryChargeKWh, BatteryDischargeKWh);
    }

    /// <summary>
    /// Where the energy of one quarter came from and went (AC kWh). Built by EnergyCalculator, from
    /// the meter for a measured quarter or from the plan for a planned one.
    /// </summary>
    public readonly record struct EnergyFlow(
        double ImportKWh,
        double SolarExportKWh,
        double GridChargeKWh,
        double SolarChargeKWh,
        double HouseCoverKWh,
        double BatteryExportKWh)
    {
        public double ExportKWh => SolarExportKWh + BatteryExportKWh;
        public double ChargeKWh => GridChargeKWh + SolarChargeKWh;
        public double DischargeKWh => HouseCoverKWh + BatteryExportKWh;
    }

    /// <summary>
    /// The one place where energy and money are calculated: prices, meter readings, where the
    /// battery's energy came from and went, the storage tax refund, costs, savings and the yearly
    /// bill. Pure, no data access; the services load, this class calculates. Planner, statistics,
    /// cost basis and forecasts all use it, so they cannot disagree.
    ///
    /// Prices: taxes come from Taxes, everything the supplier charges or pays from SupplierTerms;
    /// no supplier is special-cased in code.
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
    public static class EnergyCalculator
    {
        private static readonly TimeSpan Quarter = TimeSpan.FromMinutes(15);

        // ── Prices ───────────────────────────────────────────────────────────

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
            => SellAt(taxes, supplier, marketPrice, isDaylight, overhead, BonusPercentage(supplier, fromBattery: false));

        /// <summary>Selling price (EUR/kWh) of energy the battery returns: the bonus only where the supplier grants it on battery energy.</summary>
        public static double BatterySell(Taxes taxes, SupplierTerms supplier, double marketPrice, bool isDaylight, double overhead = 0.0)
            => SellAt(taxes, supplier, marketPrice, isDaylight, overhead, BonusPercentage(supplier, fromBattery: true));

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

        /// <summary>Return compensation of one quarter under the supplier's terms, incl. the bonus that applies to solar or battery energy.</summary>
        private static double ReturnCompensation(SupplierTerms supplier, double marketPrice, bool isDaylight, bool fromBattery)
            => SellCompensation(marketPrice, supplier.SignedReturnDeliveryCompensation, BonusPercentage(supplier, fromBattery), isDaylight,
                                supplier.ReturnCompensationDaylightOnly, supplier.BonusIncludesCompensation);

        private static double BonusPercentage(SupplierTerms supplier, bool fromBattery)
            => !fromBattery || supplier.SolarBonusOnBatteryExport ? supplier.SolarBonusPercentage : 0.0;

        /// <summary>Market price of a quarter; before October 2025 the market was hourly, then the price of its hour.</summary>
        public static double? MarketPriceAt(IReadOnlyDictionary<DateTime, double> prices, DateTime time)
        {
            if (prices.TryGetValue(time, out var price)) return price;

            return prices.TryGetValue(time.DateHour(), out var hourly) ? hourly : null;
        }

        // ── Meter readings ───────────────────────────────────────────────────

        /// <summary>
        /// Grid import and export in Wh over the interval between two consecutive meter readings.
        ///
        /// Both are clamped at zero: the registers only ever count up, so a negative delta means a
        /// meter reset or a gap in the history, never energy flowing the other way.
        /// </summary>
        public static (double importWh, double exportWh) GridDelta(EnergyHistory previous, EnergyHistory current)
        {
            double importWh = (current.ConsumedTariff1 - previous.ConsumedTariff1)
                            + (current.ConsumedTariff2 - previous.ConsumedTariff2);

            double exportWh = (current.ProducedTariff1 - previous.ProducedTariff1)
                            + (current.ProducedTariff2 - previous.ProducedTariff2);

            return (Math.Max(0.0, importWh), Math.Max(0.0, exportWh));
        }

        /// <summary>
        /// Grid import and export per quarter, keyed on the quarter's START like every other table.
        /// Readings are handled per meter and then summed; a gap is spread evenly over its quarters.
        /// </summary>
        /// <param name="maxInterval">When set, intervals longer than this (gaps) are left out.</param>
        public static Dictionary<DateTime, (double importWh, double exportWh)> GridDeltas(
            IEnumerable<EnergyHistory> histories, TimeSpan? maxInterval = null)
        {
            var result = new Dictionary<DateTime, (double importWh, double exportWh)>();

            foreach (var interval in GridIntervals(histories))
            {
                if (maxInterval.HasValue && interval.End - interval.Start > maxInterval.Value)
                    continue;

                int quarters = Math.Max(1, (int)Math.Round((interval.End - interval.Start) / Quarter));

                for (int i = 0; i < quarters; i++)
                {
                    var time = interval.Start + i * Quarter;
                    result.TryGetValue(time, out var running);
                    result[time] = (running.importWh + interval.ImportWh / quarters, running.exportWh + interval.ExportWh / quarters);
                }
            }

            return result;
        }

        /// <summary>
        /// Every interval between two consecutive readings of the same meter, with its clamped
        /// import and export. The one place the meter registers are differenced.
        /// </summary>
        public static IEnumerable<GridInterval> GridIntervals(IEnumerable<EnergyHistory> histories)
        {
            foreach (var perMeter in histories.GroupBy(h => h.MeterId))
            {
                EnergyHistory? previous = null;

                foreach (var current in perMeter.OrderBy(h => h.Time))
                {
                    if (previous != null)
                    {
                        var (importWh, exportWh) = GridDelta(previous, current);
                        yield return new GridInterval(previous.Time, current.Time, importWh, exportWh);
                    }

                    previous = current;
                }
            }
        }

        /// <summary>Solar production (kWh) per quarter, summed over every inverter.</summary>
        public static Dictionary<DateTime, double> SolarByQuarter(IEnumerable<InverterMeasurement> measurements)
            => measurements
                .GroupBy(m => m.Time.DateFloorQuarter())
                .ToDictionary(g => g.Key, g => g.Sum(m => m.SolarProductionKWh));

        // ── Where the energy came from and went ──────────────────────────────

        /// <summary>
        /// Measured quarter. Charging up to the import came from the grid, the rest was solar; battery
        /// energy up to the export went to the grid, the rest covered the house.
        /// </summary>
        public static EnergyFlow FromMeter(double importKWh, double exportKWh, double chargeKWh, double dischargeKWh)
        {
            double gridCharge = Math.Min(chargeKWh, Math.Max(0.0, importKWh));
            double batteryExport = Math.Min(dischargeKWh, Math.Max(0.0, exportKWh));

            return new EnergyFlow(importKWh, Math.Max(0.0, exportKWh - batteryExport),
                gridCharge, chargeKWh - gridCharge, dischargeKWh - batteryExport, batteryExport);
        }

        /// <summary>
        /// Planned quarter. Net load is house minus solar, negative for a surplus. The surplus charges
        /// the battery first, and the battery covers the house first.
        /// </summary>
        public static EnergyFlow FromPlan(double chargeKWh, double dischargeKWh, double netLoadKWh)
        {
            double surplus = netLoadKWh < 0.0 ? -netLoadKWh : 0.0;
            double deficit = netLoadKWh > 0.0 ? netLoadKWh : 0.0;
            double solarCharge = Math.Min(chargeKWh, surplus);
            double houseCover = Math.Min(dischargeKWh, deficit);
            double gridCharge = chargeKWh - solarCharge;

            return new EnergyFlow(deficit - houseCover + gridCharge, surplus - solarCharge,
                gridCharge, solarCharge, houseCover, dischargeKWh - houseCover);
        }

        /// <summary>Battery discharge (kWh) as the remainder of the energy balance: consumption - solar - net import.</summary>
        public static double DischargeFromBalance(double consumptionKWh, double solarKWh, double importKWh, double exportKWh)
            => Math.Max(0.0, consumptionKWh - solarKWh - (importKWh - exportKWh));

        /// <summary>
        /// Battery export (AC kWh) of this quarter that was charged from the grid and so earns the storage
        /// tax refund. Updates the grid electricity in store (kWh stored): charging adds to it, the house
        /// draws on it first, and only what is left can be returned. So the refund is never overstated.
        /// </summary>
        public static double Refundable(ref double gridStockKWh, in EnergyFlow flow, double chargeEfficiency, double dischargeEfficiency)
        {
            gridStockKWh = Math.Max(0.0, gridStockKWh + flow.GridChargeKWh * chargeEfficiency - flow.HouseCoverKWh / dischargeEfficiency);

            double store = Math.Min(gridStockKWh, flow.BatteryExportKWh / dischargeEfficiency);
            gridStockKWh -= store;

            return store * dischargeEfficiency;
        }

        // ── Money ────────────────────────────────────────────────────────────

        /// <summary>What the quarter costs at the meter: import minus export, without the storage tax refund. Negative = you receive.</summary>
        public static double Cost(in EnergyFlow flow, double buy, double sell, double batterySell)
            => flow.ImportKWh * buy - flow.SolarExportKWh * sell - flow.BatteryExportKWh * batterySell;

        /// <summary>What the quarter costs, the storage tax refund on refundableKWh included.</summary>
        public static double Cost(in EnergyFlow flow, EnergyPrice price, double refundableKWh)
            => Cost(flow, price.Buying, price.Selling, price.BatterySelling) - refundableKWh * price.StorageTaxRefund;

        /// <summary>What the quarter's export earns, the storage tax refund included.</summary>
        public static double ExportRevenue(in EnergyFlow flow, EnergyPrice price, double refundableKWh)
            => flow.SolarExportKWh * price.Selling + flow.BatteryExportKWh * price.BatterySelling + refundableKWh * price.StorageTaxRefund;

        /// <summary>What charging cost: only the part from the grid is paid for.</summary>
        public static double ChargeCost(in EnergyFlow flow, double buy) => flow.GridChargeKWh * buy;

        /// <summary>What discharging was worth: covering the house avoids buying, the rest is sold.</summary>
        public static double DischargeValue(in EnergyFlow flow, EnergyPrice price, double refundableKWh)
            => flow.HouseCoverKWh * price.Buying + flow.BatteryExportKWh * price.BatterySelling + refundableKWh * price.StorageTaxRefund;

        /// <summary>Savings of one quarter: what the consumption would have cost without solar and battery, minus the real cost.</summary>
        public static double Savings(double consumptionKWh, in EnergyFlow flow, EnergyPrice price, double refundableKWh)
            => consumptionKWh * price.Buying - Cost(flow, price, refundableKWh);

        /// <summary>
        /// Yearly savings from savings per quarter. Every calendar month counts as a full month at the average
        /// of its measured quarters, and months without data as the average month. Months with less than three
        /// measured days say too little and are left out.
        /// </summary>
        public static double AnnualSavings(IEnumerable<(DateTime Time, double SavingsEur)> quarters)
        {
            const int QuartersPerDay = 96;

            var months = quarters
                .GroupBy(q => q.Time.Month)
                .Where(g => g.Count() >= 3 * QuartersPerDay)
                .Select(g => g.Average(q => q.SavingsEur) * QuartersPerDay * 365.25 / 12.0)
                .ToList();

            return months.Count > 0 ? months.Average() * 12.0 : 0.0;
        }

        // ── Yearly bill ──────────────────────────────────────────────────────

        /// <summary>
        /// Prices the flows with the taxes and supplier in force per moment. With netting the energy
        /// tax and VAT apply to the net import over the period (not below zero); without it every
        /// imported kWh carries tax and VAT and an exported kWh earns market price plus the (negative)
        /// return compensation. Fixed costs and the tax reduction are pro rata per day. Pure for tests.
        ///
        /// The battery's part of every flow, and the grid electricity in store that earns the refund, come
        /// from FromMeter and Refundable. Losses are taken on the way in (roundTrip).
        /// </summary>
        public static FinancialForecast YearlyBill(
            string label, DateTime from, DateTime to, IReadOnlyList<GridFlow> flows,
            Func<DateTime, Taxes?> taxesAt, Func<DateTime, SupplierTerms> supplierAt, double roundTrip = 1.0)
        {
            double importKWh = 0, exportKWh = 0;
            double importExcl = 0, exportExcl = 0;     // supply part, excl. VAT
            double netTaxBase = 0;                     // netting: energy tax on net kWh, excl. VAT
            double importTaxNoNetting = 0;             // no netting: energy tax on import, excl. VAT
            double refundExcl = 0;                     // energy tax refunded on stored grid electricity, excl. VAT
            double vatFactorSum = 0; int vatCount = 0;
            bool anyNetting = false;
            double gridStock = 0.0;

            foreach (var f in flows)
            {
                var tx = taxesAt(f.Time);
                if (tx == null) continue;
                var supplier = supplierAt(f.Time);

                double vat = tx.VatFactor;
                vatFactorSum += vat; vatCount++;

                var flow = f.Flow;
                double refundable = Refundable(ref gridStock, flow, roundTrip, 1.0);
                double exportValue = flow.SolarExportKWh * (f.MarketPrice + ReturnCompensation(supplier, f.MarketPrice, f.IsDaylight, fromBattery: false))
                                   + flow.BatteryExportKWh * (f.MarketPrice + ReturnCompensation(supplier, f.MarketPrice, f.IsDaylight, fromBattery: true));

                importKWh += f.ImportKWh;
                exportKWh += f.ExportKWh;
                importExcl += f.ImportKWh * (f.MarketPrice + supplier.PurchaseCompensation);

                if (tx.Netting)
                {
                    anyNetting = true;
                    exportExcl += exportValue;
                    netTaxBase += (f.ImportKWh - f.ExportKWh) * tx.EnergyTax;
                }
                else
                {
                    // Export without netting: no tax, no VAT (see Calculate).
                    exportExcl += exportValue / vat;
                    importTaxNoNetting += f.ImportKWh * tx.EnergyTax;
                }

                refundExcl += refundable * StorageTaxRefund(tx, supplier) / vat;
            }

            double avgVat = vatCount > 0 ? vatFactorSum / vatCount : 1.21;

            // Fixed costs and reduction: yearly amounts, pro rata per day at that day's tariffs.
            double fixedExcl = 0, reductionExcl = 0;
            for (var day = from.Date; day < to.Date; day = day.AddDays(1))
            {
                var tx = taxesAt(day);
                if (tx == null) continue;

                double daysInYear = DateTime.IsLeapYear(day.Year) ? 366.0 : 365.0;
                fixedExcl += (tx.NetManagementCost + tx.FixedTransportFee + tx.CapacityTransportFee) / daysInYear;
                reductionExcl += tx.TaxReduction / daysInYear;
            }

            double energyTaxExcl = Math.Max(0.0, netTaxBase) + importTaxNoNetting;

            return new FinancialForecast(
                label, from, to, anyNetting,
                importKWh, exportKWh,
                ImportCostEur: importExcl * avgVat,
                ExportRevenueEur: exportExcl * avgVat,
                EnergyTaxEur: energyTaxExcl * avgVat,
                FixedCostsEur: fixedExcl * avgVat,
                TaxReductionEur: reductionExcl * avgVat,
                StorageTaxRefundEur: refundExcl * avgVat);
        }
    }
}
