﻿using SessyController.Services.Items;

namespace SessyController.Services.Optimization
{
    /// <summary>
    /// Deterministic, greedy battery planner.
    ///
    /// Why greedy instead of a MILP: for a single battery driven by a price curve the optimal
    /// policy is essentially "charge in the cheapest quarters, discharge in the most expensive
    /// ones, keep a night reserve". A MILP can express that, but it needs an end-of-horizon
    /// value, a time-preference discount and several guards to behave — knobs that fight each
    /// other and can make the model infeasible. This planner encodes the policy directly:
    /// it always returns a plan, and every decision can be traced back to one comparison.
    ///
    /// The algorithm:
    ///
    ///  1. Baseline pass (self-consumption / ZeroNetHome).
    ///     Solar surplus charges the battery, household deficit is served from the battery,
    ///     both within SOC bounds and power limits. Whatever remains is exported / imported.
    ///
    ///  2. Arbitrage pass, in small energy blocks.
    ///     Repeatedly find the most profitable feasible (charge i → discharge j, i &lt; j) pair
    ///     and allocate one block to it, until no profitable pair remains.
    ///
    ///     Marginal value of discharging at j:
    ///        buy[j]   while it still displaces a grid import (avoided cost), else
    ///        sell[j]  because the energy is exported (only when export is allowed there).
    ///
    ///     Marginal cost of charging at i:
    ///        sell[i]  while solar surplus at i would otherwise be exported (opportunity cost), else
    ///        buy[i]   because the energy is imported from the grid.
    ///
    ///     Both value[j] and cost[i] are scaled by a future-value discount factor before
    ///     comparison — see FutureValueDiscountPerHour below. This is the only place time
    ///     preference enters the model; the reported objective and the executed plan still use
    ///     full, undiscounted prices, so nothing is actually left on the table — the discount only
    ///     nudges which of several similarly-profitable quarters the search reaches for first.
    ///
    ///     Delivering E kWh at j drains E / dischargeEfficiency from the store, which in turn
    ///     needs E / (dischargeEfficiency * chargeEfficiency) kWh on the AC side at i. Hence
    ///
    ///        profit(E) = E * ( value[j]·discount(j) − cost[i]·discount(i) / (chargeEff * dischargeEff) − cycleCost )
    ///
    ///     A pair is feasible when the charge fits in i's remaining charge power, the discharge
    ///     fits in j's remaining discharge power, and raising the SOC across (i, j] keeps it at
    ///     or below the maximum SOC on every quarter in between.
    ///
    ///     A third candidate exists when SessyOptions.AllowCarryForward is set: charge at i and
    ///     keep the energy past the end of the horizon, valued at the measured replacement cost.
    ///     Without it the planner can hold stock but can never acquire stock for beyond the
    ///     horizon, because the pair above needs a discharge quarter inside it — exactly the case
    ///     that matters when prices go negative. The cycle cost does not enter this comparison:
    ///     the kWh is cycled once whichever day it is charged, so it cancels.
    ///
    ///  3. Classification.
    ///     Charging fed by the grid → Charge. Discharging that exports → Discharge.
    ///     Everything else (storing solar, covering the house) → ZeroNetHome.
    ///
    /// Why a discount instead of a discrete "reserve for the near term" rule: an earlier version
    /// of this planner had a separate pass that earmarked stock for a nearby quarter before
    /// arbitrage ran. Every version of that rule needed a hand-picked selection heuristic (nearest
    /// profitable? best within a window? only if the window doesn't already contain the global
    /// best?) and each one had a different edge case where it grabbed the wrong quarter or didn't
    /// fire at all. A continuous per-hour discount removes the discrete rule entirely: it feeds
    /// into the exact same profit comparison arbitrage already makes for every candidate, so
    /// there is no separate pass, no window cutoff, and no selection heuristic to get wrong.
    /// A quarter a day away needs to be genuinely more profitable than one available tonight to
    /// still win the comparison — by exactly as much as FutureValueDiscountPerHour says a day of
    /// forecast uncertainty is worth. FutureValueDiscountPerHour = 0 (default) reproduces the
    /// original undiscounted behaviour exactly.
    ///
    /// When SessyOptions.AllowExport is false the battery never pushes energy to the grid; it
    /// only stores solar and covers the household load (self-consumption strategy).
    /// The planner is deterministic and always returns a plan — it can never be infeasible.
    /// </summary>
    public static class BatteryGreedyPlanner
    {
        /// <summary>
        /// Energy allocated per arbitrage iteration (kWh delivered at the discharge quarter).
        ///
        /// Pure speed knob, not an accuracy one: profitPerKWh does not depend on the block size and
        /// every limit is clamped before the block is allocated, so a coarser step reaches the same
        /// allocation in fewer iterations. Replayed over 75 real days the plans are bit-identical
        /// from 0.05 through 1.00 kWh while the solve time scales inversely — 0.05 took 22 s,
        /// 1.00 took 2.2 s. 0.20 is deliberately not the fastest value that measured identical:
        /// summer price curves are not proof for every curve, so it keeps a factor five in hand.
        /// </summary>
        private const double BlockKWh = 0.20;

        /// <summary>Smallest Candidate B block worth allocating (kWh delivered).</summary>
        private const double MinPairBlockKWh = 0.01;

        /// <summary>Safety valve so a pathological input can never spin forever.</summary>
        private const int MaxIterations = 5000;

        /// <summary>Values below this are treated as zero (kW / kWh).</summary>
        private const double Eps = 1e-6;

        /// <summary>
        /// Margin on the baseline's export-vs-store choice. The surplus is exported only when
        /// selling now beats the arbitrage pass's own store break-even by at least this much, so
        /// the two passes can never oscillate over the same solar in 0.20 kWh blocks. A couple of
        /// cents comfortably clears the cycleCost * (1 - roundTrip) band where they would otherwise
        /// disagree — the band that made the production-plan probe spin to the iteration cap.
        /// </summary>
        private const double ExportDecisionMarginEurPerKWh = 0.02;

        /// <summary>Sentinel: no profitable pair found this iteration.</summary>
        private const int NoSource = -1;

        /// <summary>Sentinel: the discharge is fed from the initial stock, not from a charge quarter.</summary>
        private const int StockSource = -2;

        /// <summary>Sentinel target: the energy is kept past the end of the horizon, not discharged.</summary>
        private const int CarryTarget = -3;

        /// <summary>Sentinel target: the energy flows through the knee-limited quarters after the charge (Candidate E).</summary>
        private const int TailTarget = -4;

        /// <summary>Sentinel target: discharge moved from a later quarter to ShiftTo (Candidate F).</summary>
        private const int ShiftTarget = -5;

        /// <summary>
        /// Minimum gain for Candidate F. A ZeroNetHome quarter covers the whole house at runtime,
        /// so a shifted quarter is only executed exactly when it ends up fully idle; the margin
        /// keeps F from chasing differences that execution would eat.
        /// </summary>
        private const double ShiftMarginEurPerKWh = 0.01;

        /// <summary>Rounding slack on the reserve check in the classification (kWh).</summary>
        private const double ReserveToleranceKWh = 0.005;

        /// <param name="trace">
        /// Diagnostic sink, normally null. When set, the planner reports per quarter why it did not
        /// sell there — see <see cref="ExplainWhyNotSold"/>. Null costs nothing: that step is skipped
        /// entirely.
        /// </param>
        public static PlanResult? Solve(
            IReadOnlyList<PricePoint> pricePoints,
            BatterySpec spec,
            SessyOptions opt,
            IReadOnlyList<SocBound> socBounds,
            Action<string>? trace = null)
        {
            if (pricePoints == null || pricePoints.Count == 0) return null;

            var ctx = BuildContext(pricePoints, spec, opt, socBounds);
            ctx.ReserveFloor = ComputeReserveFloor(ctx);

            var plain = SolveOnce(ctx, parkKnee: false, trace);

            // The knee makes the cap rise with the SOC, which the block-wise search cannot climb:
            // from an empty battery it sold the evening's first quarters and left the peak
            // knee-limited (08-10). Parking the knee energy first is the other candidate plan;
            // the better objective wins, so this can only add.
            // Candidates are compared on the terms the search decides on (discounted, stock
            // floor), not on the reported objective, so the discount keeps its meaning.
            var best = plain;
            double bestValue = DecisionValue(ctx, plain);
            double kneeKWh = ctx.DischargeCapability.Samples > 0 ? ctx.DischargeCapability.KneeSoc * ctx.Capacity : 0.0;
            if (kneeKWh > Eps)
            {
                var parked = SolveOnce(ctx, parkKnee: true, trace: null);
                double parkedValue = DecisionValue(ctx, parked);
                trace?.Invoke($"knee parking: plain {bestValue:F4}, parked {parkedValue:F4}");
                if (parkedValue > bestValue + Eps) { best = parked; bestValue = parkedValue; }
            }

            // The DP sees the knee exactly (it searches over the SOC itself); on 08-10 09:30 it
            // filled the battery and sold the whole evening peak where both greedy plans sold
            // from 17:30. Its schedule goes through the same house-cover recovery and
            // classification, so the runtime rules still hold.
            // Same reserve semantics as the greedy: the floor, not only this quarter's bound.
            var dpBounds = new List<SocBound>(ctx.N);
            for (int t = 0; t < ctx.N; t++)
                dpBounds.Add(new SocBound(pricePoints[t].Start, Math.Max(ctx.MinSoc[t], ctx.ReserveFloor[t]), ctx.MaxSoc[t]));
            var dp = BatteryDpPlanner.Solve(pricePoints, spec, opt, dpBounds, greedyRules: true);
            if (dp != null && dp.Plan.Count == ctx.N)
            {
                var seeded = SolveFromSchedule(ctx, dp.Plan);
                double seededValue = DecisionValue(ctx, seeded);
                trace?.Invoke($"dp seed: greedy {bestValue:F4}, dp {seededValue:F4}");
                if (seededValue > bestValue + Eps) best = seeded;
            }

            return best;
        }

        /// <summary>
        /// Energy tax refunded on battery export that was charged from the grid
        /// (PricePoint.StorageTaxRefundEurPerKWh). The grid-charged part of the store is tracked in
        /// time order, starting from Opt.StockGridShare of the initial stock; house cover draws on
        /// it first, so the refund is never overstated. Arrays are AC kWh per quarter.
        /// </summary>
        private static double StorageRefund(Context ctx, double[] gridChargeKWh, double[] houseCoverKWh, double[] batteryExportKWh, bool discounted)
        {
            bool any = false;
            for (int t = 0; t < ctx.N && !any; t++)
                any = ctx.PricePoints[t].StorageTaxRefundEurPerKWh > 0.0 && batteryExportKWh[t] > Eps;
            if (!any) return 0.0;

            double gridStock = Clamp(ctx.Spec.InitialSocKWh, 0.0, ctx.Capacity) * Clamp(ctx.Opt.StockGridShare, 0.0, 1.0);
            double refund = 0.0;

            for (int t = 0; t < ctx.N; t++)
            {
                if (gridChargeKWh[t] > Eps)
                    gridStock += gridChargeKWh[t] * ctx.ChEffFor(gridChargeKWh[t]);

                double discharged = houseCoverKWh[t] + batteryExportKWh[t];
                if (discharged <= Eps) continue;

                double disEff = ctx.DisEffFor(discharged);
                gridStock = Math.Max(0.0, gridStock - houseCoverKWh[t] / disEff);

                double eligibleStore = Math.Min(gridStock, batteryExportKWh[t] / disEff);
                gridStock -= eligibleStore;

                refund += eligibleStore * disEff * ctx.PricePoints[t].StorageTaxRefundEurPerKWh
                        * (discounted ? ctx.DiscountAt[t] : 1.0);
            }

            return refund;
        }

        /// <summary>
        /// What a finished plan is worth on the search's own terms: prices discounted per quarter
        /// (FutureValueDiscountPerHour), and stock left at the end valued at the higher of the
        /// discounted carry-forward value and the stock floor (wear its replacement would cost).
        /// </summary>
        private static double DecisionValue(Context ctx, PlanResult plan)
        {
            double value = 0.0;
            var gridCharge = new double[ctx.N];
            var houseCover = new double[ctx.N];
            var batteryExport = new double[ctx.N];
            for (int t = 0; t < ctx.N && t < plan.Plan.Count; t++)
            {
                var p = ctx.PricePoints[t];
                double netLoad = p.NetLoadWh / 1000.0;
                double surplus = netLoad < 0.0 ? -netLoad : 0.0;
                double deficit = netLoad > 0.0 ? netLoad : 0.0;
                double charge = plan.Plan[t].ChargeKW * ctx.Dt;
                double discharge = plan.Plan[t].DischargeKW * ctx.Dt;

                double import, export;
                if (charge > Eps)
                {
                    double fromSolar = Math.Min(charge, surplus);
                    export = surplus - fromSolar;
                    import = deficit + charge - fromSolar;
                    gridCharge[t] = charge - fromSolar;
                }
                else if (discharge > Eps)
                {
                    double toHouse = Math.Min(discharge, deficit);
                    import = deficit - toHouse;
                    export = surplus;
                    houseCover[t] = toHouse;
                    batteryExport[t] = discharge - toHouse;
                }
                else
                {
                    import = deficit;
                    export = surplus;
                }

                value += ctx.DiscountAt[t] * (export * p.SellEurPerKWh + batteryExport[t] * p.BatterySell()
                                              - import * p.BuyEurPerKWh - discharge * ctx.CycleCost);
            }

            value += StorageRefund(ctx, gridCharge, houseCover, batteryExport, discounted: true);

            double socEnd = plan.Plan.Count > 0 ? plan.Plan[^1].SocEndKWh : 0.0;
            double carry = ctx.Opt.AllowCarryForward && ctx.Opt.ReservationPriceEurPerKWh > 0.0
                ? socEnd / ctx.Efficiency.ChargeAt(Math.Max(0.1, ctx.Spec.MaxChargeKW)) * ctx.Opt.ReservationPriceEurPerKWh * ctx.DiscountAt[ctx.N]
                : 0.0;
            double wear = ctx.ReplacementRoundTrip > Eps
                ? socEnd * ctx.CycleCost * (1.0 / ctx.ReplacementRoundTrip - 1.0) * ctx.Efficiency.DischargeAt(Math.Max(0.1, ctx.Spec.MaxDischargeKW))
                : 0.0;

            return value + Math.Max(carry, wear);
        }

        /// <summary>
        /// Builds the state from a given charge/discharge schedule (the DP's) and classifies it
        /// exactly like a greedy solve: house-cover recovery, reserve and partial-cover rules,
        /// objective. Solar charges first, battery output covers the house first.
        /// </summary>
        private static PlanResult SolveFromSchedule(Context ctx, IReadOnlyList<PlanStep> schedule)
        {
            var state = new State(ctx.N);
            double soc = Clamp(ctx.Spec.InitialSocKWh, 0.0, ctx.Capacity);

            for (int t = 0; t < ctx.N; t++)
            {
                double netLoad = ctx.PricePoints[t].NetLoadWh / 1000.0;
                double surplus = netLoad < 0.0 ? -netLoad : 0.0;
                double deficit = netLoad > 0.0 ? netLoad : 0.0;
                double charge = Math.Max(0.0, schedule[t].ChargeKW * ctx.Dt);
                double discharge = Math.Max(0.0, schedule[t].DischargeKW * ctx.Dt);

                if (charge > Eps)
                {
                    double fromSolar = Math.Min(charge, surplus);
                    state.ChargeKWh[t] = charge;
                    state.SolarChargeKWh[t] = fromSolar;
                    state.ExportKWh[t] = surplus - fromSolar;
                    state.ImportKWh[t] = deficit;
                }
                else if (discharge > Eps)
                {
                    state.DischargeKWh[t] = discharge;
                    state.ImportKWh[t] = Math.Max(0.0, deficit - discharge);
                    state.ExportKWh[t] = surplus;
                }
                else
                {
                    state.ImportKWh[t] = deficit;
                    state.ExportKWh[t] = surplus;
                }

                soc = Clamp(soc + state.ChargeKWh[t] * ctx.ChEffFor(state.ChargeKWh[t]) - Drain(ctx, state.DischargeKWh[t]),
                            0.0, ctx.Capacity);
                state.SocEnd[t] = soc;
            }

            RecoverHouseCover(ctx, state);
            return BuildPlanAndClassify(ctx, state);
        }

        /// <summary>
        /// One complete solve on a fresh state. With <paramref name="parkKnee"/> the arbitrage
        /// first runs with the SOC held at or above the knee — where the cap is flat and the
        /// search sees every quarter at full power — and then continues with the real reserve,
        /// so the parked energy is sold across the knee-limited tail at the end.
        /// </summary>
        private static PlanResult SolveOnce(Context ctx, bool parkKnee, Action<string>? trace)
        {
            var state = RunBaselinePass(ctx);

            if (parkKnee)
            {
                double kneeKWh = ctx.DischargeCapability.KneeSoc * ctx.Capacity;
                ctx.ArbitrageMinSoc = ctx.MinSoc.Select(m => Math.Max(m, Math.Min(kneeKWh, ctx.Capacity))).ToArray();
                RunArbitragePass(ctx, state, out _, trace);
                ctx.ArbitrageMinSoc = ctx.MinSoc;
            }

            var scratch = RunArbitragePass(ctx, state, out var lastFilledScratch, trace);

            RecoverHouseCover(ctx, state);

            if (trace != null)
                ExplainWhyNotSold(ctx, state, lastFilledScratch, trace);

            return BuildPlanAndClassify(ctx, state);
        }

        // ══════════════════════════════════════════════════════════════════
        // Setup
        // ══════════════════════════════════════════════════════════════════

        /// <summary>
        /// Everything the solve needs that does not change once computed: per-quarter limits,
        /// the efficiency/taper/capability curves and the small helper functions built on top of
        /// them. Bundled here so every phase below takes one parameter instead of a dozen.
        /// </summary>
        private sealed class Context
        {
            public required IReadOnlyList<PricePoint> PricePoints { get; init; }
            public required BatterySpec Spec { get; init; }
            public required SessyOptions Opt { get; init; }
            public required int N { get; init; }
            public required double Dt { get; init; }
            public required double CycleCost { get; init; }
            public required double Capacity { get; init; }
            public required EfficiencyCurve Efficiency { get; init; }

            /// <summary>
            /// A kWh sold out of existing stock has to be cycled back in later to replace it, at
            /// full power since no particular charge quarter is involved. That later cycle wears
            /// the battery too, so the wear cost of a stock discharge must cover 1 / roundTrip
            /// cycle's worth of wear, not just one — see Candidate A.
            /// </summary>
            public required double ReplacementRoundTrip { get; init; }

            public required double[] MaxChargeKWh { get; init; }      // AC-side energy chargeable this quarter
            public required double[] MaxDischargeKWh { get; init; }   // AC-side energy deliverable this quarter
            public required double[] MinSoc { get; init; }

            /// <summary>Reserve the arbitrage slack is measured against; MinSoc except while the knee is parked.</summary>
            public double[] ArbitrageMinSoc { get; set; } = Array.Empty<double>();
            public required double[] MaxSoc { get; init; }

            /// <summary>
            /// Suffix maximum of <see cref="MinSoc"/>: the highest reserve still to come from t to
            /// the end of the horizon. The reserve is not monotonic — the bridge reserve at the last
            /// known-price quarter can jump far above the quarters around it — so discharging down
            /// to the current quarter's reserve alone can leave the battery below a higher reserve
            /// that arrives later. Every discharge must respect this suffix maximum instead.
            /// </summary>
            public required double[] MinSocFrom { get; init; }

            /// <summary>
            /// The SOC each quarter has to keep so every later reserve is still met, counting the
            /// solar the baseline stores in between. Supersedes <see cref="MinSocFrom"/> for the
            /// house cover: with a calculated reserve the last quarters of the horizon carry a full
            /// night reserve, and the suffix maximum held that tonight already although tomorrow's
            /// sun refills it. See <see cref="ComputeReserveFloor"/>.
            /// </summary>
            public double[] ReserveFloor { get; set; } = Array.Empty<double>();
            public required ChargeTaper Taper { get; init; }
            public required ChargeCapabilityFloor ChargeFloor { get; init; }
            public required ChargeCapability ChargeCapability { get; init; }
            public required DischargeCapability DischargeCapability { get; init; }

            /// <summary>
            /// Continuous future-value discount — see the class doc comment for why this replaced
            /// a discrete near-term-hedge pass. DiscountAt[t] = 1 / (1 + rate * hoursFromNow(t)).
            /// </summary>
            public required double[] DiscountAt { get; init; }

            /// <summary>Outside temperature of the quarter; unknown → the taper's reference, so the SOC terms still apply.</summary>
            public double TemperatureAt(int t) => PricePoints[t].TemperatureC ?? ChargeTaper.RefTemperatureC;

            /// <summary>Efficiency at the power a quarter would run at if it held this much AC energy.</summary>
            public double ChEffFor(double acKWh) => Efficiency.ChargeAt(Math.Max(0.0, acKWh) / Dt);

            /// <summary>Efficiency at the power a quarter would run at if it held this much AC energy.</summary>
            public double DisEffFor(double acKWh) => Efficiency.DischargeAt(Math.Max(0.0, acKWh) / Dt);

            /// <summary>
            /// Charge power tapers as the battery fills (CC/CV), so the cap cannot be a constant
            /// per quarter: it depends on the SOC the plan has reached by then. Evaluated against
            /// the SOC at the START of the quarter, which is the last committed value and does not
            /// change while the block being considered is allocated.
            ///
            /// The taper is fitted on a ratio and can only use quarters that recorded an untapered
            /// request, which is a small and one-sided slice of the history. The floor is what the
            /// bank has actually accepted at that state of charge, so the plan never assumes less
            /// than the hardware has already shown — see ChargeCapabilityFloor.
            /// </summary>
            public double TaperedChargeKWh(int t, double socStartKWh)
            {
                double cap = MaxChargeKWh[t];
                if (Capacity <= 0.0) return cap;

                double temp = TemperatureAt(t);
                double mean48h = PricePoints[t].Temperature48hC ?? temp;

                return PowerLimits.ChargeKWh(cap, socStartKWh / Capacity, Dt, Spec.MaxChargeKW,
                    ChargeCapability, Taper, ChargeFloor, Efficiency, temp, mean48h);
            }

            /// <summary>
            /// Deliverable power falls off at a low state of charge (low cell voltage buys less
            /// power at the same current limit), so the discharge cap depends on the SOC the plan
            /// has reached, exactly like the charge taper. The shape is a plateau with a knee
            /// rather than a slope — see DischargeCapability.
            /// </summary>
            public double CappedDischargeKWh(int t, double socStartKWh)
            {
                double cap = MaxDischargeKWh[t];
                if (DischargeCapability.Samples == 0 || Capacity <= 0.0) return cap;

                return PowerLimits.DischargeKWh(cap, socStartKWh / Capacity, Dt, DischargeCapability, TemperatureAt(t));
            }

            /// <summary>
            /// Lowest start SOC at which a quarter can still deliver this much: the inverse of the
            /// knee in <see cref="CappedDischargeKWh"/>. 0 without a measured capability.
            /// </summary>
            public double SocNeededFor(int t, double dischargeKWh)
            {
                if (dischargeKWh <= Eps || DischargeCapability.Samples == 0 || Capacity <= 0.0) return 0.0;

                double plateauKWh = DischargeCapability.PlateauAt(TemperatureAt(t)) / 1000.0 * Dt;
                double knee = DischargeCapability.KneeSoc;
                if (plateauKWh <= Eps || knee <= 0.0) return 0.0;

                return Math.Min(1.0, dischargeKWh / plateauKWh) * knee * Capacity;
            }
        }

        /// <summary>
        /// Computes every per-quarter limit and curve lookup once, up front, so the rest of the
        /// solve only ever reads them.
        /// </summary>
        private static Context BuildContext(
            IReadOnlyList<PricePoint> pricePoints,
            BatterySpec spec,
            SessyOptions opt,
            IReadOnlyList<SocBound> socBounds)
        {
            int n = pricePoints.Count;
            double dt = opt.QuarterMinutes / 60.0;                 // hours per quarter
            double chEff = Clamp(spec.ChargeEfficiency, 0.05, 1.0);
            double disEff = Clamp(spec.DischargeEfficiency, 0.05, 1.0);
            double cycleCost = Math.Max(0.0, opt.CycleCostEurPerKWh);
            double capacity = Math.Max(0.0, spec.CapacityKWh);

            // Efficiency is not a constant: a large part of the conversion loss is fixed overhead,
            // so moving the same energy in fewer, fuller quarters keeps more of it (measured:
            // 0.80 below 1 kW against 0.92 at 4-5 kW). Without this the planner sees spreading as
            // free and has no reason to concentrate. A null curve — or one fitted on too little
            // data — is flat, and then every formula below reduces to the constant it used before.
            var efficiency = spec.Efficiency ?? EfficiencyCurve.Flat(chEff, disEff);

            var maxChargeKWh = new double[n];
            var maxDischargeKWh = new double[n];
            var minSoc = new double[n];
            var maxSoc = new double[n];

            for (int t = 0; t < n; t++)
            {
                double cKw = pricePoints[t].MaxChargeKW ?? spec.MaxChargeKW;
                double dKw = pricePoints[t].MaxDischargeKW ?? spec.MaxDischargeKW;

                maxChargeKWh[t] = Math.Max(0.0, cKw) * dt;
                maxDischargeKWh[t] = Math.Max(0.0, dKw) * dt;

                double mn = 0.0, mx = capacity;
                if (socBounds != null && t < socBounds.Count)
                {
                    mn = Clamp(socBounds[t].MinSocKWh, 0.0, capacity);
                    mx = Clamp(socBounds[t].MaxSocKWh, mn, capacity);
                }
                minSoc[t] = mn;
                maxSoc[t] = mx;
            }

            // Suffix maximum of the reserve: the highest reserve still to come from each quarter
            // to the end of the horizon. The baseline pass must not drain below this, or a later
            // (higher) reserve — e.g. the bridge reserve at the last known-price quarter — would
            // find the battery already too low to satisfy it.
            var minSocFrom = new double[n];
            for (int t = n - 1; t >= 0; t--)
                minSocFrom[t] = t == n - 1 ? minSoc[t] : Math.Max(minSoc[t], minSocFrom[t + 1]);

            double replacementRoundTrip = efficiency.ChargeAt(Math.Max(0.1, spec.MaxChargeKW))
                                        * efficiency.DischargeAt(Math.Max(0.1, spec.MaxDischargeKW));

            var discountAt = new double[n + 1];
            for (int t = 0; t <= n; t++)
                discountAt[t] = 1.0 / (1.0 + opt.FutureValueDiscountPerHour * t * dt);

            return new Context
            {
                PricePoints = pricePoints,
                Spec = spec,
                Opt = opt,
                N = n,
                Dt = dt,
                CycleCost = cycleCost,
                Capacity = capacity,
                Efficiency = efficiency,
                ReplacementRoundTrip = replacementRoundTrip,
                MaxChargeKWh = maxChargeKWh,
                MaxDischargeKWh = maxDischargeKWh,
                MinSoc = minSoc,
                ArbitrageMinSoc = minSoc,
                MinSocFrom = minSocFrom,
                MaxSoc = maxSoc,
                Taper = spec.ChargeTaper ?? ChargeTaper.None,
                ChargeFloor = spec.ChargeFloor ?? ChargeCapabilityFloor.None,
                ChargeCapability = spec.ChargeCapability ?? ChargeCapability.None,
                DischargeCapability = spec.DischargeCapability ?? DischargeCapability.None,
                DiscountAt = discountAt
            };
        }

        // ══════════════════════════════════════════════════════════════════
        // Per-quarter mutable state, shared by every phase below
        // ══════════════════════════════════════════════════════════════════

        /// <summary>The plan being built: how much is charged/discharged where, and the resulting SOC path.</summary>
        private sealed class State
        {
            public double[] ChargeKWh { get; }       // AC energy into the battery
            public double[] DischargeKWh { get; }    // AC energy out of the battery
            public double[] SolarChargeKWh { get; }  // part of ChargeKWh that came from solar surplus
            public double[] ImportKWh { get; }       // grid import remaining after the battery
            public double[] ExportKWh { get; }       // grid export remaining after the battery
            public double[] SocEnd { get; }          // store level at the end of each quarter
            public bool[] Held { get; }              // discharge moved away by Candidate F: battery idle on purpose
            public bool[] AtReserve { get; }         // reserve reached or house not fully covered: HoldReserve, never discharge

            public State(int n)
            {
                ChargeKWh = new double[n];
                DischargeKWh = new double[n];
                SolarChargeKWh = new double[n];
                ImportKWh = new double[n];
                ExportKWh = new double[n];
                SocEnd = new double[n];
                Held = new bool[n];
                AtReserve = new bool[n];
            }
        }

        // ══════════════════════════════════════════════════════════════════
        // 1. Baseline: self-consumption
        // ══════════════════════════════════════════════════════════════════

        /// <summary>
        /// Best per-kWh value any later quarter can give stored energy: avoiding a future import
        /// (buy) or exporting later (sell), whichever is higher. Suffix maximum, so the
        /// store-vs-export choice is O(1) per quarter.
        /// </summary>
        private static double[] BestFutureValue(Context ctx)
        {
            var bestFutureValue = new double[ctx.N];
            for (int tt = ctx.N - 2; tt >= 0; tt--)
            {
                double valNext = Math.Max(ctx.PricePoints[tt + 1].BuyEurPerKWh, ctx.PricePoints[tt + 1].BatterySell());
                bestFutureValue[tt] = Math.Max(valNext, bestFutureValue[tt + 1]);
            }
            return bestFutureValue;
        }

        /// <summary>
        /// Baseline export-vs-store choice for a solar quarter. Arbitrage (phase 2) stores solar
        /// when sell &lt; roundTrip*(bestFutureValue - cycle); this matches that break-even plus a
        /// margin, so surplus exported here is never worth re-storing to the arbitrage pass.
        /// </summary>
        private static bool BaselineExports(Context ctx, double[] bestFutureValue, int t)
            => ctx.PricePoints[t].SellEurPerKWh
               > ctx.ReplacementRoundTrip * (bestFutureValue[t] - ctx.CycleCost) + ExportDecisionMarginEurPerKWh;

        /// <summary>
        /// Backward: F[t] = max(MinSoc[t], F[t+1] - solar the baseline stores in t+1). A deficit
        /// quarter passes the floor on unchanged (its cover stops at the floor), a solar quarter
        /// lowers it by what it refills. The taper is read at F[t+1], above the SOC the quarter
        /// really starts at, so the refill is never overstated.
        /// </summary>
        private static double[] ComputeReserveFloor(Context ctx)
        {
            int n = ctx.N;
            var floor = new double[n];
            if (n == 0) return floor;

            var bestFutureValue = BestFutureValue(ctx);
            floor[n - 1] = ctx.MinSoc[n - 1];

            for (int t = n - 2; t >= 0; t--)
            {
                int next = t + 1;
                double gain = 0.0;
                double surplus = Math.Max(0.0, -ctx.PricePoints[next].NetLoadWh / 1000.0);
                if (surplus > Eps && !BaselineExports(ctx, bestFutureValue, next))
                {
                    double absorb = Math.Min(surplus, ctx.TaperedChargeKWh(next, floor[next]));
                    gain = absorb * ctx.ChEffFor(absorb);
                }
                floor[t] = Math.Max(ctx.MinSoc[t], floor[next] - gain);
            }

            return floor;
        }

        /// <summary>
        /// Solar surplus charges the battery, household deficit is served from the battery, both
        /// within SOC bounds and power limits. Whatever remains is exported / imported. This is
        /// the ZeroNetHome behaviour that arbitrage (phase 2) then layers trades on top of.
        /// </summary>
        private static State RunBaselinePass(Context ctx)
        {
            var state = new State(ctx.N);
            double soc = Clamp(ctx.Spec.InitialSocKWh, 0.0, ctx.Capacity);

            var bestFutureValue = BestFutureValue(ctx);

            for (int t = 0; t < ctx.N; t++)
            {
                double netLoadKWh = ctx.PricePoints[t].NetLoadWh / 1000.0;
                double surplus = netLoadKWh < 0.0 ? -netLoadKWh : 0.0;
                double deficit = netLoadKWh > 0.0 ? netLoadKWh : 0.0;

                if (surplus > Eps)
                {
                    // Store solar only when keeping it for a later quarter beats exporting it now.
                    // Otherwise leave the battery idle and export the whole surplus. Arbitrage
                    // (phase 2) can still store it later when a genuinely better use appears, but
                    // this default never keeps solar that is worth more sold now — the old
                    // unconditional store did exactly that, which biased the plan toward ZeroNetHome.
                    if (BaselineExports(ctx, bestFutureValue, t))
                    {
                        state.ExportKWh[t] = surplus;
                    }
                    else
                    {
                        // Store as much solar as the room and the charge limit allow. The efficiency
                        // is read at the power this quarter would run at, so the same surplus stores
                        // less when it trickles in than when it arrives in bulk.
                        double roomStore = Math.Max(0.0, ctx.MaxSoc[t] - soc);
                        double surplusEff = ctx.ChEffFor(surplus);
                        double absorb = Math.Min(surplus, Math.Min(roomStore / surplusEff, ctx.TaperedChargeKWh(t, soc)));
                        if (absorb > Eps)
                        {
                            state.ChargeKWh[t] += absorb;
                            state.SolarChargeKWh[t] += absorb;
                            soc += absorb * ctx.ChEffFor(absorb);
                        }
                        state.ExportKWh[t] = surplus - absorb;
                    }
                }
                else if (deficit > Eps)
                {
                    // Cover the house from the battery, never below the highest reserve still to
                    // come. The reserve is not monotonic — the bridge reserve at the last
                    // known-price quarter can jump above the quarters around it — so draining to
                    // the current quarter's reserve alone can leave the battery below a higher
                    // reserve that arrives later, which then blocks all stock sales for the day.
                    double availableStore = Math.Max(0.0, soc - ctx.ReserveFloor[t]);
                    double deficitEff = ctx.DisEffFor(deficit);
                    double deliver = Math.Min(deficit, Math.Min(availableStore * deficitEff, ctx.CappedDischargeKWh(t, soc)));
                    if (deliver > Eps)
                    {
                        state.DischargeKWh[t] += deliver;
                        soc -= deliver / ctx.DisEffFor(deliver);
                    }
                    state.ImportKWh[t] = deficit - deliver;
                }

                soc = Clamp(soc, 0.0, ctx.Capacity);
                state.SocEnd[t] = soc;
            }

            return state;
        }

        // ══════════════════════════════════════════════════════════════════
        // 2. Arbitrage: pair cheap charging with expensive discharging
        // ══════════════════════════════════════════════════════════════════

        /// <summary>
        /// Per-iteration scratch: everything that depends only on an index and on the current SOC
        /// path, which does not move while one block is being chosen. Filled once per arbitrage
        /// iteration instead of inside the pair loops — see the note on why that matters below.
        /// </summary>
        private sealed class Scratch
        {
            public double[] SocAtStart { get; }   // SOC at the start of each quarter
            public double[] ChargeCap { get; }    // AC kWh the quarter may still take, taper included
            public double[] ChEffCap { get; }     // charge efficiency at that cap
            public double[] DisCap { get; }       // AC kWh the quarter may still deliver
            public double[] DisEffCap { get; }    // discharge efficiency at that cap
            public double[] Slack { get; }        // socEnd - minSoc, room to drain
            public double[] Room { get; }         // maxSoc - socEnd, room to fill
            public double[] MinSlackFrom { get; } // suffix minimum of slack, for Candidate A
            public double[] MinRoomFrom { get; }  // suffix minimum of room, for Candidate C
            public double[] RoomMinTo { get; }    // per j: minimum of room over [i, j), for Candidate B
            public double[] TailDrain { get; }    // Candidate E: share of the extra store drained at k
            public double[] TailValue { get; }    // Candidate E: value of one kWh store entering at k
            public double[] TailDelivered { get; }// Candidate E: AC kWh delivered from one kWh store entering at k
            public double[] TailRoom { get; }     // Candidate E: max store entering at k that fits the room

            public Scratch(int n)
            {
                SocAtStart = new double[n];
                ChargeCap = new double[n];
                ChEffCap = new double[n];
                DisCap = new double[n];
                DisEffCap = new double[n];
                Slack = new double[n];
                Room = new double[n];
                MinSlackFrom = new double[n];
                MinRoomFrom = new double[n];
                RoomMinTo = new double[n];
                TailDrain = new double[n + 1];
                TailValue = new double[n + 1];
                TailDelivered = new double[n + 1];
                TailRoom = new double[n + 1];
            }
        }

        /// <summary>The best profitable (charge, discharge) pairing found so far in one arbitrage iteration.</summary>
        private sealed class Candidate
        {
            public int I = NoSource;
            public int J = -1;
            public double Block;
            public double ProfitPerKWh;
            public bool IsRebuy;   // Candidate D: the charge quarter comes AFTER the discharge
            public double Store;   // Candidate E: store added at I
            public int TailStart;  // Candidate E: first quarter that drains
            public int ShiftTo;    // Candidate F: quarter that gets the discharge (I gives it up)

            public bool Found => I != NoSource;
        }

        /// <summary>
        /// Recomputes everything in <see cref="Scratch"/> for the current SOC path. Filling this
        /// once per iteration — rather than inside the pair loops — is what keeps the search
        /// quadratic in the horizon instead of cubic: 3.5 s per solve at 72 hours became
        /// noticeably worse before this, and the production NAS is slower still.
        /// </summary>
        private static void FillScratch(Context ctx, State state, Scratch scratch)
        {
            for (int t = 0; t < ctx.N; t++)
            {
                scratch.SocAtStart[t] = t == 0 ? Clamp(ctx.Spec.InitialSocKWh, 0.0, ctx.Capacity) : state.SocEnd[t - 1];
                scratch.ChargeCap[t] = ctx.TaperedChargeKWh(t, scratch.SocAtStart[t]);
                scratch.ChEffCap[t] = ctx.ChEffFor(scratch.ChargeCap[t]);
                scratch.DisCap[t] = ctx.CappedDischargeKWh(t, scratch.SocAtStart[t]);
                scratch.DisEffCap[t] = ctx.DisEffFor(scratch.DisCap[t]);
                scratch.Slack[t] = state.SocEnd[t] - ctx.ArbitrageMinSoc[t];
                scratch.Room[t] = ctx.MaxSoc[t] - state.SocEnd[t];
            }

            // Below the knee the cap follows the SOC: lowering the path (A, D, F) must not push a
            // later discharge that is already allocated above its cap. Without this the plan
            // promised discharge the battery cannot deliver (replays 06-10/07-10: up to 0,32 kWh).
            for (int t = 0; t + 1 < ctx.N; t++)
            {
                double need = ctx.SocNeededFor(t + 1, state.DischargeKWh[t + 1]);
                if (need > 0.0)
                    scratch.Slack[t] = Math.Min(scratch.Slack[t], state.SocEnd[t] - need);
            }

            for (int t = ctx.N - 1; t >= 0; t--)
            {
                scratch.MinSlackFrom[t] = t == ctx.N - 1 ? scratch.Slack[t] : Math.Min(scratch.Slack[t], scratch.MinSlackFrom[t + 1]);
                scratch.MinRoomFrom[t] = t == ctx.N - 1 ? scratch.Room[t] : Math.Min(scratch.Room[t], scratch.MinRoomFrom[t + 1]);
            }
        }

        /// <summary>
        /// What one more kWh delivered at j is worth: the avoided import price while a deficit
        /// remains there, otherwise the export price (only when export is allowed at j). Returns
        /// false when discharging at j cannot be valued at all, in which case j must be skipped
        /// entirely — including Candidates A, B and D. refundJ is the storage tax refund an exported
        /// kWh earns when it was charged from the grid (0 when j avoids an import).
        /// </summary>
        private static bool TryGetDischargeValue(Context ctx, State state, int j, out double valueJ, out double valueLimit, out double refundJ)
        {
            refundJ = 0.0;
            if (state.ImportKWh[j] > Eps)
            {
                valueJ = ctx.PricePoints[j].BuyEurPerKWh;   // avoided import
                valueLimit = state.ImportKWh[j];
            }
            else
            {
                if (!ctx.Opt.AllowExport || ctx.PricePoints[j].ReserveOnly)
                {
                    valueJ = 0.0;
                    valueLimit = 0.0;
                    return false;   // self-consumption, or no export on predicted quarters
                }
                valueJ = ctx.PricePoints[j].BatterySell();  // exported
                refundJ = ctx.PricePoints[j].StorageTaxRefundEurPerKWh * ctx.DiscountAt[j];  // only for grid-charged energy
                valueLimit = double.MaxValue;
            }
            valueJ *= ctx.DiscountAt[j];
            return true;
        }

        /// <summary>
        /// Discharge energy that is ALREADY in the battery. This energy was charged before the
        /// horizon began. Its purchase price is sunk and deliberately plays no part in choosing
        /// *when* to discharge — that would be a sunk-cost error and would reject genuinely good
        /// trades.
        ///
        /// The floor here is the wear cost of replacing this discharge later, at full power,
        /// divided by that replacement cycle's round trip — see <see cref="Context.ReplacementRoundTrip"/>.
        /// Anything sold above that is a genuine gain over not touching the battery.
        ///
        /// Feasibility: draining the store at j lowers the SOC path from j onward, which must
        /// stay at or above the reserve on every later quarter.
        /// </summary>
        private static void TryCandidateA(
            Context ctx, Scratch scratch, int j, double valueJ, double dischargeHeadroom, double valueLimit, Candidate best)
        {
            double stockDisEff = scratch.DisEffCap[j];
            double profitPerKWh = valueJ - ctx.CycleCost / ctx.ReplacementRoundTrip;
            if (profitPerKWh <= best.ProfitPerKWh + Eps) return;

            double block = Math.Min(BlockKWh, Math.Min(dischargeHeadroom, valueLimit));
            double storeDelta = block / stockDisEff;
            double allowed = Math.Min(storeDelta, scratch.MinSlackFrom[j]);
            if (allowed <= Eps) return;

            if (allowed < storeDelta)
            {
                storeDelta = allowed;
                block = storeDelta * stockDisEff;
            }
            if (block <= Eps) return;

            best.ProfitPerKWh = profitPerKWh;
            best.I = StockSource;
            best.J = j;
            best.Block = block;
            best.IsRebuy = false;
        }

        /// <summary>
        /// Room left on the tightest quarter of [i, j), for every i &lt; j, in one backward pass.
        /// Candidate B needs that minimum per pair; scanning it per pair is what made the search
        /// cubic, so it is filled once per j instead.
        /// </summary>
        private static void FillRoomMinTo(Scratch scratch, int j)
        {
            for (int i = j - 1; i >= 0; i--)
                scratch.RoomMinTo[i] = i == j - 1 ? scratch.Room[i] : Math.Min(scratch.Room[i], scratch.RoomMinTo[i + 1]);
        }

        /// <summary>Charge at an earlier quarter i, discharge at j.</summary>
        private static void TryCandidateB(
            Context ctx, State state, Scratch scratch, int j, double valueJ, double refundJ, double dischargeHeadroom, double disEffJ, double valueLimit, Candidate best)
        {
            for (int i = 0; i < j; i++)
            {
                if (ctx.PricePoints[i].ReserveOnly) continue;      // no grid charging on predicted quarters

                // Cap at i depends on the SOC the plan has reached by the start of i.
                double chargeHeadroom = scratch.ChargeCap[i] - state.ChargeKWh[i];
                if (chargeHeadroom <= Eps) continue;

                // What does one more kWh of AC charge at i cost?
                double costI;
                double costLimit;

                if (state.ExportKWh[i] > Eps)
                {
                    costI = ctx.PricePoints[i].SellEurPerKWh;      // forgone export revenue
                    costLimit = state.ExportKWh[i];
                }
                else
                {
                    costI = ctx.PricePoints[i].BuyEurPerKWh;       // imported from grid
                    costLimit = double.MaxValue;
                }
                bool gridChargeI = state.ExportKWh[i] <= Eps;
                costI *= ctx.DiscountAt[i];

                // Round trip of THIS pair, both sides read at the power the quarter can sustain
                // rather than at the sliver being placed — the decision uses the cap and the
                // bookkeeping further down (AllocateBlock) uses the fill.
                double pairRoundTrip = scratch.ChEffCap[i] * disEffJ;
                double pairDisEff = disEffJ;

                double profitPerKWh = valueJ + (gridChargeI ? refundJ : 0.0) - costI / pairRoundTrip - ctx.CycleCost;
                if (profitPerKWh <= best.ProfitPerKWh + Eps) continue;

                // Feasible block size, expressed in kWh delivered at j.
                double block = BlockKWh;
                block = Math.Min(block, dischargeHeadroom);
                block = Math.Min(block, valueLimit);
                block = Math.Min(block, chargeHeadroom * pairRoundTrip);
                block = Math.Min(block, costLimit * pairRoundTrip);

                // Raising the SOC by block/disEff across (i, j] must not exceed maxSoc.
                double storeDelta = block / pairDisEff;
                double allowed = Math.Min(storeDelta, scratch.RoomMinTo[i]);
                if (allowed <= Eps) continue;

                if (allowed < storeDelta)
                {
                    storeDelta = allowed;
                    block = storeDelta * pairDisEff;
                }
                // Below the knee each B block lifts the cap of its own and earlier quarters by a
                // fraction, so B would creep on in shrinking crumbs until MaxIterations and starve
                // Candidate E, which sells the same energy across the tail.
                if (block < MinPairBlockKWh) continue;

                best.ProfitPerKWh = profitPerKWh;
                best.I = i;
                best.J = j;
                best.Block = block;
                best.IsRebuy = false;
            }
        }

        /// <summary>
        /// Discharge at j now, buy it back at a later quarter k. The mirror image of Candidate B,
        /// and it has to exist for a reason that only shows up on real data: Candidate A may sell
        /// stock only while the SOC path stays above the reserve all the way to the end of the
        /// horizon. Energy the plan still needs tomorrow evening therefore cannot be sold tonight,
        /// however good tonight pays — on 06-08 that left the whole evening peak at €0,305
        /// untouched with 3,3 kWh in the battery, to be sold a day later after buying more at
        /// €0,16. Pairing the sale with its repurchase lifts the path back up after quarter k, so
        /// the trade becomes both visible and feasible.
        /// </summary>
        private static void TryCandidateD(
            Context ctx, State state, Scratch scratch, int j, double valueJ, double refundJ, double dischargeHeadroom, double valueLimit, Candidate best)
        {
            // Running minimum of the slack over [j, k), maintained as k ascends — the same value
            // an inner scan would otherwise have to recompute for every k.
            double dipSlack = double.MaxValue;

            for (int k = j + 1; k < ctx.N; k++)
            {
                dipSlack = Math.Min(dipSlack, scratch.Slack[k - 1]);

                if (ctx.PricePoints[k].ReserveOnly) continue;      // no grid charging on predicted quarters

                double rebuyHeadroom = scratch.ChargeCap[k] - state.ChargeKWh[k];
                if (rebuyHeadroom <= Eps) continue;

                double costK;
                double rebuyLimit;

                if (state.ExportKWh[k] > Eps)
                {
                    costK = ctx.PricePoints[k].SellEurPerKWh;      // forgone export revenue
                    rebuyLimit = state.ExportKWh[k];
                }
                else
                {
                    costK = ctx.PricePoints[k].BuyEurPerKWh;       // imported from grid
                    rebuyLimit = double.MaxValue;
                }
                costK *= ctx.DiscountAt[k];

                double rebuyRoundTrip = scratch.ChEffCap[k] * scratch.DisEffCap[j];
                double rebuyDisEff = scratch.DisEffCap[j];

                double rebuyProfit = valueJ + (state.ExportKWh[k] <= Eps ? refundJ : 0.0) - costK / rebuyRoundTrip - ctx.CycleCost;
                if (rebuyProfit <= best.ProfitPerKWh + Eps) continue;

                double rebuyBlock = BlockKWh;
                rebuyBlock = Math.Min(rebuyBlock, dischargeHeadroom);
                rebuyBlock = Math.Min(rebuyBlock, valueLimit);
                rebuyBlock = Math.Min(rebuyBlock, rebuyHeadroom * rebuyRoundTrip);
                rebuyBlock = Math.Min(rebuyBlock, rebuyLimit * rebuyRoundTrip);

                // The store dips between j and k and is level again afterwards, so only that
                // stretch has to stay above the reserve — which is exactly why this pairing frees
                // energy that Candidate A cannot touch.
                double rebuyStore = rebuyBlock / rebuyDisEff;
                double rebuyAllowed = Math.Min(rebuyStore, dipSlack);
                if (rebuyAllowed <= Eps) continue;

                if (rebuyAllowed < rebuyStore)
                {
                    rebuyStore = rebuyAllowed;
                    rebuyBlock = rebuyStore * rebuyDisEff;
                }
                if (rebuyBlock <= Eps) continue;

                best.ProfitPerKWh = rebuyProfit;
                best.I = k;
                best.J = j;
                best.Block = rebuyBlock;
                best.IsRebuy = true;
            }
        }

        /// <summary>
        /// Charge at i and keep it past the end of the horizon. No discharge quarter: the energy
        /// is valued at what replacing it would cost. Both sides are divided by the round trip,
        /// because both are AC-side purchases of the same stored kWh — one now, one later — so
        /// this is simply "is buying now cheaper than buying later". The cycle cost cancels: the
        /// kWh is discharged once whichever day it was charged, so subtracting it here would
        /// double-count against Candidate B, which already carries it.
        ///
        /// The value is realized after the horizon, so it is discounted at the horizon's end.
        /// Discounting costI as well (as Candidate B does) would make a distant cheap quarter look
        /// cheaper still, which is backwards for an option whose whole payoff lies beyond the plan.
        /// </summary>
        private static void TryCandidateC(Context ctx, State state, Scratch scratch, Candidate best)
        {
            if (!ctx.Opt.AllowCarryForward || ctx.Opt.ReservationPriceEurPerKWh <= 0.0) return;

            double carryValue = ctx.Opt.ReservationPriceEurPerKWh * ctx.DiscountAt[ctx.N];

            for (int i = 0; i < ctx.N; i++)
            {
                if (ctx.PricePoints[i].ReserveOnly) continue;      // no grid charging on predicted quarters

                double chargeHeadroom = scratch.ChargeCap[i] - state.ChargeKWh[i];
                if (chargeHeadroom <= Eps) continue;

                double costI;
                double costLimit;

                if (state.ExportKWh[i] > Eps)
                {
                    costI = ctx.PricePoints[i].SellEurPerKWh;      // forgone export revenue
                    costLimit = state.ExportKWh[i];
                }
                else
                {
                    costI = ctx.PricePoints[i].BuyEurPerKWh;       // imported from grid
                    costLimit = double.MaxValue;
                }

                // Carry-forward has no discharge quarter inside the horizon, so the charge side is
                // priced at the power quarter i would run at and the discharge side at what a
                // well-planned future discharge would achieve.
                double carryRoundTrip = scratch.ChEffCap[i]
                                      * ctx.Efficiency.DischargeAt(Math.Max(0.1, ctx.Spec.MaxDischargeKW));

                double profitPerKWh = (carryValue - costI) / carryRoundTrip;
                if (profitPerKWh <= best.ProfitPerKWh + Eps) continue;

                double block = BlockKWh;
                block = Math.Min(block, chargeHeadroom * carryRoundTrip);
                block = Math.Min(block, costLimit * carryRoundTrip);

                // The SOC stays raised from i to the end of the horizon — nothing gives it back —
                // so every quarter from i onward must have room for it.
                double carryDisEff = ctx.Efficiency.DischargeAt(Math.Max(0.1, ctx.Spec.MaxDischargeKW));
                double storeDelta = block / carryDisEff;
                double allowed = Math.Min(storeDelta, scratch.MinRoomFrom[i]);
                if (allowed <= Eps) continue;

                if (allowed < storeDelta)
                {
                    storeDelta = allowed;
                    block = storeDelta * carryDisEff;
                }
                if (block <= Eps) continue;

                best.ProfitPerKWh = profitPerKWh;
                best.I = i;
                best.J = CarryTarget;
                best.Block = block;
                best.IsRebuy = false;
            }
        }

        /// <summary>
        /// Discharge more at j by covering less of a later quarter k from the battery: the energy
        /// is already stored, so moving it costs no round trip. Candidate D can only refill by
        /// charging from the grid and so never sees this; on 07-10 that left 18:45 unsold at €0,396
        /// while the same energy covered the house at €0,34 later that night. The baseline pass
        /// assigns the house cover first and no other candidate ever takes a discharge away.
        ///
        /// The SOC dips over [j, k) only — same feasibility as D. A quarter whose discharge is
        /// moved away entirely is marked Held, so it executes as Disabled (idle) instead of
        /// ZeroNetHome, which would cover the house from the battery anyway.
        /// </summary>
        private static void TryCandidateF(
            Context ctx, State state, Scratch scratch, int j, double valueJ, double dischargeHeadroom, double valueLimit, Candidate best)
        {
            double disEffJ = scratch.DisEffCap[j];

            // Later quarters: the SOC dips over [j, k).
            double dipSlack = double.MaxValue;
            for (int k = j + 1; k < ctx.N; k++)
            {
                dipSlack = Math.Min(dipSlack, scratch.Slack[k - 1]);
                if (dipSlack <= Eps) break;   // the path cannot dip any further from here on

                TryShiftFrom(ctx, state, j, k, valueJ, dischargeHeadroom, valueLimit, disEffJ, dipSlack, best);
            }

            // Earlier quarters: the energy stays in over [k, j), so the SOC rises there. Lets the
            // greedy undo an early export once a later quarter turns out to be worth more.
            double room = double.MaxValue;
            for (int k = j - 1; k >= 0; k--)
            {
                room = Math.Min(room, scratch.Room[k]);
                if (room <= Eps) break;

                TryShiftFrom(ctx, state, j, k, valueJ, dischargeHeadroom, valueLimit, disEffJ, room, best);
            }
        }

        /// <summary>One (j, k) pair of Candidate F; limitStore is the dip slack or the room in between.</summary>
        private static void TryShiftFrom(
            Context ctx, State state, int j, int k, double valueJ, double dischargeHeadroom, double valueLimit,
            double disEffJ, double limitStore, Candidate best)
        {
            {
                double heldKWh = state.DischargeKWh[k];
                if (heldKWh <= Eps) return;

                // Marginal kWh at k: export first if it exports, else the house cover.
                double deficitK = Math.Max(0.0, ctx.PricePoints[k].NetLoadWh / 1000.0);
                double coveredK = Math.Max(0.0, deficitK - state.ImportKWh[k]);
                bool exportsAtK = heldKWh > coveredK + Eps;
                double lossK = (exportsAtK ? ctx.PricePoints[k].BatterySell() : ctx.PricePoints[k].BuyEurPerKWh)
                             * ctx.DiscountAt[k];

                // Quick bound at cap efficiencies before the exact check below.
                double ratio = ctx.DisEffFor(heldKWh) / disEffJ;
                double profitPerKWh = valueJ - lossK * ratio;
                if (profitPerKWh <= Math.Max(best.ProfitPerKWh, ShiftMarginEurPerKWh) + Eps) return;

                // Exact, as the rebuild drains: the efficiency curve charges a fixed overhead per
                // quarter, so moving a sliver between two low-power quarters can cost more stored
                // energy at j than it frees at k. Approximating this let the SOC path run 2.6 kWh
                // below the reserve on the 07-10 replay.
                double block = Math.Min(BlockKWh, Math.Min(dischargeHeadroom, valueLimit));

                // The store k can give back within its price tier, and what the path can dip.
                double floorKWh = exportsAtK ? coveredK : 0.0;
                double maxStore = Math.Min(Drain(ctx, heldKWh) - Drain(ctx, floorKWh), limitStore);
                if (maxStore <= Eps) return;

                double oldJ = state.DischargeKWh[j];
                double baseJ = Drain(ctx, oldJ);
                double store = Drain(ctx, oldJ + block) - baseJ;
                if (store > maxStore)
                {
                    block = InverseDrain(ctx, baseJ + maxStore, oldJ + block) - oldJ;
                    store = Drain(ctx, oldJ + block) - baseJ;
                }
                if (block < MinPairBlockKWh) return;

                double lostK = heldKWh - InverseDrain(ctx, Drain(ctx, heldKWh) - store, heldKWh);
                profitPerKWh = (valueJ * block - lossK * lostK) / block;
                if (profitPerKWh <= Math.Max(best.ProfitPerKWh, ShiftMarginEurPerKWh) + Eps) return;

                best.ProfitPerKWh = profitPerKWh;
                best.I = k;
                best.J = ShiftTarget;
                best.ShiftTo = j;
                best.Block = block;
                best.IsRebuy = false;
            }
        }

        /// <summary>Commits a Candidate F block: more discharge at ShiftTo, less at I, SOC dips in between.</summary>
        private static void AllocateShift(Context ctx, State state, Candidate best)
        {
            int j = best.ShiftTo, k = best.I;
            double deliver = best.Block;

            // Exact drains, as the rebuild computes them: a reduction at k must free exactly what
            // j now drains, or the SOC path drifts above the rebuilt one with every shift.
            double oldJ = state.DischargeKWh[j];
            double store = Drain(ctx, oldJ + deliver) - Drain(ctx, oldJ);

            double heldK = state.DischargeKWh[k];
            double targetDrainK = Math.Max(0.0, Drain(ctx, heldK) - store);
            double newK = InverseDrain(ctx, targetDrainK, heldK);
            double reduceK = heldK - newK;

            state.DischargeKWh[j] += deliver;
            if (state.ImportKWh[j] > Eps)
                state.ImportKWh[j] = Math.Max(0.0, state.ImportKWh[j] - deliver);

            // Export goes first at k, the rest is imported instead.
            double deficitK = Math.Max(0.0, ctx.PricePoints[k].NetLoadWh / 1000.0);
            double exportPartK = Math.Max(0.0, heldK - Math.Max(0.0, deficitK - state.ImportKWh[k]));
            double fromHouse = Math.Max(0.0, reduceK - exportPartK);

            state.DischargeKWh[k] = heldK - reduceK;
            state.ImportKWh[k] += fromHouse;
            if (state.DischargeKWh[k] <= Eps)
            {
                state.DischargeKWh[k] = 0.0;
                state.Held[k] = true;
            }

            // What k actually frees (equals store unless k ran out).
            double freed = Drain(ctx, heldK) - Drain(ctx, state.DischargeKWh[k]);

            if (k > j)
            {
                // Sold earlier: the path dips until k gives it back.
                for (int t = j; t < k; t++)
                    state.SocEnd[t] -= store;
                for (int t = k; t < ctx.N; t++)
                    state.SocEnd[t] -= store - freed;
            }
            else
            {
                // Sold later: the energy k no longer takes stays in until j.
                for (int t = k; t < j; t++)
                    state.SocEnd[t] += freed;
                for (int t = j; t < ctx.N; t++)
                    state.SocEnd[t] += freed - store;
            }
        }

        /// <summary>
        /// Re-adds house cover the baseline dropped. The baseline covers the house on the SOC path
        /// before arbitrage; arbitrage then charges more and the path rises, but the import stays.
        /// Zero Net Home covers the whole house at runtime, so that left energy unplanned (replay
        /// 06-10 17:15: 1,16 kWh, ending below the reserve). Full cover only, within the slack of
        /// the rest of the path, so no planned sale or reserve is touched.
        /// </summary>
        private static void RecoverHouseCover(Context ctx, State state)
        {
            int n = ctx.N;
            double initial = Clamp(ctx.Spec.InitialSocKWh, 0.0, ctx.Capacity);
            double soc = initial;

            // 1. Partial cover cannot be executed (ZNH covers all): drop it, the store stays in.
            //    Candidate F reduces cover in blocks and leaves such remainders behind.
            for (int t = 0; t < n; t++)
            {
                double deficit = Math.Max(0.0, ctx.PricePoints[t].NetLoadWh / 1000.0);
                double dis = state.DischargeKWh[t];
                if (deficit > Eps && state.ChargeKWh[t] <= Eps && dis > Eps
                    && dis < Math.Min(deficit, ctx.CappedDischargeKWh(t, soc)) - ReserveToleranceKWh)
                {
                    state.ImportKWh[t] += dis;
                    state.DischargeKWh[t] = 0.0;
                    dis = 0.0;
                }

                soc = Clamp(
                    soc + state.ChargeKWh[t] * ctx.ChEffFor(state.ChargeKWh[t]) - Drain(ctx, dis),
                    0.0, ctx.Capacity);
            }

            // 2. SOC path exactly as BuildPlanAndClassify computes it.
            var socEnd = new double[n];
            soc = initial;
            for (int t = 0; t < n; t++)
            {
                soc = Clamp(
                    soc + state.ChargeKWh[t] * ctx.ChEffFor(state.ChargeKWh[t]) - Drain(ctx, state.DischargeKWh[t]),
                    0.0, ctx.Capacity);
                socEnd[t] = soc;
            }

            // Stored energy left at the end is worth the reservation price when carry-forward is on.
            double keepValue = ctx.Opt.AllowCarryForward && ctx.Opt.ReservationPriceEurPerKWh > 0.0
                ? ctx.Opt.ReservationPriceEurPerKWh / ctx.Efficiency.ChargeAt(Math.Max(0.1, ctx.Spec.MaxChargeKW))
                : 0.0;

            // 3. Dearest quarters first: leftover energy is worth most where buying costs most.
            //    Held quarters too: F emptied them for an earlier sale, the slack keeps that sale.
            var order = new List<int>();
            for (int t = 0; t < n; t++)
            {
                double deficit = Math.Max(0.0, ctx.PricePoints[t].NetLoadWh / 1000.0);
                if (deficit > Eps && state.ChargeKWh[t] <= Eps && state.DischargeKWh[t] < deficit - Eps)
                    order.Add(t);
            }
            order.Sort((a, b) =>
            {
                int byPrice = ctx.PricePoints[b].BuyEurPerKWh.CompareTo(ctx.PricePoints[a].BuyEurPerKWh);
                return byPrice != 0 ? byPrice : a.CompareTo(b);
            });

            foreach (int t in order)
            {
                double deficit = Math.Max(0.0, ctx.PricePoints[t].NetLoadWh / 1000.0);
                double oldDis = state.DischargeKWh[t];

                double socStart = t == 0 ? initial : socEnd[t - 1];
                double target = Math.Min(deficit, ctx.CappedDischargeKWh(t, socStart));
                if (target <= oldDis + Eps) continue;

                double extraDrain = Drain(ctx, target) - Drain(ctx, oldDis);

                // Room above the reserve over the rest of the horizon.
                double slack = double.MaxValue;
                for (int u = t; u < n; u++)
                    slack = Math.Min(slack, socEnd[u] - ctx.ReserveFloor[u]);
                if (extraDrain > slack - 2.0 * ReserveToleranceKWh) continue;

                // Below the knee the cap follows the SOC: a lower path must not push a later
                // planned discharge (or an earlier top-up) above its cap.
                bool capsHold = true;
                for (int u = t + 1; u < n && capsHold; u++)
                {
                    if (state.DischargeKWh[u] <= Eps) continue;
                    capsHold = ctx.CappedDischargeKWh(u, socEnd[u - 1] - extraDrain) >= state.DischargeKWh[u] - Eps;
                }
                if (!capsHold) continue;

                double delta = target - oldDis;
                double gain = delta * (ctx.PricePoints[t].BuyEurPerKWh - ctx.CycleCost) - extraDrain * keepValue;
                if (gain <= Eps) continue;

                state.DischargeKWh[t] = target;
                state.ImportKWh[t] = Math.Max(0.0, state.ImportKWh[t] - delta);
                state.Held[t] = false;
                for (int u = t; u < n; u++)
                {
                    socEnd[u] -= extraDrain;
                    state.SocEnd[u] -= extraDrain;
                }
            }
        }

        /// <summary>Stored kWh a quarter drains to deliver this much AC, as the rebuild computes it.</summary>
        private static double Drain(Context ctx, double deliveredKWh)
            => deliveredKWh <= Eps ? 0.0 : deliveredKWh / ctx.DisEffFor(deliveredKWh);

        /// <summary>Delivered kWh in [0, max] whose drain equals targetDrain (Drain is increasing).</summary>
        private static double InverseDrain(Context ctx, double targetDrain, double max)
        {
            if (targetDrain <= Eps) return 0.0;

            double lo = 0.0, hi = max;
            for (int i = 0; i < 40; i++)
            {
                double mid = (lo + hi) / 2.0;
                if (Drain(ctx, mid) < targetDrain) lo = mid; else hi = mid;
            }
            return (lo + hi) / 2.0;
        }

        /// <summary>
        /// Per quarter k, what one extra kWh of store entering k is worth to the knee-limited
        /// quarters from k onward. Below the knee a quarter can deliver only a slice of a higher
        /// SOC, so the rest flows on to the next quarter. Backward recurrence, O(N).
        /// </summary>
        private static void FillTail(Context ctx, State state, Scratch scratch)
        {
            int n = ctx.N;
            scratch.TailDrain[n] = 0.0;
            scratch.TailValue[n] = 0.0;
            scratch.TailDelivered[n] = 0.0;
            scratch.TailRoom[n] = double.MaxValue;

            for (int k = n - 1; k >= 0; k--)
            {
                double drain = 0.0, eff = 1.0, value = 0.0;

                // Only quarters already running at their SOC-dependent cap take a slice. An empty
                // battery counts too (cap 0, discharge 0): that is the 06-10 deadlock case.
                if (state.DischargeKWh[k] >= scratch.DisCap[k] - Eps
                    && TryGetDischargeValue(ctx, state, k, out value, out double valueLimit, out _))
                {
                    double slope = (ctx.CappedDischargeKWh(k, scratch.SocAtStart[k] + BlockKWh) - scratch.DisCap[k]) / BlockKWh;

                    // Import left below one slice: the rest of the slice is exported. Blend both
                    // tiers instead of dropping the quarter from the tail (08-10 20:30: 7 Wh import
                    // left, 0,38 export ignored).
                    double slice = slope * BlockKWh;
                    if (slope > Eps && valueLimit < slice && ctx.Opt.AllowExport && !ctx.PricePoints[k].ReserveOnly)
                    {
                        double sellValue = ctx.PricePoints[k].BatterySell() * ctx.DiscountAt[k];
                        value = (value * valueLimit + sellValue * (slice - valueLimit)) / slice;
                        valueLimit = slice;
                    }

                    if (slope > Eps && valueLimit >= slice)
                    {
                        eff = scratch.DisEffCap[k];
                        drain = Math.Min(1.0, slope / eff);
                    }
                }

                double keep = 1.0 - drain;
                scratch.TailDrain[k] = drain;
                scratch.TailValue[k] = drain * eff * value + keep * scratch.TailValue[k + 1];
                scratch.TailDelivered[k] = drain * eff + keep * scratch.TailDelivered[k + 1];
                scratch.TailRoom[k] = keep <= Eps
                    ? double.MaxValue
                    : Math.Min(scratch.Room[k], scratch.TailRoom[k + 1]) / keep;
            }
        }

        /// <summary>
        /// Charge at i, carry the store to j, then let it flow through the knee-limited quarters
        /// from j onward. Candidate B credits one discharge quarter only; below the knee that
        /// quarter can take only a slice of a higher SOC, so B stops (or, on an empty battery,
        /// never starts) while the energy would be sold across the whole tail.
        /// Whatever the tail leaves stays in the battery and is valued at zero here.
        /// </summary>
        private static void TryCandidateE(Context ctx, State state, Scratch scratch, int j, Candidate best)
        {
            if (ctx.DischargeCapability.Samples == 0 || ctx.Capacity <= 0.0) return;

            // The tail starts at j; [i, j) only carries the store.
            double delivered = scratch.TailDelivered[j];
            if (delivered <= Eps) return;
            double tailValue = scratch.TailValue[j] / delivered;

            for (int i = 0; i < j; i++)
            {
                if (ctx.PricePoints[i].ReserveOnly) continue;      // no grid charging on predicted quarters

                double chargeHeadroom = scratch.ChargeCap[i] - state.ChargeKWh[i];
                if (chargeHeadroom <= Eps) continue;

                double costI;
                double costLimit;

                if (state.ExportKWh[i] > Eps)
                {
                    costI = ctx.PricePoints[i].SellEurPerKWh;      // forgone export revenue
                    costLimit = state.ExportKWh[i];
                }
                else
                {
                    costI = ctx.PricePoints[i].BuyEurPerKWh;       // imported from grid
                    costLimit = double.MaxValue;
                }
                costI *= ctx.DiscountAt[i];

                // Per kWh delivered, same basis as Candidate B.
                double chEff = scratch.ChEffCap[i];
                double profitPerKWh = tailValue - costI / (chEff * delivered) - ctx.CycleCost;
                if (profitPerKWh <= best.ProfitPerKWh + Eps) continue;

                // Store added at i; small enough for the linear slope to hold.
                double store = BlockKWh;
                store = Math.Min(store, chargeHeadroom * chEff);
                store = Math.Min(store, costLimit * chEff);
                store = Math.Min(store, Math.Min(scratch.RoomMinTo[i], scratch.TailRoom[j]));
                if (store <= Eps) continue;

                best.ProfitPerKWh = profitPerKWh;
                best.I = i;
                best.J = TailTarget;
                best.Block = store * delivered;
                best.Store = store;
                best.TailStart = j;
                best.IsRebuy = false;
            }
        }

        /// <summary>
        /// Commits a Candidate E block: charge at I, then drain each tail quarter's share of what
        /// is still flowing. Uses the TailDrain filled in the same iteration.
        /// </summary>
        private static void AllocateTail(Context ctx, State state, Scratch scratch, Candidate best)
        {
            double store = best.Store;
            double acCharge = store / ctx.ChEffFor(state.ChargeKWh[best.I] + store);

            state.ChargeKWh[best.I] += acCharge;
            if (state.ExportKWh[best.I] > Eps)
            {
                double fromSolar = Math.Min(acCharge, state.ExportKWh[best.I]);
                state.SolarChargeKWh[best.I] += fromSolar;
                state.ExportKWh[best.I] -= fromSolar;
            }

            // Carried untouched over [I, TailStart), then each tail quarter drains its share.
            double flowing = store;
            for (int k = best.I; k < ctx.N; k++)
            {
                double drain = k >= best.TailStart ? scratch.TailDrain[k] * flowing : 0.0;
                if (drain > Eps)
                {
                    double deliver = drain * scratch.DisEffCap[k];
                    // Drain at the efficiency the rebuild will use, so the SOC path stays consistent.
                    drain = Math.Min(flowing, deliver / ctx.DisEffFor(state.DischargeKWh[k] + deliver));

                    state.DischargeKWh[k] += deliver;
                    if (state.ImportKWh[k] > Eps)
                        state.ImportKWh[k] = Math.Max(0.0, state.ImportKWh[k] - deliver);

                    flowing -= drain;
                }
                state.SocEnd[k] += flowing;
            }
        }

        /// <summary>
        /// One arbitrage iteration: evaluates Candidates A, B and D for every discharge quarter j,
        /// then Candidates C and E once for the whole horizon, and returns whichever pairing scored best.
        /// </summary>
        private static Candidate FindBestCandidate(Context ctx, State state, Scratch scratch)
        {
            var best = new Candidate();

            // Candidate E only exists with a measured discharge knee.
            bool tailEnabled = ctx.DischargeCapability.Samples > 0 && ctx.Capacity > 0.0;
            if (tailEnabled)
                FillTail(ctx, state, scratch);

            // j starts at 0: Candidate A discharges energy already in the battery and needs no
            // earlier charge quarter, so index 0 is a valid discharge target. Candidate B does
            // require i < j, but its inner loop simply doesn't run when j == 0.
            //
            // This must not be raised to 1. Index 0 is the CURRENT quarter, and the plan is
            // re-solved every quarter — barring index 0 from discharging would push the discharge
            // one quarter into the future on every solve, so it would never actually execute: the
            // plan looks correct for future quarters while the current quarter silently falls back
            // to the ZeroNetHome baseline, forever.
            for (int j = 0; j < ctx.N; j++)
            {
                // A and D drain energy already on the path: cap at the path's SOC.
                double dischargeHeadroom = scratch.DisCap[j] - state.DischargeKWh[j];

                // v1.0.145 read B's cap at SocAtStart + BlockKWh against the empty-battery deadlock.
                // That overstated the cap whenever the pair's store was smaller than a block, so
                // discharges ran above the knee and B crept toward the cap in ever smaller blocks
                // until MaxIterations. Candidate E now covers that case; B is back on the path's SOC.
                //double pairDisCap = ctx.CappedDischargeKWh(j, scratch.SocAtStart[j] + BlockKWh);
                //double pairHeadroom = pairDisCap - state.DischargeKWh[j];

                bool tail = tailEnabled && scratch.TailDrain[j] > Eps;
                if (dischargeHeadroom <= Eps && !tail) continue;

                if (!TryGetDischargeValue(ctx, state, j, out double valueJ, out double valueLimit, out double refundJ)) continue;

                if (dischargeHeadroom > Eps)
                {
                    TryCandidateA(ctx, scratch, j, valueJ + refundJ * Clamp(ctx.Opt.StockGridShare, 0.0, 1.0), dischargeHeadroom, valueLimit, best);

                    FillRoomMinTo(scratch, j);
                    TryCandidateB(ctx, state, scratch, j, valueJ, refundJ, dischargeHeadroom, scratch.DisEffCap[j], valueLimit, best);

                    TryCandidateD(ctx, state, scratch, j, valueJ, refundJ, dischargeHeadroom, valueLimit, best);
                    if (ctx.Opt.AllowShift)
                        TryCandidateF(ctx, state, scratch, j, valueJ, dischargeHeadroom, valueLimit, best);
                }
                else
                {
                    FillRoomMinTo(scratch, j);
                }

                if (tail)
                    TryCandidateE(ctx, state, scratch, j, best);
            }

            TryCandidateC(ctx, state, scratch, best);

            return best;
        }

        /// <summary>
        /// Commits the winning candidate: moves the energy, updates the SOC path over exactly the
        /// stretch it affects, and leaves everything else untouched for the next iteration.
        /// </summary>
        private static void AllocateBlock(Context ctx, State state, Candidate best)
        {
            double deliver = best.Block;
            double allocDisEff = best.J == CarryTarget
                ? ctx.Efficiency.DischargeAt(Math.Max(0.1, ctx.Spec.MaxDischargeKW))
                : ctx.DisEffFor(state.DischargeKWh[best.J] + deliver);

            double store = deliver / allocDisEff;        // store drained at j

            if (best.I == StockSource)
            {
                // Discharge from the initial stock: no charge quarter involved.
                // The SOC path from best.J onward drops by the drained store.
                state.DischargeKWh[best.J] += deliver;
                if (state.ImportKWh[best.J] > Eps)
                    state.ImportKWh[best.J] = Math.Max(0.0, state.ImportKWh[best.J] - deliver);

                for (int k = best.J; k < ctx.N; k++)
                    state.SocEnd[k] -= store;

                return;
            }

            double acCharge = store / ctx.ChEffFor(state.ChargeKWh[best.I] + store);   // AC energy needed at i

            state.ChargeKWh[best.I] += acCharge;
            if (state.ExportKWh[best.I] > Eps)
            {
                double fromSolar = Math.Min(acCharge, state.ExportKWh[best.I]);
                state.SolarChargeKWh[best.I] += fromSolar;
                state.ExportKWh[best.I] -= fromSolar;
            }

            if (best.J == CarryTarget)
            {
                // Kept past the end of the horizon: the SOC stays raised all the way out.
                for (int k = best.I; k < ctx.N; k++)
                    state.SocEnd[k] += store;

                return;
            }

            state.DischargeKWh[best.J] += deliver;
            if (state.ImportKWh[best.J] > Eps)
                state.ImportKWh[best.J] = Math.Max(0.0, state.ImportKWh[best.J] - deliver);

            if (best.IsRebuy)
            {
                // Sold at best.J and bought back at best.I: the store dips in between and is level
                // again from best.I onward, which is what makes the sale feasible at all.
                for (int k = best.J; k < best.I; k++)
                    state.SocEnd[k] -= store;

                return;
            }

            for (int k = best.I; k < best.J; k++)
                state.SocEnd[k] += store;
        }

        /// <summary>
        /// Repeatedly finds the most profitable feasible pairing and allocates one block to it,
        /// until no profitable pairing remains or the safety valve trips. Returns the scratch
        /// state as filled for the final (non-allocating) iteration, so <see cref="ExplainWhyNotSold"/>
        /// can reuse every term the search itself last saw.
        /// </summary>
        private static Scratch RunArbitragePass(Context ctx, State state, out Scratch finalScratch, Action<string>? trace = null)
        {
            var scratch = new Scratch(ctx.N);

            for (int iter = 0; iter < MaxIterations; iter++)
            {
                FillScratch(ctx, state, scratch);

                var best = FindBestCandidate(ctx, state, scratch);
                if (!best.Found || best.Block <= Eps) break;   // nothing profitable left

                if (trace != null)
                    TraceCandidate(ctx, iter, best, trace);

                if (best.J == TailTarget)
                    AllocateTail(ctx, state, scratch, best);
                else if (best.J == ShiftTarget)
                    AllocateShift(ctx, state, best);
                else
                    AllocateBlock(ctx, state, best);
            }

            finalScratch = scratch;
            return scratch;
        }

        /// <summary>Diagnostic: one line per allocated block (only with a trace sink).</summary>
        private static void TraceCandidate(Context ctx, int iter, Candidate best, Action<string> trace)
        {
            string At(int t) => t >= 0 && t < ctx.N ? ctx.PricePoints[t].Start.ToString("dd HH:mm") : t.ToString();

            string kind = best.J switch
            {
                CarryTarget => $"C carry  i {At(best.I)}",
                TailTarget => $"E tail   i {At(best.I)} tail {At(best.TailStart)}",
                ShiftTarget => $"F shift  from {At(best.I)} to {At(best.ShiftTo)}",
                _ when best.I == StockSource => $"A stock  j {At(best.J)}",
                _ when best.IsRebuy => $"D rebuy  j {At(best.J)} k {At(best.I)}",
                _ => $"B pair   i {At(best.I)} j {At(best.J)}"
            };
            trace($"iter {iter,4} {kind,-40} block {best.Block:F3} profit {best.ProfitPerKWh:F4}");
        }

        // ══════════════════════════════════════════════════════════════════
        // 2b. Why the search stopped
        // ══════════════════════════════════════════════════════════════════

        /// <summary>
        /// Only called when a trace sink was given. "The battery ends the horizon with energy left
        /// while prices were high" is not answerable from the plan alone: the reason is per
        /// quarter, and it is one of three — the sale was not profitable, there was no room left to
        /// deliver it, or the SOC path could not go any lower without breaking the reserve.
        /// Reconstructing that afterwards is guesswork; this reuses the scratch state from the
        /// search's last iteration, where every term is still valid.
        /// </summary>
        private static void ExplainWhyNotSold(Context ctx, State state, Scratch scratch, Action<string> trace)
        {
            for (int j = 0; j < ctx.N; j++)
            {
                if (state.DischargeKWh[j] >= scratch.DisCap[j] - Eps) continue;   // quarter is already full

                bool avoidsImport = state.ImportKWh[j] > Eps;
                double rawValue = avoidsImport
                    ? ctx.PricePoints[j].BuyEurPerKWh
                    : ctx.PricePoints[j].BatterySell();

                if (!avoidsImport && (!ctx.Opt.AllowExport || ctx.PricePoints[j].ReserveOnly))
                {
                    trace($"{ctx.PricePoints[j].Start:dd-MM HH:mm} not sold: export not allowed here");
                    continue;
                }

                double value = rawValue * ctx.DiscountAt[j];
                double floor = ctx.CycleCost / ctx.ReplacementRoundTrip;
                double profit = value - floor;

                // Anything under this cannot carry a block worth allocating, so "profitable but not
                // taken" would be misleading — the store simply has nothing left to give between
                // here and the end of the horizon.
                const double UsefulSlackKWh = 0.01;

                string reason =
                    profit <= Eps ? $"value {value:F4} <= floor {floor:F4}"
                    : scratch.MinSlackFrom[j] < UsefulSlackKWh ? "SOC path has no room left above the reserve"
                    : $"PROFITABLE at {profit:F4} EUR/kWh but not taken";

                trace($"{ctx.PricePoints[j].Start:dd-MM HH:mm} not sold: {reason} " +
                      $"(value {value:F4}, floor {floor:F4}, slack {scratch.MinSlackFrom[j]:F4} kWh, " +
                      $"headroom {scratch.DisCap[j] - state.DischargeKWh[j]:F2} kWh)");
            }
        }

        // ══════════════════════════════════════════════════════════════════
        // 3. Rebuild the SOC path and classify
        // ══════════════════════════════════════════════════════════════════

        /// <summary>
        /// Replays the allocation into an explicit SOC path, classifies every quarter as
        /// Charge / Discharge / ZeroNetHome, and accumulates the objective. Kept separate from the
        /// arbitrage search itself: the search decides with cap-based efficiencies (see the note
        /// in <see cref="Context.ChEffFor"/>), this reports what the plan really achieves.
        /// </summary>
        private static PlanResult BuildPlanAndClassify(Context ctx, State state)
        {
            var plan = new List<PlanStep>(ctx.N);
            double objective = 0.0;
            var gridChargeAll = new double[ctx.N];
            var houseCoverAll = new double[ctx.N];
            var batteryExportAll = new double[ctx.N];
            double soc = Clamp(ctx.Spec.InitialSocKWh, 0.0, ctx.Capacity);

            for (int t = 0; t < ctx.N; t++)
            {
                double socStart = soc;

                // SOC leads. Zero Net Home covers the whole house at runtime whatever was planned,
                // so once the reserve is reached — the SOC sits on it, or covering this quarter
                // would cross it — the quarter is HoldReserve: store live surplus, never discharge.
                // 06-10: planned 0-8 W but labelled Zero Net Home, the batteries covered the house
                // and ran to 0% overnight. Grid charging and export keep their own mode.
                double houseDeficit = Math.Max(0.0, ctx.PricePoints[t].NetLoadWh / 1000.0);
                double gridChargeAtT = Math.Max(0.0, state.ChargeKWh[t] - state.SolarChargeKWh[t]);
                // What ZNH actually delivers: the house, up to what the battery can give.
                double coverCap = Math.Min(houseDeficit, ctx.CappedDischargeKWh(t, socStart));
                bool atReserve = socStart <= ctx.ReserveFloor[t] + ReserveToleranceKWh;
                bool coverCrossesReserve = houseDeficit > Eps
                    && socStart - Drain(ctx, coverCap) < ctx.ReserveFloor[t] - ReserveToleranceKWh;

                if ((atReserve || coverCrossesReserve)
                    && gridChargeAtT <= Eps
                    && state.DischargeKWh[t] <= houseDeficit + Eps)   // not exporting
                {
                    state.ImportKWh[t] += state.DischargeKWh[t];
                    state.DischargeKWh[t] = 0.0;
                    state.AtReserve[t] = true;
                }

                // ZNH covers the whole house at runtime, so a quarter the plan covers only partly
                // (or not at all) cannot be ZNH: it becomes HoldReserve and covers nothing.
                if (!state.AtReserve[t]
                    && houseDeficit > Eps
                    && gridChargeAtT <= Eps
                    && state.DischargeKWh[t] < coverCap - ReserveToleranceKWh)
                {
                    state.ImportKWh[t] += state.DischargeKWh[t];
                    state.DischargeKWh[t] = 0.0;
                    state.AtReserve[t] = true;
                }

                // Same efficiencies the allocation used, read at the power this quarter ended up
                // with — otherwise the SOC path drifts away from the objective it was chosen on.
                soc = Clamp(
                    soc + state.ChargeKWh[t] * ctx.ChEffFor(state.ChargeKWh[t])
                        - state.DischargeKWh[t] / ctx.DisEffFor(state.DischargeKWh[t]),
                    0.0, ctx.Capacity);

                double gridChargeKWh = Math.Max(0.0, state.ChargeKWh[t] - state.SolarChargeKWh[t]);

                // Battery discharge that leaves the house = export.
                double netLoadKWh = ctx.PricePoints[t].NetLoadWh / 1000.0;
                double deficit = netLoadKWh > 0.0 ? netLoadKWh : 0.0;
                double batteryExportKWh = Math.Max(0.0, state.DischargeKWh[t] - deficit);

                // Grid-fed charging is an active Charge. Battery energy leaving the house is an
                // active Discharge. Storing solar or covering the house is ZeroNetHome — the
                // battery regulates itself there, no open-loop setpoint needed.
                ActionMode mode =
                    gridChargeKWh > Eps ? ActionMode.Charge :
                    batteryExportKWh > Eps ? ActionMode.Discharge :
                    // Battery idle while a solar surplus is exported: report Disabled, not
                    // ZeroNetHome, so the plan reflects "export the PV". The runtime honours this
                    // as Modes.Disabled instead of forcing the surplus back into storage.
                    (state.ExportKWh[t] > Eps && state.ChargeKWh[t] <= Eps && state.DischargeKWh[t] <= Eps)
                        ? ActionMode.Disabled :
                    // Reserve reached: store live surplus only, never discharge.
                    (state.AtReserve[t] && state.DischargeKWh[t] <= Eps)
                        ? ActionMode.HoldReserve :
                    // House cover moved to an earlier sale (Candidate F): idle, the house imports.
                    (state.Held[t] && state.ChargeKWh[t] <= Eps && state.DischargeKWh[t] <= Eps)
                        ? ActionMode.Disabled :
                    ActionMode.ZeroNetHome;

                double totalImport = state.ImportKWh[t] + gridChargeKWh;

                // Solar export and battery export can be priced differently (bonus, storage refund).
                objective += state.ExportKWh[t] * ctx.PricePoints[t].SellEurPerKWh
                           + batteryExportKWh * ctx.PricePoints[t].BatterySell()
                           - totalImport * ctx.PricePoints[t].BuyEurPerKWh
                           - state.DischargeKWh[t] * ctx.CycleCost;

                gridChargeAll[t] = gridChargeKWh;
                houseCoverAll[t] = state.DischargeKWh[t] - batteryExportKWh;
                batteryExportAll[t] = batteryExportKWh;

                // What to ASK the batteries for. The allocation above is what the taper lets
                // through, and that is the right number for the SOC path — but not for the
                // setpoint: the batteries throttle themselves, so a request below their limit
                // only guarantees we stay under it. Where the taper was the binding cap, ask for
                // the untapered limit; where the allocation stopped on its own (nothing
                // profitable left to place), the allocation IS the request.
                double capKWh = ctx.TaperedChargeKWh(t, socStart);
                double nameplateKWh = Math.Max(0.0, ctx.Spec.MaxChargeKW) * ctx.Dt;
                double requestedChargeKWh = state.ChargeKWh[t] > Eps && state.ChargeKWh[t] >= capKWh - Eps
                    ? Math.Max(state.ChargeKWh[t], nameplateKWh)
                    : state.ChargeKWh[t];

                // Same on the way out. Sending the capped number was worse than merely modest:
                // the measured capability was reconstructed as plan / ratio, so every ratio
                // reproduced itself and the discharge throttle could never recover.
                double disCapKWh = ctx.CappedDischargeKWh(t, socStart);
                double disNameplateKWh = Math.Max(0.0, ctx.Spec.MaxDischargeKW) * ctx.Dt;
                double requestedDischargeKWh = state.DischargeKWh[t] > Eps && state.DischargeKWh[t] >= disCapKWh - Eps
                    ? Math.Max(state.DischargeKWh[t], disNameplateKWh)
                    : state.DischargeKWh[t];

                plan.Add(new PlanStep(
                    ctx.PricePoints[t].Start,
                    mode,
                    ChargeKW: state.ChargeKWh[t] / ctx.Dt,
                    DischargeKW: state.DischargeKWh[t] / ctx.Dt,
                    SocStartKWh: socStart,
                    SocEndKWh: soc,
                    RequestedChargeKW: requestedChargeKWh / ctx.Dt,
                    RequestedDischargeKW: requestedDischargeKWh / ctx.Dt,
                    ReserveFloorKWh: ctx.ReserveFloor[t]));
            }

            // Energy left in the battery is worth what buying it again would cost. Without this
            // the objective would score every carry-forward block as a pure loss and report a
            // plan as worse than the one it beats. Only when carry-forward is on, so the reported
            // objective is unchanged for callers that do not use it.
            if (ctx.Opt.AllowCarryForward && ctx.Opt.ReservationPriceEurPerKWh > 0.0)
                objective += soc / ctx.Efficiency.ChargeAt(Math.Max(0.1, ctx.Spec.MaxChargeKW))
                           * ctx.Opt.ReservationPriceEurPerKWh;

            objective += StorageRefund(ctx, gridChargeAll, houseCoverAll, batteryExportAll, discounted: false);

            return new PlanResult(true, objective, plan);
        }

        private static double Clamp(double v, double min, double max)
            => v < min ? min : (v > max ? max : v);
    }
}
