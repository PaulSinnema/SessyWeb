using Microsoft.AspNetCore.Components;
using SessyController.Services;

namespace SessyWeb.Components
{
    /// <summary>
    /// Next year's electricity bill: last 12 months as measured, plus the difference between the planner's
    /// replays of that year at next year's tariffs and at its own (from the background service).
    /// </summary>
    public partial class FinancialForecastComponent : BaseComponent, IDisposable
    {
        [Inject]
        private FinancialForecastService? FinancialForecastService { get; set; }

        [Inject]
        private FinancialForecastSimulationService? SimulationService { get; set; }

        /// <summary>Difference is next-year replay minus own-tariff replay; the forecast is the measured year plus that.</summary>
        private sealed record Line(string Label, double LastYear, double? Difference, bool IsEuro, bool Bold = false)
        {
            public double? Forecast => LastYear + Difference;
        }

        private FinancialForecast? _lastYear;
        private FinancialForecast? _nextYear; // only for the tariff year and netting in the intro
        private FinancialForecastSimulation? _replay;
        private int? _replayProgress;
        private int _replayTotal;
        private bool _replayPending;
        private List<Line> _lines = new();
        private readonly CancellationTokenSource _cts = new();

        protected override async Task OnInitializedAsync()
        {
            await LoadAsync();
            _ = PollAsync(_cts.Token);
        }

        /// <summary>While a replay runs or is due: refresh the progress header, reload once a new result is stored.</summary>
        private async Task PollAsync(CancellationToken ct)
        {
            if (SimulationService == null) return;

            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
            try
            {
                while (await timer.WaitForNextTickAsync(ct))
                {
                    if (!_replayProgress.HasValue && !_replayPending && _replay != null) continue; // idle: nothing to show

                    if (!ReferenceEquals(SimulationService.Result, _replay))
                    {
                        await InvokeAsync(LoadAsync);
                        continue;
                    }

                    var progress = SimulationService.ProgressDays;
                    var pending = SimulationService.RecalculationPending;
                    if (progress == _replayProgress && pending == _replayPending) continue;

                    _replayProgress = progress;
                    _replayTotal = SimulationService.ProgressTotalDays;
                    _replayPending = pending;
                    await InvokeAsync(StateHasChanged);
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { } // circuit gone
        }

        public void Dispose()
        {
            _cts.Cancel();
            _cts.Dispose();
        }

        private async Task LoadAsync()
        {
            if (FinancialForecastService == null) return;

            await WhileLoadingAsync(async () =>
            {
                // Off the circuit thread: a year of meter readings.
                var forecast = await Task.Run(() => FinancialForecastService.GetForecastAsync()).ConfigureAwait(true);

                _lastYear = forecast?.LastYear;
                _nextYear = forecast?.NextYear;
                _replay = SimulationService?.Result;
                _replayProgress = SimulationService?.ProgressDays;
                _replayTotal = SimulationService?.ProgressTotalDays ?? 0;
                _replayPending = SimulationService?.RecalculationPending ?? false;
                _lines = _lastYear == null ? new() : BuildLines(_lastYear, _replay);
            });
        }

        private List<Line> BuildLines(FinancialForecast last, FinancialForecastSimulation? run)
        {
            // Per line: next-year replay minus own-tariff replay; null while no run is stored.
            double? D(Func<FinancialForecast, double> value) => run == null ? null : value(run.Forecast) - value(run.Baseline);

            return
            [
                new(T("Grid import (kWh)"), last.ImportKWh, D(f => f.ImportKWh), false),
                new(T("Grid export (kWh)"), last.ExportKWh, D(f => f.ExportKWh), false),
                new(T("Net (kWh)"), last.NetKWh, D(f => f.NetKWh), false),
                new(T("Electricity bought"), last.ImportCostEur, D(f => f.ImportCostEur), true),
                new(T("Feed-in revenue"), -last.ExportRevenueEur, D(f => -f.ExportRevenueEur), true),
                new(T("Energy tax"), last.EnergyTaxEur, D(f => f.EnergyTaxEur), true),
                new(T("Energy tax refund on battery trading"), -last.StorageTaxRefundEur, D(f => -f.StorageTaxRefundEur), true),
                new(T("Grid operator and transport"), last.FixedCostsEur, D(f => f.FixedCostsEur), true),
                new(T("Energy tax reduction"), -last.TaxReductionEur, D(f => -f.TaxReductionEur), true),
                new(T("Total per year"), last.TotalEur, D(f => f.TotalEur), true, Bold: true),
                new(T("Per month"), last.TotalEur / 12.0, D(f => f.TotalEur / 12.0), true)
            ];
        }

        private string Format(double? value, bool isEuro)
        {
            if (!value.HasValue) return "–";
            if (Math.Abs(value.Value) < 0.005) value = 0.0; // no "-0,00"
            return isEuro ? value.Value.ToString("C", GetFormatProvider()) : value.Value.ToString("N0", GetFormatProvider());
        }

        private string FormatDifference(Line line)
            => (line.Difference > 0 ? "+" : "") + Format(line.Difference, line.IsEuro); // "–" while no replay

        private const string IntroText =
            "All amounts incl. VAT, at the market prices of the last 12 full months and the tariffs from the Taxes page. " +
            "<b>Last 12 months</b>: measured grid import and export at the tariffs that applied. " +
            "<b>Forecast {0}</b>: the planner replays that year twice, day by day from the measured house load and solar: once at the tariffs that applied " +
            "and once at the tariffs valid on 1 January {0} (netting {1}). Only the difference between the two (the last column) is added to the measured year, " +
            "so the planner knowing load and solar in advance does not flatter the forecast. " +
            "It runs once a week in the background (a few minutes), and a few minutes after you change the taxes or supplier settings.";

        // Headers built here, not from the stored English labels, so they follow the language.
        private string LastYearHeader => T("Last 12 months ({0:MM-yyyy} – {1:MM-yyyy})", _lastYear!.From, _lastYear.To.AddDays(-1));

        private string ForecastHeader => _replayProgress.HasValue
            ? T("Forecast: calculating ({0}/{1} days)", _replayProgress, _replayTotal)
            : _replay == null ? T("Forecast: pending")
            : $"{T("Forecast {0}", _replay.Forecast.From.Year)} ({_replay.CalculatedAt.ToString("dd-MM HH:mm", GetFormatProvider())})"
              + (_replayPending ? $" – {T("waiting to recalculate after a tariff change")}" : "");
    }
}
