using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Radzen;
using Radzen.Blazor;
using SessyCommon.Extensions;
using SessyCommon.Services;
using SessyController.Services;
using SessyController.Services.Statistics;
using SessyData.Model;
using SessyData.Services;
using System.Linq.Dynamic.Core;
using NotificationService = SessyController.Services.NotificationService;
using NotificationSeverity = SessyData.Model.NotificationSeverity;
using SessyWeb.Helpers;

namespace SessyWeb.Pages
{
    public partial class SettingsPage : PageBase
    {
        // ── Services ──────────────────────────────────────────────────────────

        [Inject] private InvestmentGroupDataService? _groupService { get; set; }
        [Inject] private InvestmentDataService? _investmentService { get; set; }
        [Inject] private TaxesDataService? _taxesService { get; set; }
        [Inject] private EnergySupplierDataService? _energySupplierService { get; set; }
        [Inject] private SupplierTermsDataService? _supplierTermsService { get; set; }
        [Inject] private SupplierContractDataService? _supplierContractService { get; set; }
        [Inject] private FinancialForecastSimulationService? _forecastSimulation { get; set; }
        [Inject] private SessyWebControlDataService? _controlService { get; set; }
        [Inject] private ConfigurationCheckService? _checkService { get; set; }
        [Inject] private NotificationService? _notificationService { get; set; }

        // ── Tips & Checks ─────────────────────────────────────────────────────

        private List<ConfigurationCheck>? _checks;
        private bool _checksInitialised;

        private string CheckColor(CheckSeverity severity) => severity switch
        {
            CheckSeverity.Error => "var(--rz-danger)",
            CheckSeverity.Warning => "var(--rz-warning)",
            CheckSeverity.Info => "var(--rz-success)",
            _ => "var(--rz-base-600)"
        };

        // ── Tab indicator ─────────────────────────────────────────────────────
        //
        // The same notification dot as on the Settings menu item, on the tab icon, so a problem is
        // visible without opening the tab. Driven by the list this page has already loaded, so it
        // costs nothing extra. RadzenTabsItem splats unmatched attributes onto the header button,
        // which is why this needs no Template and the tab body is left alone.

        private int CheckErrors => _checks?.Count(c => c.Severity == CheckSeverity.Error) ?? 0;
        private int CheckWarnings => _checks?.Count(c => c.Severity == CheckSeverity.Warning) ?? 0;

        /// <summary>Drives the dot; only "error" and "warning" draw anything. See site.css.</summary>
        private string ChecksTabBadge =>
            CheckErrors > 0 ? "error" : CheckWarnings > 0 ? "warning" : "none";

        // ── Notifications ─────────────────────────────────────────────────────

        private List<Notification>? _notifications;
        private bool _notificationsInitialised;

        // Client-side filters over the loaded list — no extra queries.
        private NotificationSeverity? _notifSeverityFilter;
        private string? _notifCategoryFilter;

        private IEnumerable<string> NotificationCategories =>
            _notifications?.Select(n => n.Category)
                           .Where(c => !string.IsNullOrEmpty(c))
                           .Distinct()
                           .OrderBy(c => c) ?? Enumerable.Empty<string>();

        private List<Notification> FilteredNotifications =>
            (_notifications ?? new List<Notification>())
                .Where(n => _notifSeverityFilter == null || n.Severity == _notifSeverityFilter)
                .Where(n => string.IsNullOrEmpty(_notifCategoryFilter) || n.Category == _notifCategoryFilter)
                .ToList();

        private int NotificationUnread => _notifications?.Count(n => !n.IsRead) ?? 0;
        private int NotificationErrors => _notifications?.Count(n => !n.IsRead && n.Severity == NotificationSeverity.Error) ?? 0;

        /// <summary>Same red/amber dot as Tips &amp; Checks; only "error"/"warning" draw anything.</summary>
        private string NotificationsTabBadge =>
            NotificationErrors > 0 ? "error" : (NotificationUnread > 0) ? "warning" : "none";

        private string NotificationColor(NotificationSeverity severity) => severity switch
        {
            NotificationSeverity.Error => "var(--rz-danger)",
            NotificationSeverity.Warning => "var(--rz-warning)",
            NotificationSeverity.Information => "var(--rz-info)",
            _ => "var(--rz-base-600)"
        };

        private string NotificationIcon(NotificationSeverity severity) => severity switch
        {
            NotificationSeverity.Error => "error",
            NotificationSeverity.Warning => "warning",
            NotificationSeverity.Information => "info",
            _ => "notifications"
        };

        private BadgeStyle NotificationBadgeStyle(NotificationSeverity severity) => severity switch
        {
            NotificationSeverity.Error => BadgeStyle.Danger,
            NotificationSeverity.Warning => BadgeStyle.Warning,
            NotificationSeverity.Information => BadgeStyle.Info,
            _ => BadgeStyle.Light
        };

        private async Task LoadNotificationsAsync()
        {
            if (_notificationService == null) return;

            _notifications = await _notificationService.GetRecentAsync();
            StateHasChanged();
        }

        private async Task DeleteNotificationAsync(int id)
        {
            if (_notificationService == null) return;

            await _notificationService.DeleteAsync(id);
            await LoadNotificationsAsync();
        }

        private async Task DeleteAllNotificationsAsync()
        {
            if (_notificationService == null) return;

            await _notificationService.DeleteAllAsync();
            await LoadNotificationsAsync();
        }

        private async Task MarkAllNotificationsReadAsync()
        {
            if (_notificationService == null) return;

            await _notificationService.MarkAllReadAsync();
            await LoadNotificationsAsync();
        }

        private async Task LoadChecks()
        {
            _checks = await _checkService!.RunAllChecksAsync();
            StateHasChanged();
        }

        private System.Threading.Timer? _checksTimer;

        // Refresh Tips & Checks in the background every 5 seconds.
        private void StartChecksRefresh()
        {
            _checksTimer ??= new System.Threading.Timer(async _ =>
            {
                try
                {
                    var fresh = await _checkService!.RunAllChecksAsync();
                    await InvokeAsync(() =>
                    {
                        _checks = fresh;
                        StateHasChanged();
                    });
                }
                catch
                {
                    // Background refresh is best-effort; ignore transient failures.
                }
            }, null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
        }

        // ── Container log ─────────────────────────────────────────────────────

        [Inject] private SessyWeb.Services.LogBufferService? _logBuffer { get; set; }

        private System.Threading.Timer? _logTimer;
        private ElementReference _logContainer;
        private string _logText = string.Empty;
        private long _lastLogVersion = -1;
        private bool _scrollLogPending;

        /// <summary>Auto-scroll the log to the newest line. On by default; the user can switch it off.</summary>
        private bool _logAutoScroll = true;

        /// <summary>Minimum level shown in the viewer. Trace = show everything.</summary>
        private Microsoft.Extensions.Logging.LogLevel _logMinLevel = Microsoft.Extensions.Logging.LogLevel.Warning;

        private static readonly Microsoft.Extensions.Logging.LogLevel[] _logLevels =
        {
            Microsoft.Extensions.Logging.LogLevel.Trace,
            Microsoft.Extensions.Logging.LogLevel.Debug,
            Microsoft.Extensions.Logging.LogLevel.Information,
            Microsoft.Extensions.Logging.LogLevel.Warning,
            Microsoft.Extensions.Logging.LogLevel.Error,
            Microsoft.Extensions.Logging.LogLevel.Critical
        };

        // Filter changed: re-render immediately (the background poll only fires on new lines).
        private void RefreshLogNow()
        {
            _logText = _logBuffer?.Snapshot(_logMinLevel) ?? string.Empty;
            _scrollLogPending = _logAutoScroll;
            StateHasChanged();
        }

        // Poll the shared buffer twice a second and re-render only when something new arrived.
        private void StartLogRefresh()
        {
            _logTimer ??= new System.Threading.Timer(async _ =>
            {
                try
                {
                    if (_logBuffer == null || _logBuffer.Version == _lastLogVersion)
                        return;

                    _lastLogVersion = _logBuffer.Version;
                    var text = _logBuffer.Snapshot(_logMinLevel);

                    await InvokeAsync(() =>
                    {
                        _logText = text;
                        _scrollLogPending = _logAutoScroll;
                        StateHasChanged();
                    });
                }
                catch
                {
                    // Best-effort background refresh.
                }
            }, null, TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(500));
        }

        private async Task CopyLog()
        {
            if (_js == null) return;

            try
            {
                await _js.InvokeVoidAsync("sessyLog.copy", _logText);
            }
            catch (Exception ex) when (ex is JSDisconnectedException or TaskCanceledException)
            {
                // Circuit gone (page navigated away/closed); nothing to copy to.
            }
        }

        private async Task ExportLog()
        {
            if (_js == null) return;

            try
            {
                await _js.InvokeVoidAsync("sessyLog.download",
                    $"sessy-log-{DateTime.Now:yyyyMMdd-HHmmss}.txt", _logText);
            }
            catch (Exception ex) when (ex is JSDisconnectedException or TaskCanceledException)
            {
                // Circuit gone (page navigated away/closed); nothing to export to.
            }
        }

        private void ClearLog()
        {
            _logBuffer?.Clear();
            _lastLogVersion = -1;   // force the next poll to push the (now empty) buffer
        }

        public override void Dispose()
        {
            _checksTimer?.Dispose();
            _savedCts?.Cancel();
            _checksTimer = null;
            _logTimer?.Dispose();
            _logTimer = null;
            base.Dispose();
        }

        private GridEditor<InvestmentGroup>? _groupEditor;
        private GridEditor<InvestmentGroup> groupEditor => _groupEditor ??= new(_groupService!, () => groupsGrid);

        private GridEditor<Investment>? _investmentEditor;
        private GridEditor<Investment> investmentEditor => _investmentEditor ??= new(_investmentService!, () => investmentsGrid,
            () => new Investment { PurchaseDate = _timeZoneService!.Now.Date, ExpectedLifetimeYears = 25 },
            RefreshSettingsAfterInvestmentChange);

        private GridEditor<EnergySupplier>? _supplierEditor;
        private GridEditor<EnergySupplier> supplierEditor => _supplierEditor ??= new(_energySupplierService!, () => suppliersGrid,
            () => new EnergySupplier { Name = T("New supplier") }, ReloadContractsAfterSupplierChange);

        private GridEditor<SupplierTerms>? _termsEditor;
        private GridEditor<SupplierTerms> termsEditor => _termsEditor ??= new(_supplierTermsService!, () => termsGrid,
            NewTerms, TariffsChanged);

        private GridEditor<SupplierContract>? _contractEditor;
        private GridEditor<SupplierContract> contractEditor => _contractEditor ??= new(_supplierContractService!, () => contractsGrid,
            () => new SupplierContract { Time = _timeZoneService!.Now.Date, EnergySupplierId = SupplierList?.FirstOrDefault()?.Id ?? 0 },
            TariffsChanged);

        private GridEditor<Taxes>? _taxEditor;
        private GridEditor<Taxes> taxEditor => _taxEditor ??= new(_taxesService!, () => taxesGrid,
            () => new Taxes { Time = _timeZoneService!.Now.Date }, TariffsChanged);

        /// <summary>Taxes, contracts or supplier terms changed: the yearly forecast replay must use them.</summary>
        private Task TariffsChanged()
        {
            _forecastSimulation?.RequestRecalculation();
            return Task.CompletedTask;
        }

        // ── Investment Groups ─────────────────────────────────────────────────

        private List<InvestmentGroup>? GroupList { get; set; } = new();
        private IEnumerable<InvestmentCategory> Categories => Enum.GetValues<InvestmentCategory>();
        RadzenDataGrid<InvestmentGroup>? groupsGrid { get; set; }
        private bool isGroupLoading { get; set; }

        async Task LoadGroupData(LoadDataArgs args)
        {
            IsBusy = true;
            try
            {
                isGroupLoading = true;
                await Task.Yield();

                GroupList = await _groupService!.GetList(async set =>
                {
                    var query = set.OrderBy(g => g.Name).AsQueryable();

                    var (page, total) = query.ToGridPage(args, groupsGrid!);
                    groupEditor.Count = total;

                    return await Task.FromResult(page);
                });
            }
            finally { isGroupLoading = false; IsBusy = false; }
        }

        // ── Investments ───────────────────────────────────────────────────────

        private List<Investment>? InvestmentList { get; set; } = new();
        private List<InvestmentGroup> Groups { get; set; } = new();
        RadzenDataGrid<Investment>? investmentsGrid { get; set; }
        private bool isInvestmentLoading { get; set; }

        // ── Initialisation flags — set to true after FirstPage is called ──────
        private bool _groupsInitialised;
        private bool _investmentsInitialised;
        private bool _taxesInitialised;
        private bool _suppliersInitialised;
        private bool _controlInitialised;

        protected override async Task OnAfterRenderAsync(bool firstRender)
        {
            if (firstRender)
            {
                Groups = await _groupService!.GetList(async set =>
                    await Task.FromResult(set.OrderBy(g => g.Name).ToList()));

                _logText = _logBuffer?.Snapshot(_logMinLevel) ?? string.Empty;
                _lastLogVersion = _logBuffer?.Version ?? -1;
                StartLogRefresh();

                // Default plan-dump period: today 00:00 through tomorrow 23:45 (local) — the usual
                // planning horizon when a bad plan needs looking at.
                var dumpToday = (_timeZoneService?.Now ?? DateTime.Now).Date;
                _dumpFrom = dumpToday;
                _dumpTo = dumpToday.AddDays(1).AddHours(23).AddMinutes(45);
            }

            // Each tab's grid ref becomes non-null the first time that tab renders.
            // Call FirstPage exactly once per grid using the initialisation flags.
            if (groupsGrid != null && !_groupsInitialised)
            {
                _groupsInitialised = true;
                await groupsGrid.FirstPage(true);
            }

            if (investmentsGrid != null && !_investmentsInitialised)
            {
                _investmentsInitialised = true;
                await investmentsGrid.FirstPage(true);
            }

            if (taxesGrid != null && !_taxesInitialised)
            {
                _taxesInitialised = true;
                await taxesGrid.FirstPage(true);
            }

            if (suppliersGrid != null && contractsGrid != null && !_suppliersInitialised)
            {
                _suppliersInitialised = true;
                await suppliersGrid.FirstPage(true);
                await contractsGrid.FirstPage(true);
            }

            if (controlGrid != null && !_controlInitialised)
            {
                _controlInitialised = true;
                await controlGrid.FirstPage();
            }

            // Load management settings the first time the tab renders.
            if (!_settingsInitialised)
            {
                _settingsInitialised = true;
                await LoadSettingsAsync();
            }

            // Load checks the first time the Tips & Checks tab renders.
            if (!_checksInitialised)
            {
                _checksInitialised = true;
                await LoadChecks();
                StartChecksRefresh();
            }

            if (!_notificationsInitialised)
            {
                _notificationsInitialised = true;
                await LoadNotificationsAsync();
            }

            if (_scrollLogPending)
            {
                _scrollLogPending = false;
                if (_logAutoScroll && _js != null)
                {
                    try
                    {
                        await _js.InvokeVoidAsync("sessyLog.scrollToBottom", _logContainer);
                    }
                    catch (Exception ex) when (ex is JSDisconnectedException or TaskCanceledException)
                    {
                        // Circuit gone (page navigated away/closed); nothing to scroll.
                    }
                }
            }

            await base.OnAfterRenderAsync(firstRender);
        }

        async Task LoadInvestmentData(LoadDataArgs args)
        {
            IsBusy = true;
            try
            {
                isInvestmentLoading = true;
                await Task.Yield();

                InvestmentList = await _investmentService!.GetList(async set =>
                {
                    var query = set.OrderBy(i => i.PurchaseDate).AsQueryable();

                    var (page, total) = query.ToGridPage(args, investmentsGrid!);
                    investmentEditor.Count = total;

                    return await Task.FromResult(page);
                });
            }
            finally { isInvestmentLoading = false; IsBusy = false; }
        }

        /// <summary>
        /// Investments feed the derived CycleCost. After any investment change,
        /// refresh the settings so CycleCost is recomputed; this also fires
        /// SettingsChanged, causing the planner to replan on its next cycle.
        /// </summary>
        private async Task RefreshSettingsAfterInvestmentChange()
        {
            if (_settingsService != null)
                await _settingsService.RefreshAsync();
        }

        // ── Taxes ─────────────────────────────────────────────────────────────

        private List<Taxes>? TaxesList { get; set; } = new();
        RadzenDataGrid<Taxes>? taxesGrid { get; set; }
        private bool isTaxLoading { get; set; }

        async Task LoadTaxData(LoadDataArgs args)
        {
            IsBusy = true;
            try
            {
                isTaxLoading = true;
                await Task.Yield();
                await EnsureDefaultTaxes();

                TaxesList = await _taxesService!.GetList(async set =>
                {
                    var query = set.OrderBy(t => t.Time).AsQueryable();

                    var (page, total) = query.ToGridPage(args, taxesGrid!);
                    taxEditor.Count = total;

                    return await Task.FromResult(page);
                });
            }
            finally { isTaxLoading = false; IsBusy = false; }
        }

        private async Task EnsureDefaultTaxes()
        {
            var list = await _taxesService!.GetList(async set =>
                await Task.FromResult(set.ToList()));

            if (list.Count == 0)
            {
                await _taxesService.Add(new List<Taxes> { Taxes.CreateDefault() }, (tax, set) => { return false; });

                await taxesGrid!.Reload();
            }
        }

        // ── Suppliers ─────────────────────────────────────────────────────────

        private List<EnergySupplier>? SupplierList { get; set; } = new();
        RadzenDataGrid<EnergySupplier>? suppliersGrid { get; set; }
        private bool isSupplierLoading { get; set; }

        async Task LoadSupplierData(LoadDataArgs args)
        {
            IsBusy = true;
            try
            {
                isSupplierLoading = true;
                await Task.Yield();

                SupplierList = await _energySupplierService!.GetList(async set =>
                {
                    var (page, total) = set.OrderBy(s => s.Id).AsQueryable().ToGridPage(args, suppliersGrid!);
                    supplierEditor.Count = total;
                    return await Task.FromResult(page);
                });
                TermsList = await _supplierTermsService!.GetList(set => Task.FromResult(set.ToList()));
            }
            finally { isSupplierLoading = false; IsBusy = false; }
        }

        private List<SupplierContract>? ContractList { get; set; } = new();
        RadzenDataGrid<SupplierContract>? contractsGrid { get; set; }
        private bool isContractLoading { get; set; }

        async Task LoadContractData(LoadDataArgs args)
        {
            IsBusy = true;
            try
            {
                isContractLoading = true;
                await Task.Yield();

                ContractList = await _supplierContractService!.GetList(async set =>
                {
                    var (page, total) = set.OrderBy(c => c.Time).AsQueryable().ToGridPage(args, contractsGrid!);
                    contractEditor.Count = total;
                    return await Task.FromResult(page);
                });
            }
            finally { isContractLoading = false; IsBusy = false; }
        }

        private List<SupplierTerms> _termsList = new();
        private readonly Dictionary<int, List<SupplierTerms>> _termsBySupplier = new();

        // Setting the list resets the per-supplier lists the nested grids are bound to.
        private List<SupplierTerms> TermsList { get => _termsList; set { _termsList = value; _termsBySupplier.Clear(); } }
        RadzenDataGrid<SupplierTerms>? termsGrid { get; set; }

        /// <summary>Supplier whose terms row is being added; set by the button in its detail row.</summary>
        private int _termsSupplierId;

        /// <summary>A supplier's terms, newest first.</summary>
        private List<SupplierTerms> TermsFor(int supplierId) =>
            // Same instance per render: a new Data list makes Radzen drop a row being inserted.
            _termsBySupplier.TryGetValue(supplierId, out var list) ? list
                : _termsBySupplier[supplierId] = TermsList.Where(t => t.EnergySupplierId == supplierId).OrderByDescending(t => t.Time).ToList();

        /// <summary>New terms start today as a copy of the newest ones, so only what changes needs entering.</summary>
        private SupplierTerms NewTerms()
        {
            var terms = new SupplierTerms();
            var newest = TermsFor(_termsSupplierId).FirstOrDefault();
            if (newest != null) terms.Update(newest);
            terms.EnergySupplierId = _termsSupplierId;
            terms.Time = _timeZoneService!.Now.Date;
            return terms;
        }

        private async Task AddTermsAsync(int supplierId)
        {
            _termsSupplierId = supplierId;
            await termsEditor.Insert();
        }

        // Terms rows keep their list and objects, so other rows stay open with their edits.
        private async Task OnTermsCreate(SupplierTerms terms)
        {
            await termsEditor.OnCreate(terms);
            if (!_termsList.Contains(terms)) _termsList.Add(terms);
            var list = TermsFor(terms.EnergySupplierId);
            if (!list.Contains(terms)) list.Add(terms);
            SortNewestFirst(list); // the grid already shows the row; the order applies on the next reload
        }

        private async Task OnTermsUpdate(SupplierTerms terms)
        {
            await termsEditor.OnUpdate(terms);
            SortNewestFirst(TermsFor(terms.EnergySupplierId));
        }

        private async Task DeleteTermsAsync(SupplierTerms terms)
        {
            _termsList.Remove(terms);
            TermsFor(terms.EnergySupplierId).Remove(terms);
            await termsEditor.Delete(terms);
        }

        private static void SortNewestFirst(List<SupplierTerms> list) => list.Sort((a, b) => Nullable.Compare(b.Time, a.Time));

        /// <summary>Short summary of the terms in force today, for the collapsed supplier row.</summary>
        private string CurrentTermsText(int supplierId)
        {
            var now = _timeZoneService!.Now;
            var terms = TermsFor(supplierId).FirstOrDefault(t => t.Time <= now);
            if (terms == null) return T("No terms yet");

            return T("From {0:dd-MM-yyyy}: purchase € {1:0.#####}, return € {2:0.#####}, bonus {3:0.#}%",
                     terms.Time, terms.PurchaseCompensation, terms.ReturnDeliveryCompensation, terms.SolarBonusPercentage);
        }

        /// <summary>Supplier name for the contracts grid; the id when the supplier is gone.</summary>
        private string SupplierName(int id) => SupplierList?.FirstOrDefault(s => s.Id == id)?.Name ?? id.ToString();

        /// <summary>A supplier a contract refers to cannot be deleted (it would take the contract with it).</summary>
        private bool IsSupplierUsed(int id) => ContractList?.Any(c => c.EnergySupplierId == id) ?? true;

        /// <summary>A renamed supplier shows up in the contracts grid at once.</summary>
        private async Task ReloadContractsAfterSupplierChange()
        {
            if (contractsGrid != null)
                await contractsGrid.Reload();
        }

        // ── Who's in control ──────────────────────────────────────────────────

        private List<SessyWebControl>? ControlList { get; set; }
        RadzenDataGrid<SessyWebControl>? controlGrid { get; set; }
        private int controlCount { get; set; }

        async Task LoadControlData(LoadDataArgs args)
        {
            IsBusy = true;
            try
            {
                ControlList = await _controlService!.GetList(async set =>
                {
                    var query = set.OrderBy(c => c.Time).AsQueryable();

                    var (page, total) = query.ToGridPage(args, controlGrid!);
                    controlCount = total;

                    return await Task.FromResult(page);
                });
            }
            finally { IsBusy = false; }
        }

        // ── Management Settings ───────────────────────────────────────────────

        [Inject] private SettingsDataService? _settingsDataService { get; set; }
        [Inject] private SettingsService? _settingsService { get; set; }

        private Settings? _settings;

        private record StrategyItem(string Text, OptimizationStrategy Value);

        private List<StrategyItem> _strategies =>
        [
            new(T("Profit maximization"), OptimizationStrategy.ProfitMaximization),
            new(T("Self-consumption"), OptimizationStrategy.SelfConsumption),
            new(T("Balanced"), OptimizationStrategy.Balanced),
            new(T("Battery saving"), OptimizationStrategy.BatterySaving),
        ];

        private record ControlMethodItem(string Text, BatteryControlMethod Value);

        private List<ControlMethodItem> _controlMethods =>
        [
            new(T("P1 grid target (NOM)"), BatteryControlMethod.P1GridTarget),
            new(T("Setpoint per battery (Open API)"), BatteryControlMethod.BatterySetpoint),
        ];

        private record PredictedPriceItem(string Text, PredictedPriceMode Value);

        private List<PredictedPriceItem> _predictedPriceModes =>
        [
            new(T("Off — known prices only"), PredictedPriceMode.Off),
            new(T("Soft — predicted with risk margin"), PredictedPriceMode.SoftMargin),
            new(T("Full — trust predicted prices"), PredictedPriceMode.Full),
        ];

        private void ResetPlannerDefaults()
        {
            if (_settings == null) return;
            _settings.PlanningHorizonHours = 0;
            _settings.FutureValueDiscountPerHour = 0.003;
            _settings.CarryForwardEnabled = false;
            _settings.ShiftDischargeEnabled = false;
            _settings.ReplacementCostWindowDays = 30;
            _settings.ReplacementCostPercentile = 25.0;
            _settings.SelfLearningEnabled = false;
        }
        private bool _settingsSaving;
        private bool _settingsSaved;
        private CancellationTokenSource? _savedCts;

        /// <summary>How long "Saved" stays visible after a save.</summary>
        private const int SavedVisibleSeconds = 3;
        private bool _settingsInitialised;

        // Multi-select bindings for manual hours.
        private IEnumerable<int> _chargingHours = [];
        private IEnumerable<int> _dischargingHours = [];
        private IEnumerable<int> _nzhHours = [];

        // Monthly energy needs array (12 entries).
        private double[] _energyNeeds = new double[12];

        private static readonly IEnumerable<int> _allHours = Enumerable.Range(0, 24);

        private void OnChargingHoursChanged()
        {
            // Remove hours claimed by other lists.
            _chargingHours = _chargingHours.Except(_dischargingHours).Except(_nzhHours).ToList();
            _settings!.ManualChargingHoursArray = _chargingHours.ToArray();
        }

        private void OnDischargingHoursChanged()
        {
            _dischargingHours = _dischargingHours.Except(_chargingHours).Except(_nzhHours).ToList();
            _settings!.ManualDischargingHoursArray = _dischargingHours.ToArray();
        }

        private void OnNzhHoursChanged()
        {
            _nzhHours = _nzhHours.Except(_chargingHours).Except(_dischargingHours).ToList();
            _settings!.ManualNetZeroHomeHoursArray = _nzhHours.ToArray();
        }

        private static readonly string[] _monthNames =
        [
            "January", "February", "March", "April", "May", "June",
            "July", "August", "September", "October", "November", "December"
        ];

        private async Task LoadSettingsAsync()
        {
            var list = await _settingsDataService!.GetList(set =>
                Task.FromResult(set.ToList()));

            _settings = list.FirstOrDefault() ?? new Settings();

            _chargingHours = _settings.ManualChargingHoursArray.ToList();
            _dischargingHours = _settings.ManualDischargingHoursArray.ToList();
            _nzhHours = _settings.ManualNetZeroHomeHoursArray.ToList();

            var stored = _settings.RequiredHomeEnergyArray;
            for (int i = 0; i < 12; i++)
                _energyNeeds[i] = i < stored.Length ? stored[i] : 0.0;

            StateHasChanged();
        }

        private async Task SaveSettingsAsync()
        {
            if (_settings == null) return;


            _settingsSaving = true;
            _settingsSaved = false;

            try
            {
                _settings.ManualChargingHoursArray = _chargingHours.ToArray();
                _settings.ManualDischargingHoursArray = _dischargingHours.ToArray();
                _settings.ManualNetZeroHomeHoursArray = _nzhHours.ToArray();
                _settings.RequiredHomeEnergyArray = _energyNeeds;

                if (_settings.Id == 0)
                {
                    await _settingsDataService!.Add(
                        [_settings],
                        (item, set) => set.Any());
                }
                else
                {
                    await _settingsDataService!.Update(
                        [_settings],
                        (item, set) => set.FirstOrDefault(s => s.Id == item.Id));
                }

                // Notify all services that settings have changed.
                if (_settingsService != null)
                    await _settingsService.RefreshAsync();

                _settingsSaved = true;
            }
            finally
            {
                _settingsSaving = false;
            }

            if (_settingsSaved)
                _ = HideSavedAsync();
        }

        /// <summary>Hides "Saved" after a few seconds; a new save restarts the timer.</summary>
        private async Task HideSavedAsync()
        {
            _savedCts?.Cancel();
            var cts = new CancellationTokenSource();
            _savedCts = cts;

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(SavedVisibleSeconds), cts.Token);
            }
            catch (TaskCanceledException)
            {
                return;
            }

            _settingsSaved = false;
            await InvokeAsync(StateHasChanged);
        }
        // ── SQL Console ───────────────────────────────────────────────────────

        [Inject] private IServiceScopeFactory? _scopeFactory { get; set; }
        [Inject] private IJSRuntime? _js { get; set; }
        [Inject] private DatabaseBackupDataService? _backupService { get; set; }
        [Inject] private DatabaseBackupService? _backupRunner { get; set; }
        private string? _sqlStatement;
        private string? _sqlError;
        private string? _sqlRowsAffected;
        private bool _sqlBusy;
        private List<Dictionary<string, object>>? _sqlResult;
        private List<string> _sqlColumns = [];
        private string? _sqlBackupMessage;
        private bool _sqlBackupBusy;

        // ── Plan dump ─────────────────────────────────────────────────────────
        //
        // Writes an in-memory JSON snapshot of everything needed to analyse a plan for a chosen
        // period and streams it to the browser. The file never touches disk.

        [Inject] private PlanDumpService? _planDumpService { get; set; }
        [Inject] private SolveInputReconstructionService? _reconstructionService { get; set; }

        private bool _reconstructBusy;
        private string? _reconstructError;

        private DateTime? _dumpFrom;
        private DateTime? _dumpTo;
        private bool _dumpBusy;
        private string? _dumpError;

        private async Task DownloadPlanDumpAsync()
        {
            if (_planDumpService == null || _js == null) return;

            if (_dumpFrom == null || _dumpTo == null)
            {
                _dumpError = T("Pick a start and end date first.");
                return;
            }

            if (_dumpTo <= _dumpFrom)
            {
                _dumpError = T("The end date must be after the start date.");
                return;
            }

            _dumpBusy = true;
            _dumpError = null;

            try
            {
                var json = await _planDumpService.BuildJsonAsync(_dumpFrom.Value, _dumpTo.Value);
                var bytes = System.Text.Encoding.UTF8.GetBytes(json);
                using var stream = new System.IO.MemoryStream(bytes);
                using var streamRef = new DotNetStreamReference(stream);

                var fileName = $"plan_dump_{_dumpFrom:yyyyMMdd_HHmm}_{_dumpTo:yyyyMMdd_HHmm}.json";
                await _js.InvokeVoidAsync("downloadFileFromStream", fileName, streamRef);
            }
            catch (Exception ex)
            {
                _dumpError = T("Plan dump failed: {0}", ex.Message);
            }
            finally
            {
                _dumpBusy = false;
            }
        }

        private async Task DownloadReconstructedSolveInputAsync()
        {
            if (_reconstructionService == null || _js == null) return;

            if (_dumpFrom == null || _dumpTo == null)
            {
                _reconstructError = T("Pick a start and end date first.");
                return;
            }

            if (_dumpTo <= _dumpFrom)
            {
                _reconstructError = T("The end date must be after the start date.");
                return;
            }

            _reconstructBusy = true;
            _reconstructError = null;

            try
            {
                var json = await _reconstructionService.BuildJsonAsync(_dumpFrom.Value, _dumpTo.Value);
                var bytes = System.Text.Encoding.UTF8.GetBytes(json);
                using var stream = new System.IO.MemoryStream(bytes);
                using var streamRef = new DotNetStreamReference(stream);

                var fileName = $"solve-input-reconstructed_{_dumpFrom:yyyyMMdd_HHmm}_{_dumpTo:yyyyMMdd_HHmm}.json";
                await _js.InvokeVoidAsync("downloadFileFromStream", fileName, streamRef);
            }
            catch (Exception ex)
            {
                _reconstructError = T("Reconstruction failed: {0}", ex.Message);
            }
            finally
            {
                _reconstructBusy = false;
            }
        }

        /// <summary>
        /// Writes a VACUUM INTO backup to the configured backup directory — the same routine
        /// Program.cs runs before applying migrations. Meant to be pressed before running a
        /// destructive script, since the console applies whatever it is given.
        /// </summary>
        private async Task BackupDatabaseAsync()
        {
            _sqlBackupBusy = true;
            _sqlBackupMessage = null;
            _sqlError = null;

            try
            {
                // Goes through the backup routine, which raises the success/failure notification.
                var path = await _backupRunner!.BackupNowAsync();
                _sqlBackupMessage = T("Backup written to {0}", path);

                await LoadNotificationsAsync();
            }
            catch (Exception ex)
            {
                _sqlError = T("Backup failed: {0}", ex.RootMessage());

                await LoadNotificationsAsync();
            }
            finally
            {
                _sqlBackupBusy = false;
            }
        }

        private async Task ExecuteSqlAsync()
        {
            if (string.IsNullOrWhiteSpace(_sqlStatement)) return;

            List<string> statements;
            List<string> skipped;

            try
            {
                statements = SqlScriptSplitter.Split(_sqlStatement, out skipped);
            }
            catch (Exception ex)
            {
                _sqlError = ex.Message;
                _sqlResult = null;
                return;
            }

            if (statements.Count == 0)
            {
                _sqlError = T("Nothing to execute — the script contains only comments.");
                _sqlResult = null;
                return;
            }

            _sqlBusy = true;
            _sqlError = null;
            _sqlResult = null;
            _sqlRowsAffected = null;

            try
            {
                using var scope = _scopeFactory!.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ModelContext>();

                // One connection for the whole script, so temp tables created by an early
                // statement are still there for a later one.
                var conn = db.Database.GetDbConnection();
                await conn.OpenAsync();

                // One transaction around everything: a script that fails halfway leaves no
                // half-applied result behind.
                using var transaction = await conn.BeginTransactionAsync();

                int executed = 0;
                int affected = 0;
                int resultSets = 0;

                try
                {
                    foreach (var statement in statements)
                    {
                        using var cmd = conn.CreateCommand();
                        cmd.Transaction = transaction;
                        cmd.CommandText = statement;

                        // ExecuteReader handles both kinds: a query exposes columns, anything
                        // else reports its row count. No guessing from the first keyword.
                        var reader = await cmd.ExecuteReaderAsync();
                        try
                        {
                            if (reader.FieldCount > 0)
                            {
                                var columns = Enumerable.Range(0, reader.FieldCount)
                                    .Select(i => reader.GetName(i))
                                    .ToList();

                                var rows = new List<Dictionary<string, object>>();
                                while (await reader.ReadAsync())
                                {
                                    var row = new Dictionary<string, object>();
                                    for (int i = 0; i < reader.FieldCount; i++)
                                        row[reader.GetName(i)] = reader.IsDBNull(i) ? (object)"NULL" : reader.GetValue(i);
                                    rows.Add(row);
                                }

                                // The grid shows one result set; keep the last one.
                                _sqlColumns = columns;
                                _sqlResult = rows;
                                resultSets++;
                            }
                        }
                        finally
                        {
                            await reader.DisposeAsync();
                        }

                        // Only valid once the reader is closed.
                        if (reader.RecordsAffected > 0)
                            affected += reader.RecordsAffected;

                        executed++;
                    }

                    await transaction.CommitAsync();
                }
                catch
                {
                    await transaction.RollbackAsync();
                    throw;
                }
                finally
                {
                    await conn.CloseAsync();
                }

                _sqlResult ??= [];
                _sqlRowsAffected = BuildSqlSummary(executed, affected, resultSets, skipped);
            }
            catch (Exception ex)
            {
                _sqlError = ex.Message;
            }
            finally
            {
                _sqlBusy = false;
            }
        }

        private string BuildSqlSummary(int executed, int affected, int resultSets, List<string> skipped)
        {
            var parts = new List<string>
            {
                executed == 1 ? T("1 statement executed.") : T("{0} statements executed.", executed)
            };

            if (affected > 0)
                parts.Add(T("{0} row(s) affected.", affected));

            if (resultSets > 0)
            {
                parts.Add(resultSets == 1
                    ? T("1 result set.")
                    : T("{0} result sets — the grid shows the last one.", resultSets));
            }

            if (skipped.Count > 0)
                parts.Add(T("Skipped: {0}.", string.Join(", ", skipped)));

            return string.Join(" ", parts);
        }


        private async Task ExportCsvAsync()
        {
            if (_sqlResult == null || _sqlColumns.Count == 0) return;
            try
            {
                // Build CSV content.
                var sb = new System.Text.StringBuilder();
                sb.AppendLine(string.Join(",", _sqlColumns.Select(c => "\"" + c + "\"")));
                foreach (var row in _sqlResult)
                {
                    var values = _sqlColumns.Select(c =>
                    {
                        var v = row.TryGetValue(c, out var val) ? val?.ToString() ?? string.Empty : string.Empty;
                        return "\"" + v.Replace("\"", "\"\"") + "\"";
                    });
                    sb.AppendLine(string.Join(",", values));
                }

                var bytes = System.Text.Encoding.UTF8.GetBytes(sb.ToString());
                using var stream = new System.IO.MemoryStream(bytes);
                using var streamRef = new DotNetStreamReference(stream);
                await _js!.InvokeVoidAsync("downloadFileFromStream", "query_export.csv", streamRef);
            }
            catch (Exception ex)
            {
                _sqlError = T("CSV export failed: {0}", ex.Message);
            }
        }

        private async Task ExportXlsxAsync()
        {
            if (_sqlResult == null || _sqlColumns.Count == 0) return;
            try
            {
                using var ms = new System.IO.MemoryStream();

                using (var doc = DocumentFormat.OpenXml.Packaging.SpreadsheetDocument.Create(ms, DocumentFormat.OpenXml.SpreadsheetDocumentType.Workbook, true))
                {
                    var workbookPart = doc.AddWorkbookPart();
                    workbookPart.Workbook = new DocumentFormat.OpenXml.Spreadsheet.Workbook();

                    var worksheetPart = workbookPart.AddNewPart<DocumentFormat.OpenXml.Packaging.WorksheetPart>();
                    var sheetData = new DocumentFormat.OpenXml.Spreadsheet.SheetData();
                    worksheetPart.Worksheet = new DocumentFormat.OpenXml.Spreadsheet.Worksheet(sheetData);

                    var sheets = workbookPart.Workbook.AppendChild(new DocumentFormat.OpenXml.Spreadsheet.Sheets());
                    sheets.Append(new DocumentFormat.OpenXml.Spreadsheet.Sheet
                    {
                        Id = workbookPart.GetIdOfPart(worksheetPart),
                        SheetId = 1,
                        Name = "Query"
                    });

                    static DocumentFormat.OpenXml.Spreadsheet.Cell CreateCell(string text) =>
                        new DocumentFormat.OpenXml.Spreadsheet.Cell
                        {
                            DataType = DocumentFormat.OpenXml.Spreadsheet.CellValues.InlineString,
                            InlineString = new DocumentFormat.OpenXml.Spreadsheet.InlineString(
                                new DocumentFormat.OpenXml.Spreadsheet.Text(text))
                        };

                    // Header row.
                    var headerRow = new DocumentFormat.OpenXml.Spreadsheet.Row();
                    foreach (var col in _sqlColumns)
                        headerRow.Append(CreateCell(col));
                    sheetData.Append(headerRow);

                    // Data rows.
                    foreach (var row in _sqlResult)
                    {
                        var dataRow = new DocumentFormat.OpenXml.Spreadsheet.Row();
                        foreach (var col in _sqlColumns)
                        {
                            var v = row.TryGetValue(col, out var val) ? val?.ToString() ?? string.Empty : string.Empty;
                            dataRow.Append(CreateCell(v));
                        }
                        sheetData.Append(dataRow);
                    }

                    workbookPart.Workbook.Save();
                }

                ms.Position = 0;
                using var streamRef = new DotNetStreamReference(ms);
                await _js!.InvokeVoidAsync("downloadFileFromStream", "query_export.xlsx", streamRef);
            }
            catch (Exception ex)
            {
                _sqlError = T("Excel export failed: {0}", ex.Message);
            }
        }
    }
}
