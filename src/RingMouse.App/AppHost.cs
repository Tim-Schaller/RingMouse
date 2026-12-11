using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using RingMouse.Actions;
using RingMouse.App.Battery;
using RingMouse.App.Input;
using RingMouse.App.Logging;
using RingMouse.App.Ring;
using RingMouse.App.Settings;
using RingMouse.App.Tray;
using RingMouse.Core;
using RingMouse.Core.Autostart;
using RingMouse.Core.Config;
using RingMouse.Core.Import;
using RingMouse.Core.Localization;
using RingMouse.Core.Profiles;
using RingMouse.Core.State;
using RingMouse.Core.Update;
using RingMouse.Device;
using RingMouse.HidPlusPlus.Features;
using RingMouse.HidPlusPlus.Transport.Windows;
using RingMouse.Platform;
using RingMouse.Platform.Autostart;
using RingMouse.Platform.Display;
using RingMouse.Platform.Input;
using RingMouse.Platform.Update;
using RingMouse.Platform.Windows;
using static RingMouse.Core.Localization.Lang;

namespace RingMouse.App;

/// <summary>Schnittstelle, über die das Einstellungsfenster auf die laufende App zugreift.</summary>
internal interface ISettingsHost
{
    RingMouseConfig CurrentConfig { get; }
    IReadOnlyList<DeviceSnapshot> Devices { get; }
    AutostartService Autostart { get; }
    void SaveConfig(RingMouseConfig config);

    /// <summary>Gespeicherte config.json sichern; liefert den Pfad der Sicherung (null ohne Datei).</summary>
    string? BackupConfig();
    void OpenConfigFile();
    void OpenLogs();
    void OpenConfigFolder();
    void ReconnectAll();
    Task<int?> SetDpiNowAsync(string deviceKey, int dpi);

    /// <summary>Tasten-Erkennung: nächste gedrückte Maustaste (ohne Aktion) – null bei Zeitablauf/Abbruch.</summary>
    Task<ButtonEvent?> CaptureButtonAsync(Action? armed, CancellationToken ct);

    /// <summary>Ring kurz in Originalgröße am Mauszeiger zeigen (mit den Einstellungen aus dem Fenster).</summary>
    void PreviewRing(RingDefinition ring, RingSettings settings, bool isSubmenu);

    /// <summary>Sauber beenden und neu starten (Einstellungen öffnen sich danach wieder).</summary>
    void Restart();

    /// <summary>
    /// Importierte Teile in die gespeicherte Config übernehmen: prüfen, Sicherung anlegen, speichern.
    /// Liefert den Pfad der Sicherung; wirft eine InvalidDataException, wenn das Ergebnis ungültig wäre.
    /// </summary>
    string? ApplyImport(RingMouseConfig source, ImportParts parts);

    /// <summary>Hintergrund-Updater für Status und manuelle Aktionen; null, wenn Updates aus sind (Dev-Build / kein Schlüssel).</summary>
    Updater? Updater { get; }
}

/// <summary>Composition Root: verdrahtet Config, Geräte, Ring, Aktionen, Tray und Systemereignisse.</summary>
internal sealed class AppHost : ISettingsHost
{
    private readonly Application _app;
    private readonly string[] _args;
    private readonly Dictionary<string, DeviceSnapshot> _devicesByKey = new();
    private AppLogging _logging = null!;
    private Microsoft.Extensions.Logging.ILogger _log = null!;
    private ConfigStore _configStore = null!;
    private StateStore _state = null!;
    private LowLevelInputHooks _hooks = null!;
    private HookCoordinator _hookCoordinator = null!;
    private ActionExecutor _actions = null!;
    private DeviceService _devices = null!;
    private RingController _ring = null!;
    private InputRouter _router = null!;
    private TrayController _tray = null!;
    private BatteryNotifier _battery = null!;
    private Updater? _updater;
    private DispatcherTimer? _optionsPlusTimer;
    private EventWaitHandle? _activateEvent;
    private RegisteredWaitHandle? _activateWait;
    private EventWaitHandle? _exitEvent;
    private RegisteredWaitHandle? _exitWait;
    private SettingsWindow? _settings;
    private RingSetupWindow? _ringSetup;
    private bool _hasRingButton;
    private bool _optionsPlusWarned;
    private int _shutdown;

    public AppHost(Application app, string[] args)
    {
        _app = app;
        _args = args;
        Autostart = new AutostartService();
    }

    public AutostartService Autostart { get; private set; }
    public RingMouseConfig CurrentConfig => _configStore.Current;
    public IReadOnlyList<DeviceSnapshot> Devices => _devicesByKey.Values.ToList();
    private Dispatcher Dispatcher => _app.Dispatcher;

    // UI-Wächter: meldet im Log, wenn der UI-Thread hängt – mit dem Schritt, in dem er zuletzt war
    private volatile string _uiStep = "Start";
    private long _uiPong = Environment.TickCount64;
    private readonly ManualResetEventSlim _uiWatchdogStop = new();

    private void Step(string step) => _uiStep = step;

    private void StartUiWatchdog()
    {
        var thread = new Thread(() =>
        {
            var hung = false;
            while (!_uiWatchdogStop.Wait(5000))
            {
                try
                {
                    Dispatcher.BeginInvoke(DispatcherPriority.Normal, () => Volatile.Write(ref _uiPong, Environment.TickCount64));
                }
                catch
                {
                    return; // Dispatcher beendet
                }
                var silence = Environment.TickCount64 - Volatile.Read(ref _uiPong);
                if (silence > 12_000 && !hung)
                {
                    hung = true;
                    _log.LogError("UI thread not responding for {Seconds} s (step: {Step})", silence / 1000, _uiStep);
                }
                else if (silence <= 12_000 && hung)
                {
                    hung = false;
                    _log.LogWarning("UI thread responding again (was at: {Step})", _uiStep);
                }
            }
        })
        {
            IsBackground = true,
            Name = "RingMouse UI watchdog",
        };
        thread.Start();
    }

    public void Start()
    {
        _logging = new AppLogging();
        _log = _logging.Create("RingMouse");
        StartupTrace.Write("Logger ready");
        // Zugriff auf den Datenordner einschränken (config.json steuert ausführbare Aktionen) – best effort.
        AppDirectorySecurity.Harden(AppPaths.Root, _logging.Create("Security"));
        _logging.VerifyFileOutput();
        StartUiWatchdog();
        _log.LogInformation(
            "RingMouse {Version} starting: {Exe} · user {User} · elevated={Elevated} · uiAccess={UiAccess} · admin account={Admin} · data {Root}",
            typeof(AppHost).Assembly.GetName().Version, Environment.ProcessPath, Environment.UserName, ProcessRights.IsElevated,
            ProcessRights.HasUiAccess, ProcessRights.UserIsAdministrator, AppPaths.Root);
        Autostart = new AutostartService(_logging.Create("Autostart"));

        _configStore = new ConfigStore(AppPaths.ConfigFile, _logging.Create("Config"));
        var load = _configStore.LoadOrCreate();
        _configStore.WriteSchema(AppPaths.SchemaFile);
        var config = _configStore.Current;
        Lang.Apply(config.General.Language);
        _logging.SetLevel(config.General.LogLevel);
        _logging.RawHidEnabled = config.Debug.RawHidLog;

        Step("Create state/hooks/devices");
        _state = new StateStore(AppPaths.StateFile, _logging.Create("State"));
        if (CursorHider.Initialize(AppPaths.CursorMarkerFile))
            _log.LogWarning("Mouse pointer was still hidden after a crash – restored");
        _hooks = new LowLevelInputHooks(_logging.Create("Hooks"));
        _hookCoordinator = new HookCoordinator(_hooks);
        _devices = new DeviceService(new WinHidTransport(), new WinHidDeviceWatcher(), _logging.Create("Device"));
        _actions = new ActionExecutor(_logging.Create("Actions"), new DpiController(_devices), () => Dispatcher.BeginInvoke(ShowSettings));
        _ring = new RingController(Dispatcher, _hookCoordinator, _actions, _logging.Create("Ring"), config);
        _router = new InputRouter(_ring, _actions, _hookCoordinator, _logging.Create("Input"), config);
        Step("Create tray icon");
        // Wirft nicht, wenn die Taskleiste noch nicht bereit ist – das Symbol folgt dann; der Start läuft weiter.
        _tray = new TrayController(ShowSettings, OpenConfigFile, OpenLogs, SetRawLog, ReconnectAll, Exit, _logging.Create("Tray"));
        _tray.RawLogChecked = config.Debug.RawHidLog;
        _tray.Quiet = HasArg("--quiet") || HasArg("--selftest");
        _battery = new BatteryNotifier(_tray, _state, _logging.Create("Battery"));

        _actions.Failed += f => Dispatcher.BeginInvoke(() => _tray.Notify(L("Action not executed", "Aktion nicht ausgeführt"), f.Message, TrayNotice.Warning));
        _router.ElevationBlocked += name => Dispatcher.BeginInvoke(() => _tray.Notify(L("Window with admin rights", "Fenster mit Adminrechten"),
            L($"{name} runs with higher rights. Windows blocks input from RingMouse there (UIPI) – see README \"uiAccess\".",
                $"{name} läuft mit höheren Rechten. Windows blockiert dorthin Eingaben von RingMouse (UIPI) – siehe README \"uiAccess\"."),
            TrayNotice.Warning));

        _devices.ButtonChanged += _router.OnButton;
        _devices.RawXY += _ring.OnRawXY;
        _devices.DeviceChanged += s => Dispatcher.BeginInvoke(() => OnDeviceChanged(s));
        _devices.DeviceRemoved += s => Dispatcher.BeginInvoke(() => OnDeviceRemoved(s));
        _devices.FrameTraced += _logging.WriteRaw;

        Step("Apply config");
        ApplyConfig(config);
        Step("Config watcher");
        _configStore.Changed += c => Dispatcher.BeginInvoke(() => ApplyConfig(c));
        _configStore.LoadFailed += r => Dispatcher.BeginInvoke(() => _tray.Notify(
            L("Config error – previous settings remain active", "Config-Fehler – bisherige Einstellungen bleiben aktiv"),
            r.ErrorMessage ?? string.Join("\n", r.Issues.Where(i => i.Severity == IssueSeverity.Error).Take(3)), TrayNotice.Warning));
        _configStore.StartWatching();
        if (!load.Success)
        {
            var message = load.ErrorMessage ?? string.Join("\n", load.Issues.Where(i => i.Severity == IssueSeverity.Error).Take(3));
            _log.LogError("config.json is invalid – starting with the default config (file left unchanged): {Error}", message);
            _tray.Notify(L("config.json is invalid", "config.json fehlerhaft"),
                L($"Using the default config.\n{message}", $"Es wird die Standard-Config verwendet.\n{message}"), TrayNotice.Error);
        }

        Step("Subscribe to system events");
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        Step("Single-instance signals");
        ListenForSecondInstance();

        Step("Start device service");
        _devices.Start();
        Step("Warm up ring");
        _ring.Warmup();
        Step("Update tray");
        UpdateTray();

        Step("Options+ check");
        _optionsPlusTimer = new DispatcherTimer(TimeSpan.FromSeconds(60), DispatcherPriority.Background, (_, _) => CheckOptionsPlus(), Dispatcher);
        _optionsPlusTimer.Start();
        CheckOptionsPlus();

        if (!_state.State.FirstRunCompleted)
        {
            _state.State.FirstRunCompleted = true;
            _state.Save();
            _tray.Notify(L("RingMouse is running", "RingMouse läuft"),
                L("You'll find settings and the battery level in the tray icon.", "Einstellungen und Akkustand findest du im Tray-Symbol."),
                TrayNotice.Info);
        }
        Step("Updates");
        StartUpdater((typeof(AppHost).Assembly.GetName().Version ?? new Version(0, 0, 0)).ToString(3));
        RepairAutostart();

        if (HasArg("--settings")) ShowSettings();
        if (HasArg("--selftest")) _ = RunSelfTestAsync();
        Step("running");
        _log.LogInformation("Startup complete");
        StartupTrace.Write("Startup complete");
    }

    private bool HasArg(string name) => _args.Contains(name, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// "--selftest": prüft den echten Pfad ohne Tastendruck – Gerät konfiguriert, Ring öffnet an der Mausposition,
    /// Vordergrundfenster behält den Fokus, Ring schließt beim Loslassen in der Mitte; danach sauberes Beenden.
    /// </summary>
    private async Task RunSelfTestAsync()
    {
        _log.LogInformation("SELFTEST: Start");
        _actions.DryRun = true; // bewegt der Benutzer währenddessen die Maus, darf keine Aktion (z.B. Sperren) auslösen
        for (var i = 0; i < 150 && !_devicesByKey.Values.Any(d => d.State == DeviceState.Ready); i++) await Task.Delay(100);
        var device = _devicesByKey.Values.FirstOrDefault(d => d.State == DeviceState.Ready);
        _log.LogInformation("SELFTEST: device {Name} ready={Ready}, diverted [{Diverted}], battery {Battery} %",
            device?.Name ?? "–", device is not null, device is null ? "" : string.Join(", ", device.DivertedControls.Select(ControlIds.Format)),
            device?.Battery?.EffectivePercent);

        var ringControls = new ProfileResolver(_configStore.Current).RingControls();
        var cid = device?.DivertedControls.FirstOrDefault(ringControls.Contains) ?? 0;
        if (cid == 0) cid = ringControls.FirstOrDefault();
        if (cid == 0)
        {
            _log.LogWarning("SELFTEST: no button opens a ring – end");
            Exit();
            return;
        }
        var before = ForegroundWindow.Capture();
        var cursor = RingMouse.Platform.Display.Monitors.CursorPosition();
        _router.OnButton(new ButtonEvent("selftest", cid, true, Stopwatch.GetTimestamp()));
        await Task.Delay(900);
        var during = ForegroundWindow.Capture();
        _log.LogInformation("SELFTEST: ring visible={Visible}, focus unchanged={Same} (before {Before}, now {Now})",
            _ring.Window.IsVisible, before.Handle == during.Handle, before.ProcessName, during.ProcessName);

        // Zeiger exakt in die Ringmitte und sofort loslassen, damit Mausbewegungen während des Tests nichts auswählen
        var center = _ring.CenterPx;
        RingMouse.Platform.Display.Monitors.SetCursorPosition((int)Math.Round(center.X), (int)Math.Round(center.Y));
        _router.OnButton(new ButtonEvent("selftest", cid, false, Stopwatch.GetTimestamp()));
        await Task.Delay(400);
        _log.LogInformation("SELFTEST: after release in the center visible={Visible} (expected: false), ring {State}",
            _ring.Window.IsVisible, _ring.DiagnosticState);
        RingMouse.Platform.Display.Monitors.SetCursorPosition(cursor.X, cursor.Y);
        _log.LogInformation("SELFTEST: end – exiting RingMouse");
        Exit();
    }

    private void ApplyConfig(RingMouseConfig config)
    {
        _logging.SetLevel(config.General.LogLevel);
        _logging.RawHidEnabled = config.Debug.RawHidLog;
        _tray.RawLogChecked = config.Debug.RawHidLog;

        var resolver = new ProfileResolver(config);
        _router.Update(resolver, config);
        _ring.Update(config);
        _battery.Update(config);

        var divert = resolver.ControlsToDivert();
        var ringControls = resolver.RingControls();
        _hasRingButton = ringControls.Count > 0;
        var rawXY = config.Ring.UseRawXY == RawXYUsage.Off ? new HashSet<ushort>() : ringControls;
        BatteryVoltageCurve? curve = null;
        if (config.Battery.VoltageCurve is { Count: >= 2 } points)
            curve = new BatteryVoltageCurve(points.Select(p => (p.Mv, p.Percent)));

        _devices.UpdateConfiguration(new DeviceConfiguration
        {
            DivertControls = divert,
            RawXYControls = rawXY,
            DisableAnalytics = config.General.DisableAnalyticsReporting,
            ClearForeignDiversions = true,
            BatteryPollInterval = TimeSpan.FromMinutes(Math.Clamp(config.Battery.PollMinutes, 1, 1440)),
            VoltageCurve = curve,
            SettingsFor = (name, pid, unit) => DeviceMatching.Resolve(config, name, pid, unit),
        });

        foreach (var issue in _configStore.CurrentIssues) _log.LogWarning("Config: {Issue}", issue);
        _log.LogInformation("Config applied: diverted [{Divert}], Raw-XY [{RawXY}], double-click + hold [{DoubleClick}], {Profiles} profile(s), ring mode {Mode}",
            string.Join(", ", divert.Select(ControlIds.Format)), string.Join(", ", rawXY.Select(ControlIds.Format)),
            string.Join(", ", resolver.DoubleClickControls().Order().Select(ControlIds.Format)), config.Profiles.Count, config.Ring.Mode);

        UpdateTray();
        CheckOptionsPlus();
        SyncStartMenuShortcut(config.General.StartMenuShortcut);
        _settings?.OnExternalConfigChanged(config);
    }

    /// <summary>
    /// Autostart, der ins Leere zeigt (Exe verschoben oder gelöscht), auf diese Exe umbiegen: Ein Run-Eintrag wird still
    /// korrigiert. Eine Aufgabe ließe sich nur per UAC neu anlegen – bis dahin übernimmt ein Run-Eintrag, und eine
    /// Meldung sagt, wie die Aufgabe wiederhergestellt wird. Ein Autostart auf eine andere vorhandene Kopie bleibt.
    /// </summary>
    private void RepairAutostart()
    {
        if (Environment.ProcessPath is not { } exe) return;
        Task.Run(() =>
        {
            try
            {
                var registration = Autostart.Inspect(exe);
                if (registration.State == AutostartTargetState.OtherCopy)
                    _log.LogInformation("Autostart starts another copy: {Exe}", registration.Exe);
                if (registration.State != AutostartTargetState.Missing) return;

                Autostart.SetRunEntry(exe);
                if (registration.Mode == AutostartMode.Run)
                {
                    _log.LogInformation("Autostart pointed to a missing file ({Old}) – the Run entry now starts {Exe}", registration.Exe, exe);
                    return;
                }
                _log.LogWarning("Autostart task starts a missing file ({Old}) – added a Run entry for {Exe} until the task is set up again",
                    registration.Exe, exe);
                Dispatcher.BeginInvoke(() => _tray.Notify(L("Autostart repaired", "Autostart repariert"),
                    L("The scheduled task pointed to a file that no longer exists. RingMouse now starts via the Run entry. " +
                      "To also start on unlock: Settings → General → \"Set up autostart now\".",
                      "Die Aufgabe zeigte auf eine Datei, die es nicht mehr gibt. RingMouse startet jetzt über den Run-Eintrag. " +
                      "Für den Start auch beim Entsperren: Einstellungen → Allgemein → „Autostart jetzt einrichten“."),
                    TrayNotice.Warning));
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Autostart check failed");
            }
        });
    }

    private readonly Lock _shortcutLock = new();
    private bool? _startMenuShortcut;

    /// <summary>Startmenü-Verknüpfung anlegen/reparieren bzw. entfernen – beim Start und wenn sich die Einstellung ändert.</summary>
    private void SyncStartMenuShortcut(bool wanted)
    {
        if (_startMenuShortcut == wanted || Environment.ProcessPath is not { } exe) return;
        _startMenuShortcut = wanted;
        Task.Run(() =>
        {
            try
            {
                lock (_shortcutLock)
                {
                    if (wanted && StartMenuShortcut.Ensure(exe)) _log.LogInformation("Start menu shortcut now starts {Exe}", exe);
                    else if (!wanted && StartMenuShortcut.Remove(exe)) _log.LogInformation("Start menu shortcut removed");
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Could not update the Start menu shortcut");
            }
        });
    }

    private void OnDeviceChanged(DeviceSnapshot snapshot)
    {
        _devicesByKey[snapshot.Key] = snapshot;
        _battery.OnDevice(snapshot);
        _router.UpdateFallback(_devicesByKey.Values);
        UpdateTray();
        _settings?.OnDevicesChanged();
        MaybeOfferRingSetup(snapshot);
    }

    private void OnDeviceRemoved(DeviceSnapshot snapshot)
    {
        _devicesByKey.Remove(snapshot.Key);
        _router.UpdateFallback(_devicesByKey.Values);
        UpdateTray();
        _settings?.OnDevicesChanged();
    }

    private void UpdateTray()
    {
        var filter = _configStore.Current.Battery.TrayDevice;
        var device = _devicesByKey.Values
            .Where(d => DeviceMatching.MatchesTrayFilter(filter, d.Name))
            .OrderByDescending(d => d.HasBattery)
            .ThenByDescending(d => d.State == DeviceState.Ready)
            .ThenByDescending(d => d.Kind == DeviceKind.Mouse)
            .FirstOrDefault();
        var last = device is null ? _battery.LastKnownAny(filter) : _battery.LastKnown(device.Key);
        _tray.UpdateDevice(device, last?.Percent, last?.Timestamp);
    }

    private void CheckOptionsPlus()
    {
        if (!_configStore.Current.General.WarnIfOptionsPlusRunning)
        {
            _tray.SetWarning(null);
            return;
        }
        var running = OptionsPlusDetector.RunningProcesses();
        if (running.Count > 0)
        {
            _tray.SetWarning(L("⚠ Logi Options+ is running and overrides buttons", "⚠ Logi Options+ läuft und überschreibt Tasten"));
            if (_optionsPlusWarned) return;
            _optionsPlusWarned = true;
            _log.LogWarning("Logi Options+ is running ({Processes}) – it overrides button diversions and enables analytics events", string.Join(", ", running));
            _tray.Notify(L("Logi Options+ is running", "Logi Options+ läuft"),
                L("Options+ overrides RingMouse's button diversions. Please quit or uninstall Options+.",
                    "Options+ überschreibt die Tastenumleitungen von RingMouse. Bitte Options+ beenden bzw. deinstallieren."), TrayNotice.Warning);
        }
        else
        {
            if (_optionsPlusWarned) _log.LogInformation("Logi Options+ is no longer running");
            _optionsPlusWarned = false;
            _tray.SetWarning(null);
        }
    }

    // ------------------------------------------------------------------ Systemereignisse

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
            _log.LogInformation("Standby ended – reconfiguring devices");
            _devices.RequestReconfigureAll("Standby ended", TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(15));
            _hookCoordinator.Reinstall();
        }
        else if (e.Mode == PowerModes.Suspend)
        {
            _log.LogInformation("Entering standby");
        }
    }

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        _log.LogInformation("Session: {Reason}", e.Reason);
        if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.ConsoleConnect or SessionSwitchReason.RemoteConnect
            or SessionSwitchReason.SessionLogon)
        {
            _devices.RequestReconfigureAll($"Session: {e.Reason}", TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5));
            _hookCoordinator.Reinstall();
        }
    }

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is not (UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle)) return;
        Dispatcher.BeginInvoke(() =>
        {
            _ring.RefreshTheme();
            UpdateTray();
        });
    }

    private void ListenForSecondInstance()
    {
        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, Program.ActivateEventName);
        _activateWait = ThreadPool.RegisterWaitForSingleObject(_activateEvent,
            (_, _) => Dispatcher.BeginInvoke(ShowSettings), null, Timeout.Infinite, executeOnlyOnce: false);

        // "RingMouse.exe --exit" (z.B. vor einem Update): sauber beenden wie Tray → Beenden
        _exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, Program.ExitEventName);
        _exitWait = ThreadPool.RegisterWaitForSingleObject(_exitEvent, (_, _) => Dispatcher.BeginInvoke(() =>
        {
            _log.LogInformation("Exit requested via --exit");
            Exit();
        }), null, Timeout.Infinite, executeOnlyOnce: true);
    }

    // ------------------------------------------------------------------ ISettingsHost / Tray-Aktionen

    public void ShowSettings()
    {
        Step("Open settings");
        if (_settings is null)
        {
            _settings = new SettingsWindow(this);
            _settings.Closed += (_, _) => _settings = null;
        }
        _settings.Show();
        if (_settings.WindowState == WindowState.Minimized) _settings.WindowState = WindowState.Normal;
        _settings.Activate();
        Step("running");
    }

    public void SaveConfig(RingMouseConfig config) => _configStore.Save(config);

    public string? BackupConfig() => _configStore.CreateBackup();

    public void OpenConfigFile()
    {
        try
        {
            Process.Start(new ProcessStartInfo(AppPaths.ConfigFile) { UseShellExecute = true })?.Dispose();
        }
        catch
        {
            Process.Start(new ProcessStartInfo("notepad.exe", $"\"{AppPaths.ConfigFile}\"") { UseShellExecute = true })?.Dispose();
        }
    }

    public void OpenLogs() => Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppPaths.LogDirectory}\"") { UseShellExecute = true })?.Dispose();

    public void OpenConfigFolder() => Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppPaths.Root}\"") { UseShellExecute = true })?.Dispose();

    public void ReconnectAll()
    {
        _log.LogInformation("Manual: reconnecting devices");
        _devices.RequestReconfigureAll("manual", TimeSpan.Zero);
    }

    public Task<int?> SetDpiNowAsync(string deviceKey, int dpi) => _devices.SetDpiAsync(deviceKey, dpi);

    public Task<ButtonEvent?> CaptureButtonAsync(Action? armed, CancellationToken ct) =>
        _devices.CaptureButtonAsync(TimeSpan.FromSeconds(30), armed, ct);

    /// <summary>
    /// Ersteinrichtung einmalig anbieten, sobald eine Maus bereit ist und noch keine Taste einen Ring öffnet
    /// (neue Installation – bestehende Belegungen bleiben unberührt).
    /// </summary>
    private void MaybeOfferRingSetup(DeviceSnapshot snapshot)
    {
        if (_hasRingButton || _ringSetup is not null || _state.State.RingSetupOffered || _tray.Quiet) return;
        if (snapshot.State != DeviceState.Ready || !snapshot.Controls.Any(c => c.IsDivertable)) return;
        if (snapshot.Kind is not (DeviceKind.Mouse or DeviceKind.Trackball or DeviceKind.Trackpad or DeviceKind.Unknown)) return;

        _state.State.RingSetupOffered = true;
        _state.Save();
        _log.LogInformation("No button opens a ring – offering first-run setup ({Device})", snapshot.Name);
        _ringSetup = new RingSetupWindow(this, AssignRingButton);
        _ringSetup.Closed += (_, _) => _ringSetup = null;
        _ringSetup.Show();
    }

    /// <summary>Belegt eine Taste im Standardprofil mit dem Hauptring; <paramref name="replaces"/> verliert ihn wieder.</summary>
    private void AssignRingButton(ushort cid, ushort? replaces)
    {
        var config = ConfigSerializer.Clone(_configStore.Current);
        string? KeyOf(ushort id) => config.Buttons.Keys.FirstOrDefault(k => ControlIds.TryParse(k, out var c) && c == id);

        if (replaces is { } old && old != cid && KeyOf(old) is { } oldKey && config.Buttons[oldKey] is OpenRingAction)
            config.Buttons.Remove(oldKey);

        var ring = config.Rings.ContainsKey(DefaultConfig.MainRing) ? DefaultConfig.MainRing : config.Rings.Keys.FirstOrDefault();
        if (ring is null)
        {
            ring = DefaultConfig.MainRing;
            config.Rings[ring] = DefaultConfig.Create().Rings[ring];
        }
        if (KeyOf(cid) is { } existing) config.Buttons.Remove(existing);
        config.Buttons[ControlIds.Format(cid)] = new OpenRingAction { Ring = ring };
        _configStore.Save(config);
        _log.LogInformation("First-run setup: {Cid} ({Name}) now opens ring \"{Ring}\"", ControlIds.Format(cid), ControlIds.GetName(cid), ring);
    }

    public void PreviewRing(RingDefinition ring, RingSettings settings, bool isSubmenu) => _ring.ShowPreview(ring, settings, isSubmenu);

    /// <summary>Nach dem Beenden startet Program.Main eine neue Instanz.</summary>
    public bool RestartRequested { get; private set; }

    /// <summary>Argumente der neu gestarteten Instanz (Program.Main). "--settings" öffnet danach die Einstellungen.</summary>
    public string RestartArguments { get; private set; } = "--settings";

    public void Restart()
    {
        _log.LogInformation("Restart requested");
        RestartRequested = true;
        Exit();
    }

    /// <summary>Nach dem Ersetzen der Exe neu starten – ohne "--settings"; der nächste Start meldet das Ergebnis.</summary>
    public void RestartForUpdate()
    {
        _log.LogInformation("Restarting to apply the update");
        RestartArguments = "";
        RestartRequested = true;
        Exit();
    }

    /// <summary>
    /// Richtet die automatischen Updates ein: meldet das Ergebnis eines vorherigen Versuchs und startet – nur in
    /// echten Release-Installationen und wenn ein Release-Schlüssel eingebaut ist – den Hintergrund-Updater.
    /// </summary>
    private void StartUpdater(string version)
    {
        var store = new UpdateStore(Path.Combine(AppPaths.Root, "updates"));
        var pending = store.ConsumePending(version);
        if (Environment.ProcessPath is { } exe) SelfReplace.CleanupOld(exe);
        if (pending is { Status: "ok" } ok)
        {
            _log.LogInformation("Updated to {Version}", version);
            _tray.Notify(L("RingMouse updated", "RingMouse aktualisiert"),
                L($"Now running version {version}.", $"Läuft jetzt in Version {version}."), TrayNotice.Info);
            if (ok.Show) ShowSettings();
        }
        else if (pending is { Status: "failed" } failed)
        {
            _log.LogWarning("Update to {Version} did not take effect", failed.Version);
            _tray.Notify(L("Update not completed", "Update nicht abgeschlossen"),
                L($"The update to {failed.Version} did not take effect – it will be retried later.",
                    $"Das Update auf {failed.Version} wurde nicht wirksam – es wird später erneut versucht."), TrayNotice.Warning);
        }

        var isRelease = typeof(AppHost).Assembly.GetCustomAttribute<System.Reflection.AssemblyConfigurationAttribute>()?.Configuration is not "Debug";
        if (!isRelease || string.IsNullOrEmpty(ManifestVerifier.PublicKey))
        {
            _log.LogInformation("Automatic updates are off (release build: {Release}, key configured: {Key})",
                isRelease, !string.IsNullOrEmpty(ManifestVerifier.PublicKey));
            return;
        }

        _updater = new Updater(new UpdateHttp($"RingMouse/{version}"), new AppUpdateInstaller(this), store, version,
            autoUpdate: () => _configStore.Current.General.AutoUpdate,
            idleMinutes: () => _configStore.Current.General.UpdateIdleMinutes,
            notify: msg => Dispatcher.BeginInvoke(() => _tray.Notify("Update", msg, TrayNotice.Info)),
            idleSeconds: SystemIdle.Seconds,
            windowVisible: () => _settings is not null,
            logger: _logging.Create("Update"));
        _updater.Start();
    }

    /// <summary>Für die Einstellungen: aktueller Update-Zustand und manuelle Aktionen; null, wenn Updates aus sind.</summary>
    public Updater? Updater => _updater;

    /// <summary>Installiert ein Update, indem es die Exe ersetzt und RingMouse neu startet. Nur beschreibbare Nicht-uiAccess-Installationen.</summary>
    private sealed class AppUpdateInstaller(AppHost host) : IUpdateInstaller
    {
        public bool CanInstall => !ProcessRights.HasUiAccess && SelfReplace.CanReplace(Environment.ProcessPath);

        public void Install(string setupPath, UpdateManifest manifest)
        {
            var installPath = Environment.ProcessPath ?? throw new InvalidOperationException("Process path unknown");
            SelfReplace.Replace(installPath, setupPath);
            host.Dispatcher.BeginInvoke(host.RestartForUpdate);
        }
    }

    public string? ApplyImport(RingMouseConfig source, ImportParts parts)
    {
        var merged = ConfigMerge.Apply(_configStore.Current, source, parts);
        var errors = ConfigValidator.Validate(merged).Where(i => i.Severity == IssueSeverity.Error).ToList();
        if (errors.Count > 0) throw new System.IO.InvalidDataException(string.Join("\n", errors.Take(5)));
        var backup = _configStore.CreateBackup();
        _configStore.Save(merged);
        _log.LogInformation("Import applied ({Parts}), backup {Backup}", parts, backup);
        return backup;
    }

    private void SetRawLog(bool enabled)
    {
        var config = ConfigSerializer.Clone(_configStore.Current);
        config.Debug.RawHidLog = enabled;
        _configStore.Save(config);
    }

    private async void Exit()
    {
        try
        {
            await ShutdownAsync();
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Error while exiting");
        }
        finally
        {
            _app.Shutdown();
        }
    }

    /// <summary>Tray → Beenden: Umleitungen asynchron zurücksetzen, UI bleibt reaktionsfähig. Aufruf auf dem UI-Thread.</summary>
    public async Task ShutdownAsync()
    {
        if (Interlocked.Exchange(ref _shutdown, 1) != 0) return;
        BeginShutdown();
        try
        {
            await _devices.StopAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Devices could not be reset cleanly");
        }
        EndShutdown();
    }

    /// <summary>Abmelden/Herunterfahren/OnExit: synchron mit Zeitlimit. Aufruf auf dem UI-Thread.</summary>
    public void ShutdownBlocking()
    {
        if (Interlocked.Exchange(ref _shutdown, 1) != 0) return;
        BeginShutdown();
        try
        {
            // Nur der Geräte-Teil läuft im Threadpool – UI-Objekte bleiben auf ihrem Thread.
            if (_devices is not null)
                Task.Run(() => _devices.StopAsync(TimeSpan.FromSeconds(2))).Wait(TimeSpan.FromSeconds(3));
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "Devices could not be reset during sign-out");
        }
        EndShutdown();
    }

    /// <summary>UI-gebundene Aufräumarbeiten (UI-Thread).</summary>
    private void BeginShutdown()
    {
        _log?.LogInformation("RingMouse shutting down");
        _uiWatchdogStop.Set();
        CursorHider.Show();
        _optionsPlusTimer?.Stop();
        _updater?.Stop();
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _activateWait?.Unregister(null);
        _activateEvent?.Dispose();
        _exitWait?.Unregister(null);
        _exitEvent?.Dispose();
        if (_settings is not null)
        {
            _settings.SuppressClosePrompt = true;
            _settings.Close();
        }
        // Nach einem abgebrochenen Start (siehe RingMouseApplication.OnStartup) kann hier noch einiges fehlen.
        _configStore?.Dispose();
    }

    private void EndShutdown()
    {
        TryRun(() => _hooks?.Dispose());
        TryRun(() => _actions?.Dispose());
        TryRun(() => _tray?.Dispose());
        TryRun(() => _state?.Save());
        _logging?.Dispose();

        void TryRun(Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                _log?.LogDebug(ex, "Error during cleanup");
            }
        }
    }

    private sealed class DpiController(DeviceService devices) : IDpiController
    {
        public Task<int?> SetDpiAsync(int dpi) => devices.SetDpiAsync(null, dpi);
        public Task<int?> CycleDpiAsync(IReadOnlyList<int> values) => devices.CycleDpiAsync(null, values);
    }
}
