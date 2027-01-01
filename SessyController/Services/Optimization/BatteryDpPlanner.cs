using SessyController.Services.Items;

namespace SessyController.Services.Optimization
{
    /// <summary>
    /// Dynamic-programming battery planner over (quarter, SOC-level). Runs as a shadow alongside
    /// BatteryGreedyPlanner, and with greedyRules = true as one of the greedy planner's own
    /// candidates: its schedule replaces the greedy one when it scores better on the greedy's terms.
    ///
    /// It shares the greedy planner's constraints and objective definition so the comparison is
    /// fair: the same power-dependent efficiency curve, charge taper, charge floor, discharge
    /// capability, per-quarter SOC bounds, ReserveOnly rules, cycle cost and carry-forward terminal
    /// value. It maximizes the SAME objective the greedy reports (undiscounted prices + carry-forward),
    /// so a positive objective delta is real headroom, not a modelling artefact.
    ///
    /// Actions per quarter: idle, or one charge/discharge of an AC-side energy block up to the
    /// quarter's tapered/capped limit — the same 0.20 kWh granularity the greedy allocates in.
    /// The cost-to-go V is stored on an 81-point SOC grid but LINEARLY INTERPOLATED at the continuous
    /// resulting SOC, and the forward pass re-optimises each action from the actual continuous SOC
    /// using that interpolated V (a rollout, not a snapped-node policy table). Both remove the
    /// grid-snapping loss that previously made the shadow score below greedy, so the reported DP
    /// objective is a true upper bound on the greedy objective under equal/looser constraints.
    ///
    /// With a storage tax refund on offer the state gets a second axis: the grid-charged share of the
    /// store. Only that part earns the refund on export, and the house draws on it first.
    /// </summary>
    public static class BatteryDpPlanner
    {
        private const int Levels = 81;        // SOC grid resolution
        private const int ShareLevels = 6;    // grid-charged share of the store, only with a refund
        private const double BlockKWh = BatteryModel.BlockKWh;
        private const double Eps = 1e-6;
        private const double NegInf = -1e18;

        public static PlanResult? Solve(
            IReadOnlyList<PricePoint> pricePoints,
            BatterySpec spec,
            SessyOptions opt,
            IReadOnlyList<SocBound> socBounds,
            bool greedyRules = false)
        {
            if (pricePoints == null || pricePoints.Count == 0) return null;

            var model = new BatteryModel(pricePoints, spec, opt, socBounds);
            int n = model.N;
            double dt = model.Dt;
            double capacity = model.Capacity;
            if (capacity <= Eps) return new PlanResult(true, 0.0, EmptyPlan(pricePoints));

            // Charge power never rises with the SOC. Without this envelope the DP bought at full
            // price to climb into an SOC bin without measurements (falls back to nameplate) and
            // then charged faster than the measured bin below allows.
            var chargeEnvelope = new double[n][];
            double taperedChargeKWh(int t, double soc)
            {
                double raw = model.TaperedChargeKWh(t, soc);
                var env = chargeEnvelope[t];
                if (env == null) return raw;
                int idx = (int)Math.Floor(Stats.Clamp(soc, 0.0, capacity) / capacity * (Levels - 1));
                return Math.Min(raw, env[Math.Max(0, Math.Min(Levels - 1, idx))]);
            }

            double socOf(int idx) => idx / (double)(Levels - 1) * capacity;

            for (int t = 0; t < n; t++)
            {
                var env = new double[Levels];
                double running = double.MaxValue;
                for (int s = 0; s < Levels; s++)
                {
                    running = Math.Min(running, model.TaperedChargeKWh(t, socOf(s)));
                    env[s] = running;
                }
                chargeEnvelope[t] = env;
            }

            // greedyRules: decide on the same terms as BatteryGreedyPlanner, so its plan can be
            // compared with (and replace) the greedy one — the future-value discount, the
            // baseline's store-vs-export choice and the stock floor (wear of the replacement cycle).
            var discount = greedyRules ? model.DiscountAt : Enumerable.Repeat(1.0, n + 1).ToArray();

            var mustStore = new bool[n];
            if (greedyRules)
            {
                double bestFuture = 0.0;
                for (int t = n - 1; t >= 0; t--)
                {
                    double surplusT = Math.Max(0.0, -pricePoints[t].NetLoadWh / 1000.0);
                    bool exports = pricePoints[t].SellEurPerKWh > model.ReplacementRoundTrip * (bestFuture - model.CycleCost) + BatteryModel.ExportDecisionMarginEurPerKWh;
                    mustStore[t] = surplusT > Eps && !exports;
                    bestFuture = Math.Max(bestFuture, Math.Max(pricePoints[t].BuyEurPerKWh, pricePoints[t].BatterySell()));
                }
            }

            bool refundOnOffer = false;
            for (int t = 0; t < n && !refundOnOffer; t++)
                refundOnOffer = pricePoints[t].StorageTaxRefundEurPerKWh > 0.0;
            int shares = refundOnOffer ? ShareLevels : 1;

            // Linear interpolation of the cost-to-go on the SOC grid (and on the grid-charged share). Interpolating (instead of
            // snapping to the nearest node) is what keeps the reported objective a true upper bound
            // on greedy: no achievable value is rounded away between grid points.
            double Vinterp(double[] Vt, double soc, double gridStock)
            {
                double x = Stats.Clamp(soc, 0.0, capacity) / capacity * (Levels - 1);
                int lo = (int)Math.Floor(x);
                if (lo > Levels - 2) lo = Levels - 2;
                double frac = x - lo;

                double y = shares > 1 && soc > Eps ? Stats.Clamp(gridStock / soc, 0.0, 1.0) * (shares - 1) : 0.0;
                int g = Math.Min((int)Math.Floor(y), Math.Max(0, shares - 2));

                double at(int share) => Vt[lo * shares + share] * (1.0 - frac) + Vt[(lo + 1) * shares + share] * frac;

                double low = at(g);
                return y > g ? low * (1.0 - (y - g)) + at(g + 1) * (y - g) : low;
            }

            // Reward, resulting SOC and resulting grid-charged stock for an action at (t, soc).
            // chargeAc>0 charges, disAc>0 discharges.
            (double reward, double socNext, double gridNext, bool ok) Step(int t, double soc, double gridStock, double chargeAc, double disAc)
            {
                var p = pricePoints[t];
                double netLoad = p.NetLoadWh / 1000.0;
                bool charging = chargeAc > Eps, discharging = !charging && disAc > Eps;
                var flow = EnergyCalculator.FromPlan(charging ? chargeAc : 0.0, discharging ? disAc : 0.0, netLoad);
                double socNext = soc, gridNext = gridStock, chEff = 1.0, disEff = 1.0;

                if (charging)
                {
                    if (chargeAc > taperedChargeKWh(t, soc) + Eps) return (0, 0, 0, false);
                    chEff = model.ChEffFor(chargeAc);
                    socNext = soc + chargeAc * chEff;
                    if (socNext > model.MaxSoc[t] + Eps) return (0, 0, 0, false);
                    if (p.ReserveOnly && flow.GridChargeKWh > Eps) return (0, 0, 0, false); // no grid charge on predicted quarters
                }
                else if (discharging)
                {
                    if (disAc > model.CappedDischargeKWh(t, soc) + Eps) return (0, 0, 0, false);
                    disEff = model.DisEffFor(disAc);
                    socNext = soc - disAc / disEff;
                    if (socNext < model.MinSoc[t] - Eps) return (0, 0, 0, false);
                    if (flow.BatteryExportKWh > Eps && (!opt.AllowExport || p.ReserveOnly)) return (0, 0, 0, false);
                }

                double refund = shares > 1
                    ? EnergyCalculator.Refundable(ref gridNext, flow, chEff, disEff) * p.StorageTaxRefundEurPerKWh
                    : 0.0;
                double reward = refund - EnergyCalculator.Cost(flow, p.BuyEurPerKWh, p.SellEurPerKWh, p.BatterySell())
                              - (discharging ? disAc * model.CycleCost : 0.0);
                return (reward, Stats.Clamp(socNext, 0.0, capacity), gridNext, true);
            }

            // Candidate AC action magnitudes (0, then blocks up to the per-quarter cap).
            double capMax = Math.Max(model.MaxChargeKWh.Max(), model.MaxDischargeKWh.Max());
            int steps = Math.Max(1, (int)Math.Ceiling(capMax / BlockKWh));

            // Best action from a continuous SOC given the next-step cost-to-go. Used for BOTH the
            // backward value iteration (over grid nodes) and the forward rollout (over the actual
            // continuous SOC), so the plan the shadow reports is scored on exactly the value it was
            // chosen on.
            (double c, double d, double reward, double socNext, double gridNext, double value) BestAction(int t, double soc, double gridStock, double[] Vnext)
            {
                double bestV = NegInf, bc = 0, bd = 0, br = 0, bs = soc, bg = gridStock;

                double w = discount[t];

                // Exact Zero Net Home magnitudes: all surplus stored (as far as it fits), whole
                // house covered. Blocks alone cannot hit them.
                double netLoadT = pricePoints[t].NetLoadWh / 1000.0;
                double capC = taperedChargeKWh(t, soc);
                double capD0 = model.CappedDischargeKWh(t, soc);
                double storeAll = Math.Min(Math.Max(0.0, -netLoadT), capC);
                if (storeAll > Eps)
                    storeAll = Math.Min(storeAll, Math.Max(0.0, model.MaxSoc[t] - soc) / model.ChEffFor(storeAll));
                bool forceStore = mustStore[t] && storeAll > Eps;

                if (!forceStore)
                {
                    var e0 = Step(t, soc, gridStock, 0, 0);
                    if (e0.ok)
                    {
                        double v = e0.reward * w + Vinterp(Vnext, e0.socNext, e0.gridNext);
                        if (v > bestV) { bestV = v; bc = 0; bd = 0; br = e0.reward; bs = e0.socNext; bg = e0.gridNext; }
                    }
                }

                foreach (var (ec, ed) in new[] { (storeAll, 0.0), (0.0, Math.Min(Math.Max(0.0, netLoadT), capD0)) })
                {
                    if (ec <= Eps && ed <= Eps) continue;
                    var e = Step(t, soc, gridStock, ec, ed);
                    if (!e.ok) continue;
                    double v = e.reward * w + Vinterp(Vnext, e.socNext, e.gridNext);
                    if (v > bestV) { bestV = v; bc = ec; bd = ed; br = e.reward; bs = e.socNext; bg = e.gridNext; }
                }

                for (int k = 1; k <= steps; k++)
                {
                    double c = Math.Min(k * BlockKWh, capC);
                    if (c <= Eps) break;
                    if (forceStore && c < storeAll - Eps) continue;
                    var e = Step(t, soc, gridStock, c, 0);
                    if (e.ok)
                    {
                        double v = e.reward * w + Vinterp(Vnext, e.socNext, e.gridNext);
                        if (v > bestV) { bestV = v; bc = c; bd = 0; br = e.reward; bs = e.socNext; bg = e.gridNext; }
                    }
                    if (c >= capC - Eps) break;
                }

                double capD = model.CappedDischargeKWh(t, soc);
                for (int k = 1; k <= steps; k++)
                {
                    double d = Math.Min(k * BlockKWh, capD);
                    if (d <= Eps) break;
                    var e = Step(t, soc, gridStock, 0, d);
                    if (e.ok)
                    {
                        double v = e.reward * w + Vinterp(Vnext, e.socNext, e.gridNext);
                        if (v > bestV) { bestV = v; bc = 0; bd = d; br = e.reward; bs = e.socNext; bg = e.gridNext; }
                    }
                    if (d >= capD - Eps) break;
                }

                if (bestV <= NegInf / 2) // nothing feasible (should not happen: idle is always feasible)
                    return (0, 0, 0, soc, gridStock, Vinterp(Vnext, soc, gridStock));
                return (bc, bd, br, bs, bg, bestV);
            }

            // ── Backward value iteration ─────────────────────────────────────
            var V = new double[n + 1][];
            V[n] = new double[Levels * shares];
            for (int s = 0; s < Levels; s++)
                for (int g = 0; g < shares; g++)
                    V[n][s * shares + g] = Math.Max(model.CarryValue(socOf(s)) * discount[n], greedyRules ? model.WearValue(socOf(s)) : 0.0);

            for (int t = n - 1; t >= 0; t--)
            {
                V[t] = new double[Levels * shares];
                for (int s = 0; s < Levels; s++)
                    for (int g = 0; g < shares; g++)
                        V[t][s * shares + g] = BestAction(t, socOf(s), socOf(s) * g / Math.Max(1, shares - 1), V[t + 1]).value;
            }

            // ── Forward rollout on the continuous SOC ────────────────────────
            var plan = new List<PlanStep>(n);
            double objective = 0.0;
            double socCur = Stats.Clamp(spec.InitialSocKWh, 0.0, capacity);
            double gridCur = socCur * Stats.Clamp(opt.StockGridShare, 0.0, 1.0);
            for (int t = 0; t < n; t++)
            {
                var a = BestAction(t, socCur, gridCur, V[t + 1]);
                double c = a.c, d = a.d;
                double socStart = socCur;
                double socEnd = a.socNext;
                objective += a.reward;

                var flow = EnergyCalculator.FromPlan(c, d, pricePoints[t].NetLoadWh / 1000.0);
                ActionMode mode = flow.GridChargeKWh > Eps ? ActionMode.Charge
                                : flow.BatteryExportKWh > Eps ? ActionMode.Discharge
                                : ActionMode.ZeroNetHome;

                plan.Add(new PlanStep(pricePoints[t].Start, mode,
                    ChargeKW: c / dt, DischargeKW: d / dt,
                    SocStartKWh: socStart, SocEndKWh: socEnd,
                    RequestedChargeKW: c / dt, RequestedDischargeKW: d / dt));
                socCur = socEnd;
                gridCur = a.gridNext;
            }
            objective += model.CarryValue(socCur);

            return new PlanResult(true, objective, plan);
        }

        private static List<PlanStep> EmptyPlan(IReadOnlyList<PricePoint> pts)
        {
            var l = new List<PlanStep>(pts.Count);
            foreach (var p in pts)
                l.Add(new PlanStep(p.Start, ActionMode.ZeroNetHome, 0, 0, 0, 0, 0, 0));
            return l;
        }
    }
}
