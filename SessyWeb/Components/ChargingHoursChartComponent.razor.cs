using Microsoft.AspNetCore.Components;
using Radzen.Blazor;
using SessyCommon.Extensions;
using SessyController.Services;
using SessyController.Services.Items;
using SessyData.Model;
using SessyData.Services;
using SessyWeb.Helpers;
using SessyWeb.Pages;

namespace SessyWeb.Components
{
    public partial class ChargingHoursChartComponent : BaseComponent
    {
        [Inject]
        private TaxesDataService? _taxesDataService { get; set; }

        [Inject]
        private ChargedScheduleService? _chargedScheduleService { get; set; }

        /// <summary>When Charged's schedule was last read from the batteries; null while none arrived.</summary>
        public DateTime? ChargedScheduleFetchedAt => _chargedScheduleService?.LastFetched;

        [Parameter]
        public List<QuarterlyInfoView> QuarterlyInfos { get; set; } = new();

        [Parameter]
        public bool ShowAll { get; set; }

        // Annotation data point — only set when the exact current quarter exists in the series.
        // Must be a reference to an item from QuarterlyInfos so Radzen can position it correctly.
        public QuarterlyInfoView? NowQuarter { get; private set; }

        [Parameter]
        public string? GraphStyle { get; set; }

        public RadzenChart? QuarterlyHourChart { get; set; }

        public bool ShowSellingPriceLabels { get; set; }

        /// <summary>
        /// The subset of QuarterlyInfos that carries a real power reading — a hardware value for
        /// the executing quarter, a stored measurement for past ones. The actual-power series
        /// binds to this so it simply ends at "now" instead of tracing the plan a second time.
        ///
        /// A filtered list rather than null/NaN values on the full set: Radzen resolves
        /// ValueProperty through a non-nullable getter in CartesianSeries.DataAt/TooltipY, which
        /// the crosshair calls for the nearest point by X regardless of whether that point is
        /// drawn — a null there throws while merely moving the mouse.
        /// </summary>
        public List<QuarterlyInfoView> ActualPowerPoints { get; private set; } = new();

        /// <summary>
        /// True when the batteries returned a schedule of their own for this window. They keep
        /// planning whoever is executing, so this is normally true in both directions; it stays
        /// false while the schedule could not be read.
        /// </summary>
        public bool HasChargedSchedule { get; private set; }

        /// <summary>
        /// Whether the plan of whoever is NOT executing is drawn as well. Off by default: the
        /// comparison is something you ask for, and six extra series make the chart hard to read
        /// the rest of the time. The toggle always adds the other party — Charged's schedule while
        /// SessyWeb drives, our plan while Charged drives.
        /// </summary>
        public bool ShowOther { get; private set; }

        /// <summary>Whose plan the toggle adds, so the label can say what it actually does.</summary>
        public string OtherName => ChargedInControl ? "SessyWeb" : "Charged";

        public void ToggleOther(bool value)
        {
            if (ShowOther == value) return;

            ShowOther = value;

            // ShouldRender gates on _dirty, so without this the checkbox does nothing visible.
            MarkDirty();
        }

        /// <summary>
        /// Whoever executes gets the filled areas. Under Charged with no schedule read from the
        /// batteries there is nothing to fill, so our own plan keeps them rather than leaving the
        /// chart empty.
        /// </summary>
        public bool ChargedHasTheAreas => ChargedInControl && HasChargedSchedule;

        /// <summary>True while our plan is the one drawn as filled areas.</summary>
        public bool WeHaveTheAreas => !ChargedHasTheAreas;

        /// <summary>Charged's schedule as the road not taken — a dashed shadow, only when asked for.</summary>
        public bool ShowChargedShadow => ShowOther && !ChargedHasTheAreas && HasChargedSchedule;

        /// <summary>The mirror image: our plan as the shadow while Charged is executing.</summary>
        public bool ShowOurShadow => ShowOther && ChargedHasTheAreas;

        /// <summary>Long series name → short legend name; the long one becomes the legend hint.</summary>
        private static readonly Dictionary<string, string> LegendNames = new()
        {
            ["Buying price (€/kWh)"] = "Buy €/kWh",
            ["Selling price (€/kWh)"] = "Sell €/kWh",
            ["Cost basis delivered (€/kWh)"] = "Cost basis €/kWh",
            ["Revenue (€/quarter)"] = "Revenue €",
            ["Zero Net Home"] = "ZNH",
            ["Hold reserve"] = "Reserve",
            ["Throttle loss charge (kW)"] = "Throttle charge kW",
            ["Throttle loss discharge (kW)"] = "Throttle disch. kW",
            ["Planned charge (kW)"] = "Charge kW",
            ["Planned discharge (kW)"] = "Discharge kW",
            ["⟨Charged⟩ charge (kW)"] = "Charged charge kW",
            ["⟨Charged⟩ discharge (kW)"] = "Charged disch. kW",
            ["⟨SessyWeb⟩ charge (kW)"] = "SessyWeb charge kW",
            ["⟨SessyWeb⟩ discharge (kW)"] = "SessyWeb disch. kW",
            ["Charge power actual (kW)"] = "Actual charge kW",
            ["Discharge power actual (kW)"] = "Actual disch. kW",
            ["Smoothed buying price (€/kWh)"] = "Buy avg €/kWh",
            ["Smoothed selling price (€/kWh)"] = "Sell avg €/kWh",
            ["⟨SessyWeb⟩ charge remaining (kWh)"] = "SoC kWh",
            ["⟨Charged⟩ charge remaining (kWh)"] = "Charged SoC kWh",
            ["Solar power (kWh/quarter)"] = "Solar kWh",
            ["Charge needed (kWh)"] = "Needed kWh",
            ["Est. consumption (W)"] = "Use W",
            ["Delta lowest price (€/kWh)"] = "Δ lowest €/kWh"
        };

        /// <summary>Short legend name for a series, in the page language.</summary>
        private string L(string longName) => T(LegendNames[longName]);

        /// <summary>Short → long names for the legend hints (read by the script in _Layout).</summary>
        private string LegendHintsJson => System.Text.Json.JsonSerializer.Serialize(
            LegendNames.GroupBy(n => T(n.Value)).ToDictionary(g => g.Key, g => T(g.First().Key)));

        public double ChartMin => -ChartMinMax;
        public double ChartMax => ChartMinMax;

        private bool IsExpected(List<QuarterlyInfoView> quarterlyInfos)
        {
            return quarterlyInfos != null && quarterlyInfos.Any(q => q.IsPriceExpected);
        }

        public double ChartMinMax
        {
            get
            {
                if (QuarterlyInfos == null || QuarterlyInfos.Count == 0)
                    return 1.0;

                var max = QuarterlyInfos.Max(qi => qi.Price);
                var min = QuarterlyInfos.Min(qi => qi.Price);

                return Math.Round(Math.Max(max, Math.Abs(min)) + 0.20, 1);
            }
        }

        // ── Render gating ─────────────────────────────────────────────────────
        // This chart draws roughly 17 series over up to 288 quarters, so a redraw is thousands of
        // SVG nodes to diff and ship over SignalR. The page above it re-renders on a timer, which
        // used to drag the whole chart along every few seconds, on every open tab.

        private List<QuarterlyInfoView>? _renderedSeries;
        private string? _renderedGraphStyle;
        private bool _renderedShowAll;
        private DateTime _renderedQuarter;
        private bool _renderedChargedInControl;
        private DateTime? _renderedScheduleFetchedAt;
        private bool _dirty = true;

        /// <summary>Marks the chart as needing a redraw.</summary>
        private void MarkDirty() => _dirty = true;

        [Inject] private ILogger<ChargingHoursChartComponent>? _logger { get; set; }

        private RenderTimer? _renderTimerInstance;

        private RenderTimer _renderTimer =>
            _renderTimerInstance ??= new RenderTimer(
                nameof(ChargingHoursChartComponent), message => _logger?.LogInformation(message));

        protected override bool ShouldRender()
        {
            if (!_dirty) return false;

            _dirty = false;
            _renderTimer.Started();
            return true;
        }

        protected override void OnAfterRender(bool firstRender) => _renderTimer.Finished();

        protected override async Task OnParametersSetAsync()
        {
            var now = _timeZoneService!.Now;
            var nowQuarter = now.DateFloorQuarter();

            bool changed = !ReferenceEquals(_renderedSeries, QuarterlyInfos)
                        || _renderedGraphStyle != GraphStyle
                        || _renderedShowAll != ShowAll
                        || _renderedQuarter != nowQuarter
                        || _renderedChargedInControl != ChargedInControl
                        || _renderedScheduleFetchedAt != ChargedScheduleFetchedAt;

            if (!changed) return;

            _renderedSeries = QuarterlyInfos;
            _renderedGraphStyle = GraphStyle;
            _renderedShowAll = ShowAll;
            _renderedQuarter = nowQuarter;
            _renderedChargedInControl = ChargedInControl;
            _renderedScheduleFetchedAt = ChargedScheduleFetchedAt;
            MarkDirty();

            ActualPowerPoints = QuarterlyInfos.Where(q => q.HasActualPower).ToList();

            // Computed here rather than in the markup: the series binds it on every render, and a
            // scan per render is exactly what the render gating in this component exists to avoid.
            HasChargedSchedule = QuarterlyInfos.Any(q => q.HasChargedPlan);

            // Taxes only change per day; asking the database on every parameter set meant a query
            // per page render.
            if (_taxesForDate != now.Date)
            {
                var taxes = await _taxesDataService!.GetTaxesForDate(now).ConfigureAwait(false);
                if (taxes != null)
                    ShowSellingPriceLabels = !taxes.Netting;

                _taxesForDate = now.Date;
            }

            // The current quarter carries the vertical "now" line.
            NowQuarter = QuarterlyInfos.FirstOrDefault(q => q.Time == nowQuarter);
        }

        private DateTime _taxesForDate = DateTime.MinValue;
    }
}