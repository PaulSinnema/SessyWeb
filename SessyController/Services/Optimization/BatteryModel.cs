using SessyController.Services.Items;

namespace SessyController.Services.Optimization
{
    /// <summary>
    /// The battery and the horizon as both planners see them: limits per quarter, efficiency at a
    /// given power, the discount and what is left at the end. One place, so they cannot disagree.
    /// </summary>
    public class BatteryModel
    {
        /// <summary>Energy placed per step (AC kWh).</summary>
        public const double BlockKWh = 0.20;

        /// <summary>Solar surplus is exported only when that beats storing it by at least this much.</summary>
        public const double ExportDecisionMarginEurPerKWh = 0.02;

        // Power at which full-power efficiencies are read at least, so a missing maximum cannot divide by zero.
        private const double MinFullPowerKW = 0.1;

        public BatteryModel(IReadOnlyList<PricePoint> pricePoints, BatterySpec spec, SessyOptions opt, IReadOnlyList<SocBound>? socBounds)
        {
            PricePoints = pricePoints;
            Spec = spec;
            Opt = opt;
            N = pricePoints.Count;
            Dt = opt.QuarterMinutes / 60.0;
            CycleCost = Math.Max(0.0, opt.CycleCostEurPerKWh);
            Capacity = Math.Max(0.0, spec.CapacityKWh);

            // A large part of the loss is fixed overhead, so fewer, fuller quarters keep more energy.
            // Without a fitted curve the efficiency is flat.
            Efficiency = spec.Efficiency ?? EfficiencyCurve.Flat(
                Stats.Clamp(spec.ChargeEfficiency, 0.05, 1.0), Stats.Clamp(spec.DischargeEfficiency, 0.05, 1.0));
            FullChargeEfficiency = Efficiency.ChargeAt(Math.Max(MinFullPowerKW, spec.MaxChargeKW));
            FullDischargeEfficiency = Efficiency.DischargeAt(Math.Max(MinFullPowerKW, spec.MaxDischargeKW));

            Taper = spec.ChargeTaper ?? ChargeTaper.None;
            ChargeFloor = spec.ChargeFloor ?? ChargeCapabilityFloor.None;
            ChargeCapability = spec.ChargeCapability ?? ChargeCapability.None;
            DischargeCapability = spec.DischargeCapability ?? DischargeCapability.None;

            MaxChargeKWh = new double[N];
            MaxDischargeKWh = new double[N];
            MinSoc = new double[N];
            MaxSoc = new double[N];

            for (int t = 0; t < N; t++)
            {
                MaxChargeKWh[t] = Math.Max(0.0, pricePoints[t].MaxChargeKW ?? spec.MaxChargeKW) * Dt;
                MaxDischargeKWh[t] = Math.Max(0.0, pricePoints[t].MaxDischargeKW ?? spec.MaxDischargeKW) * Dt;

                bool bounded = socBounds != null && t < socBounds.Count;
                MinSoc[t] = bounded ? Stats.Clamp(socBounds![t].MinSocKWh, 0.0, Capacity) : 0.0;
                MaxSoc[t] = bounded ? Stats.Clamp(socBounds![t].MaxSocKWh, MinSoc[t], Capacity) : Capacity;
            }

            DiscountAt = new double[N + 1];
            for (int t = 0; t <= N; t++)
                DiscountAt[t] = 1.0 / (1.0 + opt.FutureValueDiscountPerHour * t * Dt);
        }

        public IReadOnlyList<PricePoint> PricePoints { get; }
        public BatterySpec Spec { get; }
        public SessyOptions Opt { get; }

        /// <summary>Number of quarters in the horizon.</summary>
        public int N { get; }

        /// <summary>Hours per quarter.</summary>
        public double Dt { get; }
        public double CycleCost { get; }
        public double Capacity { get; }
        public EfficiencyCurve Efficiency { get; }
        public double FullChargeEfficiency { get; }
        public double FullDischargeEfficiency { get; }

        /// <summary>
        /// Round trip at full power. Stock that is sold has to be cycled back in later, and that cycle
        /// wears the battery too, so its wear counts 1 / roundTrip times.
        /// </summary>
        public double ReplacementRoundTrip => FullChargeEfficiency * FullDischargeEfficiency;

        /// <summary>AC energy a quarter may charge or deliver before the SOC models.</summary>
        public double[] MaxChargeKWh { get; }
        public double[] MaxDischargeKWh { get; }
        public double[] MinSoc { get; }
        public double[] MaxSoc { get; }
        public ChargeTaper Taper { get; }
        public ChargeCapabilityFloor ChargeFloor { get; }
        public ChargeCapability ChargeCapability { get; }
        public DischargeCapability DischargeCapability { get; }

        /// <summary>1 / (1 + rate * hoursFromNow); the last entry is the end of the horizon.</summary>
        public double[] DiscountAt { get; }

        /// <summary>Outside temperature of the quarter; unknown → the taper's reference, so the SOC terms still apply.</summary>
        public double TemperatureAt(int t) => PricePoints[t].TemperatureC ?? ChargeTaper.RefTemperatureC;

        /// <summary>Charge efficiency at the power a quarter would run at if it held this much AC energy.</summary>
        public double ChEffFor(double acKWh) => Efficiency.ChargeAt(Math.Max(0.0, acKWh) / Dt);

        /// <summary>Discharge efficiency at the power a quarter would run at if it held this much AC energy.</summary>
        public double DisEffFor(double acKWh) => Efficiency.DischargeAt(Math.Max(0.0, acKWh) / Dt);

        /// <summary>
        /// AC energy a quarter can charge from this SOC, see PowerLimits. Read at the SOC at the start of
        /// the quarter: charge power falls as the battery fills.
        /// </summary>
        public double TaperedChargeKWh(int t, double socStartKWh)
        {
            if (Capacity <= 0.0) return MaxChargeKWh[t];

            double temperature = TemperatureAt(t);

            return PowerLimits.ChargeKWh(MaxChargeKWh[t], socStartKWh / Capacity, Dt, Spec.MaxChargeKW,
                ChargeCapability, Taper, ChargeFloor, Efficiency, temperature, PricePoints[t].Temperature48hC ?? temperature);
        }

        /// <summary>AC energy a quarter can deliver from this SOC, see PowerLimits: a plateau with a knee at a low SOC.</summary>
        public double CappedDischargeKWh(int t, double socStartKWh)
            => Capacity <= 0.0
                ? MaxDischargeKWh[t]
                : PowerLimits.DischargeKWh(MaxDischargeKWh[t], socStartKWh / Capacity, Dt, DischargeCapability, TemperatureAt(t));

        /// <summary>What the energy left at the end is worth: what buying it again would cost. 0 without carry-forward.</summary>
        public double CarryValue(double socEndKWh)
            => Opt.AllowCarryForward && Opt.ReservationPriceEurPerKWh > 0.0
                ? socEndKWh / FullChargeEfficiency * Opt.ReservationPriceEurPerKWh
                : 0.0;

        /// <summary>Least the energy left at the end is worth: the wear its replacement would cost.</summary>
        public double WearValue(double socEndKWh)
            => ReplacementRoundTrip > 0.0
                ? socEndKWh * CycleCost * (1.0 / ReplacementRoundTrip - 1.0) * FullDischargeEfficiency
                : 0.0;
    }
}
