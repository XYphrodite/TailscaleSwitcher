using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TailscaleSwitcher.Proxy;
using TailscaleSwitcher.Routing;
using TailscaleSwitcher.Services;
using TailscaleSwitcher.Update;

namespace TailscaleSwitcher;

public partial class MainWindow : Window
{
    private static readonly TimeSpan RelayAutoRefreshInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SpeedRefreshInterval = TimeSpan.FromSeconds(1);
    private static readonly SolidColorBrush UpdateBadgeBackgroundBrush = CreateFrozenBrush(0x1B, 0x33, 0x2A);
    private static readonly SolidColorBrush UpdateBadgeBorderBrush = CreateFrozenBrush(0x2D, 0x6A, 0x56);
    private static readonly SolidColorBrush UpdateBadgeForegroundBrush = CreateFrozenBrush(0x61, 0xE8, 0xBA);

    private readonly Func<EventWaitHandle?>? _showEventProvider;
    private readonly RoutingConfigStore _store = new();
    private readonly RoutingConfigWatcher _configWatcher;
    private readonly TrayIcon _tray;
    private readonly NetworkSpeedMonitor _speedMonitor = new();
    private readonly DispatcherTimer _relayRefreshTimer;
    private readonly DispatcherTimer _speedTimer;

    private RoutingConfig _cfg = new();
    private List<ExitNodeInfo> _exitNodes = [];
    private EgressInfo? _egress;

    private bool _busy;
    private bool _closed;
    private bool _manualUpdateChecked;
    private bool _preferTailscaleTraffic;
    private bool _relayRefreshing;
    private long _relaySnapshotVersion;
    private int _activeRefreshAllCount;
    private WindowState _lastWindowState = WindowState.Normal;
    private bool _reallyExit;
    private bool _trayHintShown;
    private bool _suppressProfile;
    private bool _suppressMode;
    private bool _suppressExclusion;
    private bool _suppressPreset;
    private bool _initialized;

    public MainWindow(Func<EventWaitHandle?>? showEventProvider = null, bool startHidden = false)
    {
        InitializeComponent();
        _initialized = true;
        _showEventProvider = showEventProvider;
        WindowFrame.Hook(this);

        _tray = new TrayIcon();
        _tray.OpenRequested += ShowFromTray;
        _tray.ToggleRouteRequested += () => Dispatcher.InvokeAsync(() => ToggleRouteAsync());
        _tray.TogglePhoneRequested += () => Dispatcher.InvokeAsync(() => TogglePhoneAsync());
        _tray.ToggleProxyRequested += () => Dispatcher.InvokeAsync(() => ToggleProxyAsync());
        _tray.DisconnectExitNodeRequested += () => Dispatcher.InvokeAsync(() => ExitDisconnectAsync());
        _tray.CheckIpRequested += () => Dispatcher.InvokeAsync(() => CheckIpAsync());
        _tray.UpdateRequested += () => Dispatcher.InvokeAsync(() => UpdateCheckAsync());
        _tray.RestartRequested += () => Dispatcher.Invoke(RestartFromTray);
        _tray.ExitRequested += () => Dispatcher.Invoke(() => { _reallyExit = true; Close(); });

        ApplyVersionBadge(null);

        _relayRefreshTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = RelayAutoRefreshInterval
        };
        _relayRefreshTimer.Tick += async (_, _) => await RefreshRelayStatusAndClientsAsync();

        _speedTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = SpeedRefreshInterval
        };
        _speedTimer.Tick += (_, _) => UpdateSpeedPill();

        Loaded += async (_, _) =>
        {
            SyncRelayAutoRefreshTimer();
            SyncSpeedTimer();
            if (Volatile.Read(ref _activeRefreshAllCount) == 0)
                await RefreshAllAsync();
        };
        StateChanged += OnWindowStateChanged;
        IsVisibleChanged += (_, _) =>
        {
            SyncRelayAutoRefreshTimer();
            SyncSpeedTimer();
        };

        _configWatcher = new RoutingConfigWatcher(_store.Path);
        _configWatcher.ExternalChangeDetected += OnExternalConfigChanged;

        if (startHidden) Hide();
        SyncRelayAutoRefreshTimer();
        SyncSpeedTimer();
        StartShowEventListener();
        _ = RefreshAllAsync();
        _ = CheckForUpdatesOnStartupAsync();
    }

    // ────────────────────────────────────────────── Окно и трей

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object sender, RoutedEventArgs e) => HideToTray();

    /// <summary>Разрешает реальное закрытие окна (выход из приложения или перезапуск).</summary>
    public void PrepareExit() => _reallyExit = true;

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_reallyExit)
        {
            base.OnClosing(e);
            return;
        }
        e.Cancel = true;
        HideToTray();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _relayRefreshTimer.Stop();
        _speedTimer.Stop();
        _configWatcher.Dispose();
        base.OnClosed(e);
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        var restoredFromMinimized = _lastWindowState == WindowState.Minimized && WindowState != WindowState.Minimized;
        _lastWindowState = WindowState;
        MaxButton.Content = WindowState == WindowState.Maximized ? "❐" : "▢";
        SyncRelayAutoRefreshTimer();
        SyncSpeedTimer();

        if (!restoredFromMinimized) return;
        if (_configWatcher.HasExternalChange()) ReloadConfigFromDisk();
        if (TabRelay.IsChecked == true)
            _ = RefreshRelayStatusAndClientsAsync();
    }

    private void HideToTray()
    {
        Hide();
        SyncRelayAutoRefreshTimer();
        SyncSpeedTimer();
        if (!_trayHintShown)
        {
            _trayHintShown = true;
            _tray.ShowBalloon("Tailscale Switcher", "Приложение продолжает работать в трее возле часов.");
        }
    }

    private void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        if (_configWatcher.HasExternalChange()) ReloadConfigFromDisk();
        SyncRelayAutoRefreshTimer();
        SyncSpeedTimer();
        if (!_busy && Volatile.Read(ref _activeRefreshAllCount) == 0)
            _ = RefreshAllAsync();
    }

    internal static bool ShouldRunSpeedMonitor(bool initialized, bool isVisible, WindowState windowState) =>
        initialized && isVisible && windowState != WindowState.Minimized;

    private void SyncSpeedTimer()
    {
        if (!_initialized || _closed) return;
        var shouldRun = ShouldRunSpeedMonitor(_initialized, IsVisible, WindowState);
        if (shouldRun && !_speedTimer.IsEnabled)
        {
            UpdateSpeedPill();
            _speedTimer.Start();
        }
        else if (!shouldRun && _speedTimer.IsEnabled)
        {
            _speedTimer.Stop();
            _speedMonitor.Reset();
        }
    }

    private void UpdateSpeedPill()
    {
        if (_closed) return;
        var sample = _speedMonitor.Sample(_preferTailscaleTraffic);
        SpeedLabel.Text = NetworkSpeedMonitor.FormatPillText(sample);
        SpeedPill.ToolTip = NetworkSpeedMonitor.FormatTooltip(sample);
    }

    private void StartShowEventListener()
    {
        var thread = new Thread(() =>
        {
            while (true)
            {
                EventWaitHandle? handle;
                try { handle = _showEventProvider?.Invoke(); }
                catch { return; }
                if (handle == null) { Thread.Sleep(500); continue; }
                try { handle.WaitOne(); }
                catch (ObjectDisposedException) { return; }
                catch (Exception) { return; }
                Dispatcher.BeginInvoke(ShowFromTray);
            }
        })
        { IsBackground = true, Name = "tray-show-listener" };
        thread.Start();
    }

    private void OnAdminRestartClick(object sender, RoutedEventArgs e) =>
        ((App)Application.Current).RestartApplication(asAdmin: true, startInTray: false);

    /// <summary>Перезапуск той же копией, сразу в трей — иконку искать не нужно.</summary>
    private void RestartFromTray() =>
        ((App)Application.Current).RestartApplication(asAdmin: TailscaleService.IsAdmin(), startInTray: true);

    private async void OnVersionUpdateClick(object sender, RoutedEventArgs e) => await UpdateCheckAsync();

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (IsF5RefreshShortcut(e.Key, Keyboard.Modifiers))
        {
            e.Handled = true;
            _ = RefreshByShortcutAsync();
            return;
        }
        base.OnPreviewKeyDown(e);
    }

    internal static bool IsF5RefreshShortcut(Key key, ModifierKeys modifiers) =>
        key == Key.F5 && modifiers == ModifierKeys.None;

    private async Task RefreshByShortcutAsync()
    {
        if (_closed || _busy || Volatile.Read(ref _activeRefreshAllCount) > 0) return;
        SetStatus("Обновление состояния…");
        var ok = await RefreshAllAsync();
        if (ok && !_closed) SetStatus("Состояние обновлено.");
    }

    // ────────────────────────────────────────────── Вкладки

    private void OnTabChecked(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        PanelOverview.Visibility = TabOverview.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelRouting.Visibility = TabRouting.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelPhone.Visibility = TabPhone.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelExit.Visibility = TabExit.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelRelay.Visibility = TabRelay.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelLog.Visibility = TabLog.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if ((TabRouting.IsChecked == true || TabOverview.IsChecked == true || TabRelay.IsChecked == true) && _configWatcher.HasExternalChange())
            ReloadConfigFromDisk();
        SyncRelayAutoRefreshTimer();
        if (TabRelay.IsChecked == true)
            _ = RefreshRelayStatusAndClientsAsync();
    }

    // ────────────────────────────────────────────── Обзор

    private async void OnCheckIpClick(object sender, RoutedEventArgs e) => await CheckIpAsync();

    private async void OnGoDirectClick(object sender, RoutedEventArgs e)
    {
        if (!await EnsureAdminAsync("«Прямой выход» (выключение маршрутизации и exit-node)")) return;
        if (PhoneBridgeService.GetStatus().Active)
            await RunRoutingAsync("phone", "off");
        await RunRoutingAsync("route", "off");
        await RunTailscaleAsync("set --exit-node=");
        XeonProxyService.Disable(TailscaleService.IsAdmin());
        AppendLog("Системный прокси Xeon выключен.");
        await RefreshAllAsync();
        SetStatus("Прямой выход: маршрут, мост телефона, exit-node и прокси выключены.");
    }

    private async void OnRouteToggleClick(object sender, RoutedEventArgs e) => await ToggleRouteAsync();

    private void OnGoRoutingClick(object sender, RoutedEventArgs e) => TabRouting.IsChecked = true;

    private async void OnPhoneToggleClick(object sender, RoutedEventArgs e) => await TogglePhoneAsync();

    private void OnGoPhoneClick(object sender, RoutedEventArgs e) => TabPhone.IsChecked = true;

    private async void OnExitOffClick(object sender, RoutedEventArgs e) => await ExitDisconnectAsync();

    private void OnGoExitClick(object sender, RoutedEventArgs e) => TabExit.IsChecked = true;

    private async void OnProxyToggleClick(object sender, RoutedEventArgs e) => await ToggleProxyAsync();

    private async void OnProxyCheckClick(object sender, RoutedEventArgs e)
    {
        SetBusy(true);
        try
        {
            var state = XeonProxyService.GetState();
            var (endpoint, ok) = await XeonProxyService.ResolveEndpointAsync(null);
            var direct = await XeonProxyService.CheckEgressAsync(new ProxyState(false, "", ""), 6);
            var proxied = await XeonProxyService.CheckEgressMultiAsync(state, 6);
            _egress = direct ?? (proxied.Count > 0 ? proxied[0] : null);
            ProxyDetailLabel.Text = ok
                ? $"Xeon доступен ({endpoint}); прокси {(state.Enabled ? $"включён → {state.Server}" : "выключен")}"
                : "Xeon не отвечает (ни 192.168.1.5:10809, ни 100.119.48.15:10809)";
            var both = FormatEgressBoth(direct, state.Enabled ? proxied : []);
            HeroIpLine.Text = both;
            AppendLog($"Проверка прокси: {ProxyDetailLabel.Text}\n{both}");
        }
        finally { SetBusy(false); }
    }

    // ────────────────────────────────────────────── Маршрутизация: профили

    private void OnProfileSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressProfile) return;
        if (ProfileCombo.SelectedIndex < 0) return;
        var name = ProfileCombo.SelectedItem?.ToString();
        if (string.IsNullOrWhiteSpace(name)) return;
        if (!MutateCfg(c => c.Active = name)) return;
        FillRoutingTab();
    }

    private async void OnProfileAddClick(object sender, RoutedEventArgs e)
    {
        SetBusy(true);
        List<TailnetPeerInfo> peers;
        try { peers = await Task.Run(() => TailscaleService.GetTailnetPeers()); }
        finally { SetBusy(false); }

        var wizard = new ProfileWizardWindow(_cfg.Profiles.Select(p => p.Name), peers) { Owner = this };
        if (wizard.ShowDialog() != true || wizard.CreatedProfile == null) return;
        var created = wizard.CreatedProfile;
        if (!MutateCfg(c =>
        {
            c.Profiles.Add(created);
            c.Active = created.Name;
        })) return;
        FillRoutingTab();
        SetStatus($"Профиль «{created.Name}» создан.");
        AppendLog($"Создан профиль «{created.Name}» → {created.Node}:{created.Port}.");
    }

    private async void OnProfileEditClick(object sender, RoutedEventArgs e)
    {
        var profile = ActiveProfile();
        if (profile == null) { SetStatus("Нет профиля для изменения."); return; }
        var originalName = profile.Name;
        var wasActive = string.Equals(_cfg.Active, originalName, StringComparison.OrdinalIgnoreCase);
        SetBusy(true);
        List<TailnetPeerInfo> peers;
        try { peers = await Task.Run(() => TailscaleService.GetTailnetPeers()); }
        finally { SetBusy(false); }

        var otherNames = _cfg.Profiles
            .Select(p => p.Name)
            .Where(n => !string.Equals(n, originalName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var wizard = new ProfileWizardWindow(otherNames, peers, editing: profile) { Owner = this };
        if (wizard.ShowDialog() != true) return;
        if (!MutateCfg(c =>
        {
            var target = c.Find(originalName);
            if (target == null) return;
            target.Name = profile.Name;
            target.Node = profile.Node;
            target.Port = profile.Port;
            target.Username = profile.Username;
            target.Password = profile.Password;
            target.TailscaleInterface = profile.TailscaleInterface;
            target.AllTraffic = profile.AllTraffic;
            target.RemoteDns = profile.RemoteDns;
            target.DnsServer = profile.DnsServer;
            if (wasActive) c.Active = target.Name;
        })) return;
        FillRoutingTab();
        SetStatus($"Профиль «{profile.Name}» сохранён." +
            (RoutingCli.ClientStatus().Running ? " Маршрутизация включена — выключи и включи её снова, чтобы применилось." : ""));
        AppendLog($"Профиль изменён: «{profile.Name}» → {profile.Node}:{profile.Port}, {RoutingCli.ModeName(profile)}.");
    }

    private void OnProfileDeleteClick(object sender, RoutedEventArgs e)
    {
        var profile = ActiveProfile();
        if (profile == null) return;
        var name = profile.Name;
        if (!DarkMessageDialog.Confirm(
                this,
                $"Удалить профиль «{name}»?",
                AppDialogKind.Danger,
                confirmText: "Удалить",
                cancelText: "Отмена"))
            return;
        if (!MutateCfg(c =>
        {
            c.Profiles.RemoveAll(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            if (string.Equals(c.Active, name, StringComparison.OrdinalIgnoreCase)) c.Active = null;
        })) return;
        FillRoutingTab();
        SetStatus($"Профиль «{name}» удалён.");
    }

    // ────────────────────────────────────────────── Маршрутизация: режим и списки

    private void OnModeChanged(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _suppressMode) return;
        var profile = ActiveProfile();
        if (profile == null) return;
        var all = ModeAllRadio.IsChecked == true;
        if (profile.AllTraffic == all) return;
        var profileName = profile.Name;
        if (!MutateCfg(c =>
        {
            var target = c.Find(profileName);
            if (target != null) target.AllTraffic = all;
        })) return;
        FillRoutingTab();
        SetStatus(all
            ? "Режим: весь трафик через узел. Если маршрутизация включена — выключи и включи её снова."
            : "Режим: только выбранные программы и адреса. Если маршрутизация включена — выключи и включи её снова.");
    }

    private void OnAppAddClick(object sender, RoutedEventArgs e) => AddListItem(AppAddBox, (p, v) =>
    {
        if (!p.Apps.Contains(v, StringComparer.OrdinalIgnoreCase)) p.Apps.Add(v);
    }, "программа");

    private void OnAppFromRunningClick(object sender, RoutedEventArgs e)
    {
        var profile = ActiveProfile();
        if (profile == null) { SetStatus("Сначала создай профиль (шаг 1)."); return; }
        var profileName = profile.Name;
        var picker = new RunningAppsWindow { Owner = this };
        if (picker.ShowDialog() != true || string.IsNullOrWhiteSpace(picker.SelectedExe)) return;
        var exe = picker.SelectedExe!;
        if (!MutateCfg(c =>
        {
            var target = c.Find(profileName);
            if (target != null && !target.Apps.Contains(exe, StringComparer.OrdinalIgnoreCase))
                target.Apps.Add(exe);
        })) return;
        FillRoutingTab();
    }

    private void OnAppRemoveClick(object sender, RoutedEventArgs e) => RemoveListItem(AppsList, (p, v) => p.Apps.RemoveAll(x => string.Equals(x, v, StringComparison.OrdinalIgnoreCase)));

    private void OnHostAddClick(object sender, RoutedEventArgs e) => AddListItem(HostAddBox, (p, v) =>
    {
        if (!p.Hosts.Contains(v, StringComparer.OrdinalIgnoreCase)) p.Hosts.Add(v);
    }, "адрес");

    private void OnHostRemoveClick(object sender, RoutedEventArgs e) => RemoveListItem(HostsList, (p, v) => p.Hosts.RemoveAll(x => string.Equals(x, v, StringComparison.OrdinalIgnoreCase)));

    private void OnBypassAppAddClick(object sender, RoutedEventArgs e) => AddListItem(BypassAppAddBox, (p, v) =>
    {
        if (!p.BypassApps.Contains(v, StringComparer.OrdinalIgnoreCase)) p.BypassApps.Add(v);
    }, "программа");

    private void OnBypassAppRemoveClick(object sender, RoutedEventArgs e) => RemoveListItem(BypassAppsList, (p, v) => p.BypassApps.RemoveAll(x => string.Equals(x, v, StringComparison.OrdinalIgnoreCase)));

    private void OnBypassHostAddClick(object sender, RoutedEventArgs e) => AddListItem(BypassHostAddBox, (p, v) =>
    {
        if (!p.BypassHosts.Contains(v, StringComparer.OrdinalIgnoreCase)) p.BypassHosts.Add(v);
    }, "адрес");

    private void OnBypassHostRemoveClick(object sender, RoutedEventArgs e) => RemoveListItem(BypassHostsList, (p, v) => p.BypassHosts.RemoveAll(x => string.Equals(x, v, StringComparison.OrdinalIgnoreCase)));

    private void AddListItem(TextBox box, Action<RouteProfile, string> add, string kind)
    {
        var profile = ActiveProfile();
        if (profile == null) { SetStatus("Сначала создай профиль (шаг 1)."); return; }
        var value = box.Text.Trim();
        if (value.Length == 0 || value.Contains(' '))
        {
            SetStatus($"Пустое или некорректное значение ({kind}).");
            return;
        }
        var profileName = profile.Name;
        if (!MutateCfg(c =>
        {
            var target = c.Find(profileName);
            if (target != null) add(target, value);
        })) return;
        box.Text = "";
        FillRoutingTab();
    }

    private void RemoveListItem(ListBox list, Action<RouteProfile, string> remove)
    {
        var profile = ActiveProfile();
        if (profile == null || list.SelectedItem is not string value) return;
        var profileName = profile.Name;
        if (!MutateCfg(c =>
        {
            var target = c.Find(profileName);
            if (target != null) remove(target, value);
        })) return;
        FillRoutingTab();
    }

    // ────────────────────────────────────────────── Маршрутизация: вкл/выкл

    private async void OnRoutePowerClick(object sender, RoutedEventArgs e) => await ToggleRouteAsync();

    private async void OnRouteProbeClick(object sender, RoutedEventArgs e)
    {
        var profile = ActiveProfile();
        if (profile == null) { SetStatus("Сначала создай профиль (шаг 1)."); return; }
        SetBusy(true);
        RouteProbeLabel.Text = $"Проверяю {profile.Node}:{profile.Port}…";
        try
        {
            var ok = await XeonProxyService.ProbeTcpAsync($"{profile.Node}:{profile.Port}", 2500);
            RouteProbeLabel.Text = ok
                ? $"Узел {profile.Node}:{profile.Port} отвечает — relay работает."
                : $"Нет ответа от {profile.Node}:{profile.Port}. На выходном ПК нужны 'relay start' и 'relay firewall'.";
        }
        finally { SetBusy(false); }
    }

    private async Task ToggleRouteAsync()
    {
        if (_busy) return;
        if (RoutingCli.ClientStatus().Running)
        {
            if (!await EnsureAdminAsync("Выключение маршрутизации")) return;
            await RunRoutingAsync("route", "off");
        }
        else
        {
            var profile = ActiveProfile();
            if (profile == null)
            {
                SetStatus("Нет профиля выходного узла — открой «Маршрутизация» и нажми «Новый профиль».");
                TabRouting.IsChecked = true;
                return;
            }
            if (!await EnsureAdminAsync("Включение маршрутизации (TUN)")) return;
            await RunRoutingAsync("route", "on", profile.Name);
        }
        await RefreshAllAsync();
    }

    private async Task ToggleProxyAsync()
    {
        if (_busy) return;
        SetBusy(true);
        try
        {
            var state = XeonProxyService.GetState();
            if (state.Enabled)
            {
                XeonProxyService.Disable(TailscaleService.IsAdmin());
                AppendLog("Системный прокси Xeon выключен.");
            }
            else
            {
                var (endpoint, ok) = await XeonProxyService.ResolveEndpointAsync(null);
                if (!ok)
                {
                    SetStatus("Прокси на Xeon не отвечает (192.168.1.5:10809 / 100.119.48.15:10809). Проверь, что xeon включён и на нём работает Happ.");
                    return;
                }
                XeonProxyService.Enable(endpoint, alsoWinHttp: false, isAdmin: TailscaleService.IsAdmin());
                AppendLog($"Системный прокси Xeon включён → {endpoint}");
            }
        }
        finally { SetBusy(false); }
        await RefreshAllAsync();
    }

    // ────────────────────────────────────────────── Мост через телефон (Happ)

    private async void OnPhoneProbeClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (!TryApplyPhoneInputs(save: false, out var error))
        {
            SetStatus(error!);
            return;
        }
        SetBusy(true);
        PhoneProbeLabel.Text = "Проверяю порты на телефоне…";
        try
        {
            var probe = await PhoneBridgeService.ProbeAsync(_cfg.Phone, timeoutMs: 2000);
            if (string.IsNullOrEmpty(probe.PhoneIp))
            {
                PhoneProbeLabel.Text = "Шлюз телефона не найден — подключись к Wi-Fi/USB-модему или введи IP вручную.";
                SetStatus("Шлюз телефона не обнаружен.");
            }
            else
            {
                PhoneProbeLabel.Text = $"{probe.PhoneIp}: SOCKS5 :{probe.SocksPort} {(probe.SocksOpen ? "OPEN" : "закрыт")} · HTTP :{probe.HttpPort} {(probe.HttpOpen ? "OPEN" : "закрыт")}";
                AppendLog($"Проверка телефона {PhoneProbeLabel.Text}");
                SetStatus(probe.SocksOpen || probe.HttpOpen
                    ? $"Телефон {probe.PhoneIp} отвечает."
                    : $"Порты на {probe.PhoneIp} закрыты — включи Allow LAN Connections в Happ на телефоне.");
            }
        }
        finally { SetBusy(false); }
    }

    private async void OnPhonePowerClick(object sender, RoutedEventArgs e) => await TogglePhoneAsync(fromPhoneTab: true);

    private async void OnPhoneCleanOffClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (PhoneBridgeService.IsTunRunning() && !await EnsureAdminAsync("Чистый сброс TUN-моста телефона")) return;
        await RunRoutingAndRefreshAsync("phone", "off", "--clean");
    }

    private void OnPhoneSaveClick(object sender, RoutedEventArgs e)
    {
        if (!TryApplyPhoneInputs(save: true, out var error))
        {
            SetStatus(error!);
            return;
        }
        FillPhoneTab(PhoneBridgeService.GetStatus());
        SetStatus("Настройки моста телефона сохранены.");
        AppendLog($"Настройки телефона сохранены: режим {_cfg.Phone.Mode}, IP={(_cfg.Phone.PhoneIp.Length == 0 ? "авто" : _cfg.Phone.PhoneIp)}, SOCKS={_cfg.Phone.SocksPort}, HTTP={_cfg.Phone.HttpPort}.");
    }

    private async void OnPhoneConfigClick(object sender, RoutedEventArgs e)
    {
        if (!TryApplyPhoneInputs(save: true, out var error))
        {
            SetStatus(error!);
            return;
        }
        var (code, _) = await RunRoutingAsync("phone", "config");
        if (code == 0) TabLog.IsChecked = true;
        SetStatus(code == 0 ? "Конфиг sing-box выведен в «Журнал»." : "Не удалось построить конфиг — смотри «Журнал».");
    }

    private void OnPhoneLogTailClick(object sender, RoutedEventArgs e)
    {
        var tail = PhoneBridgeService.TailLog(40);
        AppendLog("─── хвост лога моста телефона (sing-box) ───\n" + (string.IsNullOrWhiteSpace(tail) ? "(лог пуст)" : tail));
        TabLog.IsChecked = true;
    }

    private async Task TogglePhoneAsync(bool fromPhoneTab = false)
    {
        if (_busy) return;
        var st = PhoneBridgeService.GetStatus();
        if (st.Active)
        {
            if (st.ActiveMode == PhoneBridgeMode.Tun && !await EnsureAdminAsync("Выключение моста через телефон (TUN)"))
                return;
            await RunRoutingAndRefreshAsync("phone", "off");
            return;
        }

        if (fromPhoneTab && !TryApplyPhoneInputs(save: true, out var error))
        {
            SetStatus(error!);
            await RefreshAllAsync();
            return;
        }

        if (_cfg.Phone.Mode == PhoneBridgeMode.Tun && !await EnsureAdminAsync("Включение моста через телефон (TUN)"))
        {
            await RefreshAllAsync();
            return;
        }

        await RunRoutingAndRefreshAsync("phone", "on");
    }

    private bool TryApplyPhoneInputs(bool save, out string? error)
    {
        error = null;
        var ipRaw = PhoneIpBox.Text.Trim();
        if (ipRaw.Length > 0 && (!System.Net.IPAddress.TryParse(ipRaw, out var addr) ||
                                 addr.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork))
        {
            error = $"Некорректный IPv4-адрес телефона: «{ipRaw}».";
            return false;
        }
        if (!int.TryParse(PhoneSocksPortBox.Text.Trim(), out var socksPort) || socksPort is < 1 or > 65535)
        {
            error = "Порт SOCKS5 должен быть числом от 1 до 65535.";
            return false;
        }
        if (!int.TryParse(PhoneHttpPortBox.Text.Trim(), out var httpPort) || httpPort is < 1 or > 65535)
        {
            error = "Порт HTTP должен быть числом от 1 до 65535.";
            return false;
        }
        var dns = PhoneDnsBox.Text.Trim();
        if (dns.Length == 0) dns = "1.1.1.1";

        var mode = PhoneModeProxyRadio.IsChecked == true ? PhoneBridgeMode.Proxy : PhoneBridgeMode.Tun;
        var stopHapp = PhoneStopHappCheck.IsChecked == true;
        var routeTs = PhoneRouteTsCheck.IsChecked == true;

        void ApplyPhone(PhoneSettings phone)
        {
            phone.Mode = mode;
            phone.PhoneIp = ipRaw;
            phone.SocksPort = socksPort;
            phone.HttpPort = httpPort;
            phone.DnsServer = dns;
            phone.StopLocalHapp = stopHapp;
            phone.RouteTailscaleViaPhone = routeTs;
        }

        if (save)
        {
            if (!MutateCfg(c =>
            {
                c.Phone ??= new PhoneSettings();
                ApplyPhone(c.Phone);
            }))
            {
                error = "Не удалось сохранить настройки телефона.";
                return false;
            }
        }
        else
        {
            _cfg.Phone ??= new PhoneSettings();
            ApplyPhone(_cfg.Phone);
        }
        return true;
    }

    // ────────────────────────────────────────────── Exit-node

    private async void OnExitConnectClick(object sender, RoutedEventArgs e)
    {
        if (ExitNodesCombo.SelectedIndex < 0 || ExitNodesCombo.SelectedIndex >= _exitNodes.Count)
        {
            SetStatus("Выбери узел из списка (сначала нажми «Обновить список», если он пуст).");
            return;
        }
        if (!await EnsureAdminAsync("Подключение exit-node")) return;
        var node = _exitNodes[ExitNodesCombo.SelectedIndex];
        var lan = AllowLanCheck.IsChecked == true;
        SetBusy(true);
        try
        {
            var result = await Task.Run(() => TailscaleService.SetExitNode(node.TailscaleIP, lan));
            AppendLog($"tailscale set --exit-node={node.TailscaleIP} → {(result.Ok ? "OK" : result.Error.Trim())}");
            SetStatus(result.Ok ? $"Exit-node: {node.HostName} ({node.TailscaleIP})." : $"Ошибка: {result.Error.Trim()}");
        }
        finally { SetBusy(false); }
        await RefreshAllAsync();
    }

    private async void OnExitDisconnectClick(object sender, RoutedEventArgs e) => await ExitDisconnectAsync();

    private async void OnExitRefreshClick(object sender, RoutedEventArgs e) => await LoadExitNodesAsync();

    private async void OnAutoFixClick(object sender, RoutedEventArgs e)
    {
        if (!await EnsureAdminAsync("Авто-фикс Happ + exit-node")) return;
        SetBusy(true);
        try
        {
            var ok = await TailscaleService.AutoFixHappExitNodeAsync(msg => Dispatcher.Invoke(() => AppendLog(msg)));
            SetStatus(ok ? "Авто-фикс завершён." : "Авто-фикс не полностью успешен — смотри журнал.");
        }
        finally { SetBusy(false); }
        await RefreshAllAsync();
    }

    private void OnOpenAdminClick(object sender, RoutedEventArgs e) => TailscaleService.OpenAdmin();

    private async Task ExitDisconnectAsync()
    {
        if (!await EnsureAdminAsync("Отключение exit-node")) return;
        SetBusy(true);
        try
        {
            var result = await Task.Run(() => TailscaleService.SetExitNode(null, false));
            AppendLog($"tailscale set --exit-node= → {(result.Ok ? "OK" : result.Error.Trim())}");
        }
        finally { SetBusy(false); }
        await RefreshAllAsync();
    }

    // ────────────────────────────────────────────── Relay

    private void OnRelayInitClick(object sender, RoutedEventArgs e)
    {
        _ = RunRoutingAndRefreshAsync(BuildRelayInitArguments(RelayPortBox.Text, RelayUserBox.Text, RelayUpstreamBox.Text));
    }

    internal static string[] BuildRelayInitArguments(string portText, string userText, string upstreamText)
    {
        var args = new List<string> { "relay", "init" };
        if (int.TryParse(portText.Trim(), out var port)) { args.Add("--port"); args.Add(port.ToString()); }
        if (userText.Trim().Length > 0) { args.Add("--user"); args.Add(userText.Trim()); }
        if (upstreamText.Trim().Length > 0) { args.Add("--upstream"); args.Add(upstreamText.Trim()); }
        return args.ToArray();
    }

    private async void OnRelayStartClick(object sender, RoutedEventArgs e)
    {
        if (!await EnsureAdminAsync("Запуск relay")) return;
        await RunRoutingAndRefreshAsync("relay", "start");
    }

    private async void OnRelayPersistClick(object sender, RoutedEventArgs e)
    {
        if (!await EnsureAdminAsync("Запуск relay с автозапуском")) return;
        await RunRoutingAndRefreshAsync("relay", "start", "--persist");
    }

    private async void OnRelayStopClick(object sender, RoutedEventArgs e)
    {
        if (!await EnsureAdminAsync("Остановка relay")) return;
        await RunRoutingAndRefreshAsync("relay", "stop");
    }

    private async void OnRelayUninstallClick(object sender, RoutedEventArgs e)
    {
        if (!await EnsureAdminAsync("Удаление автозапуска relay")) return;
        await RunRoutingAndRefreshAsync("relay", "uninstall");
    }

    private async void OnRelayFirewallClick(object sender, RoutedEventArgs e)
    {
        if (!await EnsureAdminAsync("Создание правила firewall")) return;
        await RunRoutingAndRefreshAsync("relay", "firewall");
    }

    private void OnRelayInfoClick(object sender, RoutedEventArgs e) => _ = FillRelayInfoAsync();

    private void OnRelayCopyClick(object sender, RoutedEventArgs e)
    {
        if (RelayInfoBox.Text.Trim().Length == 0) { _ = FillRelayInfoAsync(copy: true); return; }
        try
        {
            Clipboard.SetText(RelayInfoBox.Text.Trim());
            SetStatus("Команда скопирована в буфер обмена.");
        }
        catch (Exception ex) { SetStatus($"Не удалось скопировать: {ex.Message}"); }
    }

    private async Task FillRelayInfoAsync(bool copy = false)
    {
        var (_, output) = await RunRoutingAsync("relay", "info");
        var line = output.Split('\n')
            .Select(l => l.Trim())
            .FirstOrDefault(l => l.StartsWith("TailscaleSwitcher route profile add", StringComparison.Ordinal));
        RelayInfoBox.Text = line ?? output;
        if (copy && RelayInfoBox.Text.Trim().Length > 0)
        {
            try
            {
                Clipboard.SetText(RelayInfoBox.Text.Trim());
                SetStatus("Команда скопирована в буфер обмена.");
            }
            catch (Exception ex) { SetStatus($"Не удалось скопировать: {ex.Message}"); }
        }
    }

    // ────────────────────────────────────────────── Журнал

    private void OnLogCopyClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(LogBox.Text);
            SetStatus("Журнал скопирован в буфер обмена.");
        }
        catch (Exception ex) { SetStatus($"Не удалось скопировать: {ex.Message}"); }
    }

    private void OnLogClearClick(object sender, RoutedEventArgs e) => LogBox.Text = "";

    private void OnLogClientTailClick(object sender, RoutedEventArgs e) =>
        AppendLog("─── хвост лога маршрутизации (sing-box) ───\n" + RoutingCli.ClientLogTail(40));

    private void OnLogRelayTailClick(object sender, RoutedEventArgs e) =>
        AppendLog("─── хвост лога relay (sing-box) ───\n" + RoutingCli.RelayLogTail(40));

    // ────────────────────────────────────────────── Обновления

    /// <summary>Форматирует текст бейджа версии в строке заголовка.</summary>
    internal static string FormatVersionBadgeText(string installedVersion, ReleaseVersion? availableUpdate) =>
        availableUpdate is { } next ? $"Доступна v{next}" : $"v{installedVersion}";

    /// <summary>Форматирует всплывающую подсказку для бейджа версии в заголовке.</summary>
    internal static string FormatVersionBadgeTooltip(string installedVersion, ReleaseVersion? availableUpdate) =>
        availableUpdate is { } next
            ? $"Установлена v{installedVersion}. Доступна v{next} — нажмите, чтобы обновить"
            : "Нажмите, чтобы проверить обновления приложения";

    /// <summary>Форматирует пункт меню трея для проверки и установки обновлений.</summary>
    internal static string FormatTrayUpdateLabel(ReleaseVersion? availableUpdate) =>
        availableUpdate is { } next
            ? $"Установить обновление (v{next})"
            : "Проверить обновления";

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private void ApplyVersionBadge(ReleaseVersion? availableUpdate)
    {
        var installed = AppVersion.Informational;
        VersionButton.Content = FormatVersionBadgeText(installed, availableUpdate);
        VersionButton.ToolTip = FormatVersionBadgeTooltip(installed, availableUpdate);
        if (availableUpdate.HasValue)
        {
            VersionButton.Background = UpdateBadgeBackgroundBrush;
            VersionButton.BorderBrush = UpdateBadgeBorderBrush;
            VersionButton.Foreground = UpdateBadgeForegroundBrush;
            VersionButton.FontWeight = FontWeights.SemiBold;
        }
        else
        {
            VersionButton.ClearValue(BackgroundProperty);
            VersionButton.ClearValue(BorderBrushProperty);
            VersionButton.ClearValue(ForegroundProperty);
            VersionButton.ClearValue(FontWeightProperty);
        }
        _tray.SetUpdateState(FormatTrayUpdateLabel(availableUpdate), enabled: true);
    }

    private async Task CheckForUpdatesOnStartupAsync()
    {
        if (!AppVersion.CanSelfUpdate(Environment.ProcessPath)) return;
        try
        {
            var report = await AppUpdater.CheckAsync();
            if (_closed || _manualUpdateChecked) return;
            var available = report.Status == SelfUpdateStatus.UpdateAvailable ? report.Release : (ReleaseVersion?)null;
            ApplyVersionBadge(available);
        }
        catch
        {
            // Фоновая проверка при запуске не должна мешать запуску без сети или при временной ошибке GitHub.
        }
    }

    private async Task UpdateCheckAsync()
    {
        if (_busy) return;
        _manualUpdateChecked = true;
        if (!AppVersion.CanSelfUpdate(Environment.ProcessPath))
        {
            SetStatus("Обновление доступно только для установленной копии (не из bin/).");
            return;
        }
        SetBusy(true);
        SetStatus("Проверка обновлений…");
        try
        {
            var report = await AppUpdater.CheckAsync();
            var available = report.Status == SelfUpdateStatus.UpdateAvailable ? report.Release : (ReleaseVersion?)null;
            ApplyVersionBadge(available);

            if (report.Status == SelfUpdateStatus.AlreadyCurrent)
            {
                SetStatus($"Уже установлена актуальная версия: v{report.Installed}");
                return;
            }
            if (!report.DesktopRuntimeInstalled)
            {
                ShowMissingRuntimePrompt(DotNetRuntimeChecker.RequiredMajor, report);
                return;
            }
            if (!DarkMessageDialog.Confirm(
                    this,
                    $"Доступно обновление v{report.Installed} → v{report.Release}. Установить?",
                    AppDialogKind.Question,
                    confirmText: "Установить",
                    cancelText: "Позже"))
            {
                SetStatus($"Доступно обновление v{report.Release} — нажмите на версию в заголовке для установки.");
                return;
            }
            var applied = await AppUpdater.ApplyInProcessAsync((recv, total) =>
                Dispatcher.Invoke(() => SetStatus($"Загрузка обновления: {recv / 1048576.0:0.0}/{(total ?? recv) / 1048576.0:0.0} MB")));
            AppendLog($"Обновление установлено: {applied.Tag}. Перезапуск.");
            SetStatus($"Установлено {applied.Tag}. Перезапуск…");
            RestartFromTray();
            return;
        }
        catch (MissingDesktopRuntimeException ex)
        {
            ShowMissingRuntimePrompt(ex.RequiredMajor, null);
        }
        catch (Exception ex)
        {
            AppendLog($"Ошибка обновления: {ex.Message}");
            SetStatus($"Ошибка обновления: {ex.Message}");
        }
        finally { SetBusy(false); }
    }

    private void ShowMissingRuntimePrompt(int major, SelfUpdateReport? report)
    {
        var winget = DotNetRuntimeChecker.WingetPackageId(major);
        var url = DotNetRuntimeChecker.DownloadUrl(major);
        var header = report is null
            ? $"Обновление требует .NET {major} Desktop Runtime ({DotNetRuntimeChecker.DesktopFrameworkName} {major}.x), но он не найден на этом ПК."
            : $"Доступно обновление {report.Installed} → {report.Release}, но на этом ПК не найден .NET {major} Desktop Runtime ({DotNetRuntimeChecker.DesktopFrameworkName} {major}.x).";
        AppendLog($"Обновление остановлено: не найден .NET {major} Desktop Runtime. Установка: winget install {winget} или {url}");
        SetStatus($"Нужен .NET {major} Desktop Runtime — установите его перед обновлением.");
        if (DarkMessageDialog.Confirm(
                this,
                $"{header}\n\nБез него обновлённая версия не запустится.\n\nОткрыть страницу загрузки .NET {major} Desktop Runtime?\n(Команда для терминала: winget install {winget})",
                AppDialogKind.Warning,
                confirmText: "Открыть сайт",
                cancelText: "Отмена"))
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception ex) { AppendLog($"Не удалось открыть браузер: {ex.Message}"); }
        }
    }

    // ────────────────────────────────────────────── Состояние

    private async Task<bool> RefreshAllAsync()
    {
        var version = Interlocked.Increment(ref _relaySnapshotVersion);
        Interlocked.Increment(ref _activeRefreshAllCount);
        try
        {
            return await RefreshAllCoreAsync(version);
        }
        finally
        {
            Interlocked.Decrement(ref _activeRefreshAllCount);
        }
    }

    private async Task<bool> RefreshAllCoreAsync(long relayVersion)
    {
        try
        {
            var snap = await Task.Run(() =>
            {
                var cfg = _store.Load();
                cfg.Phone ??= new PhoneSettings();
                var route = RoutingCli.ClientStatus();
                var phone = PhoneBridgeService.GetStatus();
                var relay = RoutingCli.RelayStatusSnapshot();
                var proxy = XeonProxyService.GetState();
                var listen = RoutingCli.ResolveRelayListenAddress(cfg.Relay);
                var clients = RoutingCli.GetConnectedClients(listen, cfg.Relay.Port);
                return (cfg, route, phone, relay, proxy, listen, clients,
                    ip: TailscaleService.GetTailscaleIp4(),
                    prefs: TailscaleService.GetPrefs(),
                    admin: TailscaleService.IsAdmin());
            });

            _cfg = snap.cfg;
            _configWatcher.MarkSynced();

            MachineLabel.Text = $"ПК: {Environment.MachineName}";
            IpLabel.Text = $"Tailscale IP: {snap.ip ?? "—"}";
            AdminLabel.Text = snap.admin ? "Администратор" : "Обычные права";
            AdminPill.Background = snap.admin
                ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1B, 0x33, 0x2A))
                : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3D, 0x32, 0x1B));
            AdminLabel.Foreground = snap.admin
                ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x61, 0xE8, 0xBA))
                : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0xD1, 0x66));
            AdminRestartButton.Visibility = snap.admin ? Visibility.Collapsed : Visibility.Visible;

            // Профиль и маршрутизация
            var profile = _cfg.FindActiveOrOnly();
            var running = snap.route.Running;
            RouteStateLabel.Text = running ? "Включена" : "Выключена";
            RouteDetailLabel.Text = profile == null
                ? "Профиль не выбран"
                : $"{profile.Name} → {profile.Node}:{profile.Port}, {RoutingCli.ModeName(profile)}";
            RouteToggle.IsChecked = running;
            RoutePowerLabel.Text = running
                ? $"Маршрутизация включена (sing-box pid {snap.route.Pid})"
                : "Маршрутизация выключена";
            RoutePowerButton.Content = running ? "Выключить маршрутизацию" : "Включить маршрутизацию";
            if (RoutingCli.IsSystemProxySuspended())
                RouteDetailLabel.Text += " · системный прокси Windows временно отключён";

            // Мост через телефон
            PhoneToggle.IsChecked = snap.phone.Active;
            PhoneStateLabel.Text = snap.phone.Active
                ? (snap.phone.ActiveMode == PhoneBridgeMode.Tun ? "Включён (TUN)" : "Включён (Прокси)")
                : "Выключен";
            PhoneDetailLabel.Text = snap.phone.Active
                ? $"{snap.phone.PhoneIp}:{snap.phone.Port}" +
                  (snap.phone.ActiveMode == PhoneBridgeMode.Tun ? $" · {SingBoxConfigBuilder.PhoneTunInterfaceName}" : " · системный прокси")
                : snap.phone.Gateway != null
                    ? $"Шлюз {snap.phone.Gateway.GatewayIp} ({snap.phone.Gateway.Kind}: {snap.phone.Gateway.InterfaceName})"
                    : "Шлюз телефона не обнаружен";

            // Exit-node
            var exitIp = snap.prefs?.ExitNodeIP ?? "";
            var hasExit = exitIp.Length > 0;
            ExitStateLabel.Text = hasExit ? "Подключён" : "Не подключён";
            ExitDetailLabel.Text = hasExit ? $"Весь трафик через {exitIp}" : "Трафик идёт напрямую";
            ExitOffButton.IsEnabled = hasExit;

            // Прокси
            ProxyToggle.IsChecked = snap.proxy.Enabled;
            ProxyStateLabel.Text = snap.proxy.Enabled ? "Включён" : "Выключен";
            ProxyDetailLabel.Text = snap.proxy.Enabled
                ? $"Системный прокси Windows → {snap.proxy.Server}"
                : "Системный прокси Windows выключен";

            // Relay — не затираем более свежее автообновление, если оно уже завершилось позже старта RefreshAllAsync
            if (!_closed && relayVersion == Volatile.Read(ref _relaySnapshotVersion))
                ApplyRelaySnapshot(snap.relay, snap.listen, _cfg.Relay, snap.clients);

            FillRoutingTab();
            FillPhoneTab(snap.phone);
            FillRelayTab();
            LoadExitNodesFromCache(snap.prefs);
            _preferTailscaleTraffic = hasExit || snap.relay.Running || snap.proxy.Enabled;
            UpdateHero(snap.route, snap.phone, profile, exitIp, snap.proxy);
            UpdateTray(snap.route, snap.phone, snap.proxy, hasExit, snap.relay);
            UpdateSpeedPill();
            return true;
        }
        catch (Exception ex)
        {
            SetStatus($"Ошибка обновления состояния: {ex.Message}");
            return false;
        }
    }

    private void UpdateHero(RunnerStatus route, PhoneStatusSnapshot phone, RouteProfile? profile, string exitIp, ProxyState proxy)
    {
        if (phone.Active)
        {
            HeroTitle.Text = phone.ActiveMode == PhoneBridgeMode.Tun
                ? $"Через телефон (TUN) → {phone.PhoneIp}:{phone.Port}"
                : $"Через прокси телефона ({phone.PhoneIp}:{phone.Port})";
            HeroDetail.Text = phone.ActiveMode == PhoneBridgeMode.Tun
                ? "Весь трафик ПК идёт через VPN телефона (Happ Allow LAN). Tailscale и локальная сеть — напрямую."
                : "Системный прокси Windows направляет трафик через Happ на телефоне.";
        }
        else if (route.Running && profile != null)
        {
            HeroTitle.Text = $"Через узел «{profile.Name}» ({profile.Node}:{profile.Port})";
            var enabledPresets = _cfg.Presets.Where(x => x.Enabled).Select(x => x.Name).ToList();
            var presetNote = enabledPresets.Count > 0 ? $", наборы: {string.Join(", ", enabledPresets)}" : "";
            HeroDetail.Text = profile.AllTraffic
                ? $"Весь трафик идёт через этот узел. Исключений: приложений {profile.BypassApps.Count}, адресов {profile.BypassHosts.Count}."
                : $"Только выбранные программы ({profile.Apps.Count}), адреса ({profile.Hosts.Count}){presetNote}.";
        }
        else if (exitIp.Length > 0)
        {
            var host = _exitNodes.FirstOrDefault(n => n.TailscaleIP == exitIp)?.HostName;
            HeroTitle.Text = $"Через exit-node {(string.IsNullOrWhiteSpace(host) ? exitIp : $"{host} ({exitIp})")}";
            HeroDetail.Text = "Весь трафик Tailscale идёт через выбранный узел Tailnet.";
        }
        else if (proxy.Enabled)
        {
            var isLocal = proxy.Server.StartsWith("127.", StringComparison.Ordinal) ||
                          proxy.Server.StartsWith("localhost", StringComparison.OrdinalIgnoreCase);
            HeroTitle.Text = isLocal
                ? $"Через прокси Happ ({proxy.Server})"
                : $"Через прокси Xeon ({proxy.Server})";
            HeroDetail.Text = "Системный прокси Windows направляет трафик через этот прокси.";
        }
        else
        {
            HeroTitle.Text = "Напрямую — без узлов и прокси";
            HeroDetail.Text = "Маршрутизация, мост телефона, exit-node и системный прокси выключены.";
        }
    }

    private void UpdateTray(RunnerStatus route, PhoneStatusSnapshot phone, ProxyState proxy, bool hasExit, RunnerStatus relay)
    {
        var routed = route.Running || phone.Active || proxy.Enabled || hasExit;
        var state = routed ? TrayVisualState.Routed : relay.Running ? TrayVisualState.RelayOnly : TrayVisualState.Direct;
        var summary = phone.Active
            ? "через телефон"
            : route.Running
                ? "маршрутизация включена"
                : hasExit
                    ? "exit-node подключён"
                    : proxy.Enabled
                        ? "прокси Xeon включён"
                        : relay.Running
                            ? "relay работает"
                            : "прямой выход";
        _tray.UpdateState(state, summary, route.Running, phone.Active, proxy.Enabled, hasExit, _busy);
    }

    private void FillPhoneTab(PhoneStatusSnapshot status)
    {
        _cfg.Phone ??= new PhoneSettings();
        PhoneIpBox.Text = _cfg.Phone.PhoneIp;
        PhoneSocksPortBox.Text = _cfg.Phone.SocksPort.ToString();
        PhoneHttpPortBox.Text = _cfg.Phone.HttpPort.ToString();
        PhoneDnsBox.Text = _cfg.Phone.DnsServer;
        PhoneModeTunRadio.IsChecked = _cfg.Phone.Mode == PhoneBridgeMode.Tun;
        PhoneModeProxyRadio.IsChecked = _cfg.Phone.Mode == PhoneBridgeMode.Proxy;
        PhoneStopHappCheck.IsChecked = _cfg.Phone.StopLocalHapp;
        PhoneRouteTsCheck.IsChecked = _cfg.Phone.RouteTailscaleViaPhone;

        PhoneTabStateLabel.Text = status.Active
            ? (status.ActiveMode == PhoneBridgeMode.Tun
                ? $"Мост включён: TUN ({SingBoxConfigBuilder.PhoneTunInterfaceName}, pid {status.TunPid}) → {status.PhoneIp}:{status.Port}"
                : $"Мост включён: системный прокси → {status.PhoneIp}:{status.Port}")
            : "Мост выключен";
        PhonePowerButton.Content = status.Active ? "Выключить" : "Включить";
        PhoneGatewayLabel.Text = status.Gateway != null
            ? $"Обнаруженный шлюз: {status.Gateway.GatewayIp} ({status.Gateway.Kind}: {status.Gateway.InterfaceName}, {status.Gateway.SubnetCidr})"
            : "Шлюз сети не обнаружен — подключи ПК к точке доступа Wi-Fi / USB-модему или укажи IP вручную.";
    }

    private void FillRoutingTab()
    {
        _suppressProfile = true;
        try
        {
            ProfileCombo.Items.Clear();
            foreach (var p in _cfg.Profiles) ProfileCombo.Items.Add(p.Name);
            var active = ActiveProfile();
            if (active != null) ProfileCombo.SelectedItem = active.Name;
            else if (ProfileCombo.Items.Count > 0) ProfileCombo.SelectedIndex = 0;
        }
        finally { _suppressProfile = false; }

        FillExclusions();
        FillPresets();
        var profile = ActiveProfile();
        if (profile == null)
        {
            ProfileInfoLabel.Text = _cfg.Profiles.Count == 0
                ? "Профилей пока нет — нажми «Новый профиль»."
                : "Активный профиль не выбран.";
            return;
        }
        var enabledPresetNames = _cfg.Presets.Where(x => x.Enabled).Select(x => x.Name).ToList();
        var presetSuffix = enabledPresetNames.Count > 0 ? $", наборы: {string.Join(", ", enabledPresetNames)}" : "";
        ProfileInfoLabel.Text = profile.AllTraffic
            ? $"Режим: весь трафик через {profile.Node}:{profile.Port}. Не через узел: приложений {profile.BypassApps.Count}, адресов {profile.BypassHosts.Count}."
            : $"Режим: только выбранные. Программ: {profile.Apps.Count}, адресов: {profile.Hosts.Count}{presetSuffix}. Relay: {profile.Node}:{profile.Port}.";

        _suppressMode = true;
        try
        {
            ModeAllRadio.IsChecked = profile.AllTraffic;
            ModeSelectiveRadio.IsChecked = !profile.AllTraffic;
        }
        finally { _suppressMode = false; }

        SelectiveSection.Visibility = profile.AllTraffic ? Visibility.Collapsed : Visibility.Visible;
        AllSection.Visibility = profile.AllTraffic ? Visibility.Visible : Visibility.Collapsed;

        FillList(AppsList, profile.Apps);
        FillList(HostsList, profile.Hosts);
        FillList(BypassAppsList, profile.BypassApps);
        FillList(BypassHostsList, profile.BypassHosts);
    }

    private static void FillList(ListBox list, List<string> items)
    {
        list.Items.Clear();
        foreach (var item in items) list.Items.Add(item);
    }

    private void FillExclusions()
    {
        _suppressExclusion = true;
        ExclusionList.Children.Clear();
        var muted = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x92, 0x9F, 0xB4));
        foreach (var ex in _cfg.Exclusions)
        {
            var row = new Grid { Margin = new Thickness(0, 4, 0, 4) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var toggle = new CheckBox
            {
                Style = (Style)FindResource("ToggleSwitch"),
                IsChecked = ex.Enabled,
                Tag = ex.Name,
                VerticalAlignment = VerticalAlignment.Center
            };
            toggle.Click += OnExclusionToggle;
            var text = new StackPanel { Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = ex.Name, FontWeight = FontWeights.SemiBold });
            var detail = string.Join(", ", ex.Apps);
            if (ex.UdpPorts.Count > 0)
                detail += (detail.Length > 0 ? " · " : "") + "UDP " + string.Join(", ", ex.UdpPorts);
            text.Children.Add(new TextBlock { Text = detail, Foreground = muted, FontSize = 11, TextWrapping = TextWrapping.Wrap });
            Grid.SetColumn(text, 1);
            row.Children.Add(toggle);
            row.Children.Add(text);
            ExclusionList.Children.Add(row);
        }
        _suppressExclusion = false;
    }

    private async void OnExclusionToggle(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _suppressExclusion || sender is not CheckBox box || box.Tag is not string name) return;
        var enabled = box.IsChecked == true;
        if (!MutateCfg(c =>
        {
            var item = c.FindExclusion(name);
            if (item != null) item.Enabled = enabled;
        })) return;
        SetStatus($"Набор «{name}» {(enabled ? "включён" : "выключен")}.");
        if (!RoutingCli.ClientStatus().Running) return;
        if (!await EnsureAdminAsync("Применение исключений")) return;
        await RunRoutingAsync("route", "on");
        await RefreshAllAsync();
    }

    private void FillPresets()
    {
        _suppressPreset = true;
        PresetList.Children.Clear();
        var muted = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x92, 0x9F, 0xB4));
        foreach (var pr in _cfg.Presets)
        {
            var row = new Grid { Margin = new Thickness(0, 4, 0, 4) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var toggle = new CheckBox
            {
                Style = (Style)FindResource("ToggleSwitch"),
                IsChecked = pr.Enabled,
                Tag = pr.Name,
                VerticalAlignment = VerticalAlignment.Center
            };
            toggle.Click += OnPresetToggle;
            var text = new StackPanel { Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = pr.Name, FontWeight = FontWeights.SemiBold });
            var parts = new List<string>();
            if (pr.Hosts.Count > 0)
            {
                var shown = pr.Hosts.Take(5);
                var more = pr.Hosts.Count > 5 ? $" (+ещё {pr.Hosts.Count - 5})" : "";
                parts.Add(string.Join(", ", shown) + more);
            }
            if (pr.Apps.Count > 0)
                parts.Add(string.Join(", ", pr.Apps));
            text.Children.Add(new TextBlock { Text = string.Join(" · ", parts), Foreground = muted, FontSize = 11, TextWrapping = TextWrapping.Wrap });
            Grid.SetColumn(text, 1);
            row.Children.Add(toggle);
            row.Children.Add(text);
            PresetList.Children.Add(row);
        }
        _suppressPreset = false;
    }

    private async void OnPresetToggle(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _suppressPreset || sender is not CheckBox box || box.Tag is not string name) return;
        var enabled = box.IsChecked == true;
        if (!MutateCfg(c =>
        {
            var item = c.FindPreset(name);
            if (item != null) item.Enabled = enabled;
        })) return;
        FillRoutingTab();
        SetStatus($"Набор «{name}» {(enabled ? "включён" : "выключен")}.");
        if (!RoutingCli.ClientStatus().Running) return;
        if (!await EnsureAdminAsync("Применение набора сайтов")) return;
        await RunRoutingAsync("route", "on");
        await RefreshAllAsync();
    }

    private void FillRelayTab()
    {
        RelayPortBox.Text = _cfg.Relay.Port.ToString();
        RelayUserBox.Text = _cfg.Relay.Username;
        RelayUpstreamBox.Text = _cfg.Relay.Upstream;
    }

    /// <summary>Обновляет только статус Relay и список подключённых клиентов без перезаписи полей ввода.</summary>
    private async Task RefreshRelayStatusAndClientsAsync()
    {
        if (_closed || _busy || _relayRefreshing || Volatile.Read(ref _activeRefreshAllCount) > 0) return;
        if (!ShouldRunRelayAutoRefresh(_initialized, IsVisible, WindowState, TabRelay.IsChecked == true)) return;

        _relayRefreshing = true;
        var version = Interlocked.Increment(ref _relaySnapshotVersion);
        try
        {
            var snap = await Task.Run(() =>
            {
                var cfg = _store.Load();
                var relay = RoutingCli.RelayStatusSnapshot();
                var listen = RoutingCli.ResolveRelayListenAddress(cfg.Relay);
                var clients = RoutingCli.GetConnectedClients(listen, cfg.Relay.Port);
                return (cfg.Relay, relay, listen, clients);
            });

            if (!_closed && version == Volatile.Read(ref _relaySnapshotVersion))
                ApplyRelaySnapshot(snap.relay, snap.listen, snap.Relay, snap.clients);
        }
        catch
        {
            // Фоновый опрос не должен ронять UI при временной ошибке чтения конфигурации или процесса.
        }
        finally
        {
            _relayRefreshing = false;
        }
    }

    private void SyncRelayAutoRefreshTimer()
    {
        if (!_initialized || _closed) return;
        var shouldRun = ShouldRunRelayAutoRefresh(_initialized, IsVisible, WindowState, TabRelay.IsChecked == true);
        if (shouldRun && !_relayRefreshTimer.IsEnabled)
            _relayRefreshTimer.Start();
        else if (!shouldRun && _relayRefreshTimer.IsEnabled)
            _relayRefreshTimer.Stop();
    }

    /// <summary>Определяет, должен ли быть активен периодический авто-опрос подключённых к Relay клиентов.</summary>
    public static bool ShouldRunRelayAutoRefresh(bool initialized, bool isVisible, WindowState windowState, bool isRelayTabActive) =>
        initialized && isVisible && windowState != WindowState.Minimized && isRelayTabActive;

    /// <summary>Форматирует строку статуса процесса Relay.</summary>
    public static string FormatRelayStatus(RunnerStatus relay) =>
        relay.Running ? $"Relay работает (pid {relay.Pid})" : "Relay остановлен";

    /// <summary>Форматирует строку адреса прослушивания и апстрима Relay.</summary>
    public static string FormatRelayListenSummary(string? listenIp, RelaySettings settings)
    {
        var upstream = string.IsNullOrWhiteSpace(settings.Upstream) ? "direct" : settings.Upstream;
        return $"Слушает: {listenIp ?? "?"}:{settings.Port}, апстрим: {upstream}";
    }

    /// <summary>Форматирует список подключённых клиентов Relay в отображаемые строки.</summary>
    public static IReadOnlyList<string> FormatRelayClientItems(IReadOnlyList<RoutingCli.RelayClient> clients)
    {
        var items = new string[clients.Count];
        for (var i = 0; i < clients.Count; i++)
        {
            var c = clients[i];
            items[i] = $"{c.Name}  —  {c.Ip}   ·   {c.Connections} соед.";
        }
        return items;
    }

    private void ApplyRelaySnapshot(
        RunnerStatus relay,
        string? listen,
        RelaySettings settings,
        IReadOnlyList<RoutingCli.RelayClient> clients)
    {
        RelayStatusLabel.Text = FormatRelayStatus(relay);
        RelayListenLabel.Text = FormatRelayListenSummary(listen, settings);
        FillRelayClients(clients);
    }

    /// <summary>Синхронизирует элементы списка построчно, возвращая true, если содержимое изменилось.</summary>
    public static bool SyncItems(System.Collections.IList target, IReadOnlyList<string> lines)
    {
        var changed = false;
        for (var i = 0; i < lines.Count; i++)
        {
            if (i < target.Count)
            {
                if (!Equals(target[i], lines[i]))
                {
                    target[i] = lines[i];
                    changed = true;
                }
            }
            else
            {
                target.Add(lines[i]);
                changed = true;
            }
        }
        while (target.Count > lines.Count)
        {
            target.RemoveAt(target.Count - 1);
            changed = true;
        }
        return changed;
    }

    private void FillRelayClients(IReadOnlyList<RoutingCli.RelayClient> clients)
    {
        var lines = FormatRelayClientItems(clients);
        // Точечно синхронизируем элементы вместо Clear()+Add(), чтобы при авто-опросе не мигал список и не сбрасывалось выделение.
        SyncItems(RelayClientsList.Items, lines);

        var empty = lines.Count == 0;
        RelayClientsList.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        RelayClientsEmpty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        RelayClientsEmpty.Text = "Никто не подключён";
    }

    private void LoadExitNodesFromCache(TailscalePrefs? prefs)
    {
        ExitNodesCombo.Items.Clear();
        foreach (var n in _exitNodes)
        {
            var loc = string.IsNullOrWhiteSpace(n.Location) ? "" : $", {n.Location}";
            ExitNodesCombo.Items.Add($"{n.HostName} — {n.TailscaleIP}{loc}, {(n.Online ? "online" : "offline")}");
        }
        if (_exitNodes.Count == 0)
        {
            ExitNodesCombo.Items.Add("Узлы не найдены — нажми «Обновить список»");
            ExitNodesCombo.SelectedIndex = 0;
            ExitNodesCombo.IsEnabled = false;
            return;
        }
        ExitNodesCombo.IsEnabled = true;
        var idx = _exitNodes.FindIndex(n => n.TailscaleIP == (prefs?.ExitNodeIP ?? ""));
        ExitNodesCombo.SelectedIndex = idx >= 0 ? idx : 0;
    }

    private async Task LoadExitNodesAsync()
    {
        SetBusy(true);
        ExitStatusLabel.Text = "Загружаю список exit-node…";
        try
        {
            _exitNodes = await Task.Run(() => TailscaleService.GetExitNodes());
            var prefs = await Task.Run(() => TailscaleService.GetPrefs());
            LoadExitNodesFromCache(prefs);
            ExitStatusLabel.Text = _exitNodes.Count == 0
                ? "Узлы exit-node не найдены. Проверь 'tailscale exit-node list' и статус сети."
                : $"Найдено узлов: {_exitNodes.Count}.";
        }
        finally { SetBusy(false); }
    }

    // ────────────────────────────────────────────── Инфраструктура

    private RouteProfile? ActiveProfile() => _cfg.Find(_cfg.Active) ?? (_cfg.Profiles.Count == 1 ? _cfg.Profiles[0] : null);

    private bool MutateCfg(Action<RoutingConfig> edit)
    {
        try
        {
            _cfg = _store.Update(edit);
            _configWatcher.MarkSynced();
            return true;
        }
        catch (Exception ex)
        {
            SetStatus($"Не удалось сохранить настройки: {ex.Message}");
            return false;
        }
    }

    private void OnExternalConfigChanged() => Dispatcher.BeginInvoke(() =>
    {
        if (_busy) return;
        ReloadConfigFromDisk(notifyUser: true);
    });

    private void ReloadConfigFromDisk(bool notifyUser = false)
    {
        try
        {
            var fresh = _store.Load();
            fresh.Phone ??= new PhoneSettings();
            _cfg = fresh;
            _configWatcher.MarkSynced();

            var profile = _cfg.FindActiveOrOnly();
            RouteDetailLabel.Text = profile == null
                ? "Профиль не выбран"
                : $"{profile.Name} → {profile.Node}:{profile.Port}, {RoutingCli.ModeName(profile)}";
            if (RoutingCli.IsSystemProxySuspended())
                RouteDetailLabel.Text += " · системный прокси Windows временно отключён";

            FillRoutingTab();
            FillRelayTab();
            if (notifyUser)
            {
                SetStatus("Настройки обновлены из routing.json.");
                AppendLog("Конфиг routing.json изменён извне — интерфейс обновлён.");
            }
        }
        catch (Exception ex)
        {
            if (notifyUser) AppendLog($"Не удалось перечитать routing.json: {ex.Message}");
        }
    }

    private async Task<(int Code, string Output)> RunRoutingAsync(params string[] args)
    {
        SetBusy(true);
        try
        {
            var sw = new StringWriter();
            var cli = new RoutingCli(output: sw, error: sw);
            var code = await cli.RunAsync(args);
            var text = sw.ToString().Trim();
            AppendLog($"> {string.Join(' ', args)}\n{(text.Length > 0 ? text : "(нет вывода)")}");
            return (code, text);
        }
        catch (Exception ex)
        {
            AppendLog($"Ошибка: {ex.Message}");
            return (-1, ex.Message);
        }
        finally { SetBusy(false); }
    }

    private async Task RunRoutingAndRefreshAsync(params string[] args)
    {
        var (code, output) = await RunRoutingAsync(args);
        SetStatus(code == 0
            ? (output.Split('\n').FirstOrDefault(l => l.Trim().Length > 0) ?? "Готово.")
            : "Ошибка — смотри журнал.");
        await RefreshAllAsync();
    }

    private async Task RunTailscaleAsync(string tailscaleArgs)
    {
        var result = await Task.Run(() => TailscaleService.RunTailscale(tailscaleArgs, 10000));
        AppendLog($"> tailscale {tailscaleArgs}\n{(result.Ok ? (result.Output.Trim().Length > 0 ? result.Output.Trim() : "OK") : result.Error.Trim())}");
    }

    private async Task<bool> EnsureAdminAsync(string action)
    {
        if (TailscaleService.IsAdmin()) return true;
        if (DarkMessageDialog.Confirm(
                this,
                $"{action} требует права Администратора.\nПерезапустить приложение от Администратора?",
                AppDialogKind.Warning,
                confirmText: "Перезапустить",
                cancelText: "Отмена"))
            ((App)Application.Current).RestartApplication(asAdmin: true, startInTray: false);
        return false;
    }

    private async Task CheckIpAsync()
    {
        SetBusy(true);
        try
        {
            var state = XeonProxyService.GetState();
            var direct = await XeonProxyService.CheckEgressAsync(new ProxyState(false, "", ""), 6);
            var viaProxy = state.Enabled
                ? await XeonProxyService.CheckEgressMultiAsync(state, 6)
                : [];

            var text = FormatEgressBoth(direct, viaProxy);
            _egress = direct ?? (viaProxy.Count > 0 ? viaProxy[0] : null);
            HeroIpLine.Text = text;
            AppendLog(text);
        }
        finally { SetBusy(false); }
    }

    /// <summary>Показывает оба выхода двумя строками: напрямую и через системный прокси.</summary>
    private static string FormatEgressBoth(EgressInfo? direct, IReadOnlyList<EgressInfo> viaProxy)
    {
        var proxied = viaProxy.Where(e => !string.IsNullOrWhiteSpace(e.Ip)).ToList();
        if (direct == null && proxied.Count == 0) return "Внешний IP: не удалось проверить";
        if (proxied.Count == 0) return $"Внешний IP: {FormatEgress("", direct).Trim()} (напрямую)";

        var viaText = string.Join(" / ", proxied.Select(e => FormatEgress("", e).Trim()));
        if (direct == null) return $"Внешний IP через прокси: {viaText}";

        var same = proxied.Count == 1 && proxied[0].Ip == direct.Ip;
        return $"Напрямую: {FormatEgress("", direct).Trim()}\nЧерез прокси: {(same ? "то же (одинаково)" : viaText)}";
    }

    private static string FormatEgress(string prefix, EgressInfo? egress)
    {
        if (egress == null) return $"{prefix}не удалось проверить";
        var loc = string.Join(", ", new[] { egress.City, egress.Country }.Where(x => !string.IsNullOrWhiteSpace(x)));
        return string.IsNullOrWhiteSpace(loc) ? $"{prefix}{egress.Ip}" : $"{prefix}{egress.Ip} ({loc})";
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        BusyBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetStatus(string text) => StatusText.Text = text;

    private void AppendLog(string text)
    {
        void Append()
        {
            LogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {text}\n");
            if (LogBox.Text.Length > 120_000) LogBox.Text = LogBox.Text[^60_000..];
            LogBox.ScrollToEnd();
        }
        if (Dispatcher.CheckAccess()) Append();
        else Dispatcher.Invoke(Append);
    }
}
