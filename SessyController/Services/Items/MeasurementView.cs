using SessyCommon.Enums;
using static SessyController.Services.Items.ChargingModes;
using SessyCommon;

namespace SessyController.Services.Items
{
    /// <summary>
    /// A per-quarter view that combines battery telemetry (from QuarterlyMeasurement) with
    /// the grid flows derived from the P1 meter readings (EnergyHistory deltas) and the
    /// prices valid for that quarter. Grid energy is no longer stored on QuarterlyMeasurement;
    /// it is derived here from the cumulative meter readings, which are the single source of
    /// truth for what actually flowed through the meter.
    ///
    /// All energy values are in Wh unless the property name ends in KWh.
    /// </summary>
    public sealed class MeasurementView
    {
        public DateTime Time { get; init; }

        // ── Battery telemetry (QuarterlyMeasurement) ─────────────────────────
        public double BatteryPowerWatts { get; init; }
        public double BatteryStateOfChargeWh { get; init; }
        public Modes BatteryMode { get; init; }
        public bool IsReliable { get; init; }
        public double PlannedRevenueEur { get; init; }

        // ── Grid flows (EnergyHistory delta) ─────────────────────────────────
        /// <summary>Energy imported from grid this quarter in Wh (consumed-tariff delta).</summary>
        public double GridImportWh { get; init; }

        /// <summary>Energy exported to grid this quarter in Wh (produced-tariff delta).</summary>
        public double GridExportWh { get; init; }

        // ── Solar (InverterMeasurements) ─────────────────────────────────────
        /// <summary>Solar production this quarter in kWh, summed over every inverter.</summary>
        public double SolarProductionKWh { get; init; }

        // ── Household load (Consumption) ─────────────────────────────────────
        /// <summary>
        /// Measured household load, in Watts averaged over this quarter — the unit
        /// Consumption.ConsumptionWh actually holds, whatever its name says.
        /// </summary>
        public double ConsumptionAverageW { get; init; }

        /// <summary>
        /// False when the quarter has no Consumption row. A quarter that could not be measured is
        /// not stored at all, so this is the difference between "the house used nothing" and "we
        /// do not know" — the whole reason the consumption figures may not simply be summed.
        /// </summary>
        public bool HasConsumption { get; init; }

        // ── Prices (EPEXPrices + Taxes) ──────────────────────────────────────
        public double BuyingPriceEur { get; init; }
        public double SellingPriceEur { get; init; }
        public double BatterySellingPriceEur { get; init; }
        public double StorageTaxRefundEur { get; init; }

        /// <summary>Battery export (kWh) that was charged from the grid and so earns the storage tax refund.</summary>
        public double RefundableKWh { get; init; }

        // ── Derived helpers ──────────────────────────────────────────────────
        public double GridImportKWh => GridImportWh / 1000.0;
        public double GridExportKWh => GridExportWh / 1000.0;

        /// <summary>
        /// Measured household load this quarter in kWh. The one place the Watts-per-quarter
        /// convention of the Consumption table is converted — readers used to do it themselves,
        /// some with * 0.25, some with / 4, and one not at all.
        /// </summary>
        public double ConsumptionKWh => Units.QuarterKWh(ConsumptionAverageW);

        public double BatteryChargedKWh => Units.ChargedKWh(BatteryPowerWatts);

        public double BatteryDischargedKWh => Units.DischargedKWh(BatteryPowerWatts);

        /// <summary>Where this quarter's energy came from and went.</summary>
        public EnergyFlow Flow => EnergyCalculator.FromMeter(GridImportKWh, GridExportKWh, BatteryChargedKWh, BatteryDischargedKWh);

        private EnergyPrice Price => new(BuyingPriceEur, SellingPriceEur, BatterySellingPriceEur, StorageTaxRefundEur);

        /// <summary>Value (EUR) of the battery discharge, see EnergyCalculator.DischargeValue.</summary>
        public double DischargeValueEur => EnergyCalculator.DischargeValue(Flow, Price, RefundableKWh);

        /// <summary>Cost (EUR) of the battery charge: only the part from the grid.</summary>
        public double GridChargeCostEur => EnergyCalculator.ChargeCost(Flow, BuyingPriceEur);

        /// <summary>Net arbitrage value (EUR): discharge value minus grid-charge cost.</summary>
        public double ArbitrageValueEur => DischargeValueEur - GridChargeCostEur;

        /// <summary>What this quarter cost at the meter (EUR), export and storage tax refund deducted.</summary>
        public double CostEur => EnergyCalculator.Cost(Flow, Price, RefundableKWh);

        /// <summary>What the export earned (EUR), storage tax refund included.</summary>
        public double ExportRevenueEur => EnergyCalculator.ExportRevenue(Flow, Price, RefundableKWh);
    }
}