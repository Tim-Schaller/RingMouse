using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using RingMouse.Actions;
using RingMouse.App.Ring;
using RingMouse.Core.Config;
using RingMouse.Core.Input;
using RingMouse.Core.Profiles;
using RingMouse.Device;
using RingMouse.HidPlusPlus.Features;
using RingMouse.Platform.Display;
using RingMouse.Platform.Input;
using RingMouse.Platform.Windows;

namespace RingMouse.App.Input;

/// <summary>
/// Leitet Tastenereignisse (HID++ oder Maus-Hook) anhand des Profils des Vordergrundprozesses weiter:
/// Ring öffnen, Aktion ausführen, Maustaste nachbilden oder Originalfunktion durchreichen.
/// Erkennt außerdem "Doppelklick + Halten": Der erste Klick behält seine normale Funktion, das zweite Drücken
/// (innerhalb der Doppelklickzeit) löst die Zweitbelegung aus und wird der App vorenthalten.
/// Hat der erste Mittelklick in der App das Autoscrollen gestartet, beendet RingMouse es mit Escape.
/// </summary>
internal sealed class InputRouter
{
    private readonly RingController _ring;
    private readonly ActionExecutor _actions;
    private readonly HookCoordinator _hooks;
    private readonly ILogger _log;
    private readonly ConcurrentDictionary<(string Device, ushort Cid), MouseButtonKind> _held = new();
    private readonly HashSet<string> _elevationLogged = new(StringComparer.OrdinalIgnoreCase);
    private readonly DoubleClickDetector _doubleClick = new();

    // Vom Hook verschluckte Drücken, deren Loslassen ebenfalls verschluckt und weitergeleitet werden muss.
    private readonly HashSet<ushort> _hookSwallowed = [];

    // Mauszeiger beim letzten Drücken einer Gesten-Mitteltaste (für die Autoscroll-Erkennung).
    private nint _cursorAtPress;
    private volatile ProfileResolver _resolver;
    private volatile int _doubleClickMs;
    private volatile IReadOnlySet<ushort> _gestureControls = new HashSet<ushort>();
    private volatile IReadOnlyDictionary<MouseButtonKind, ushort> _fallback = new Dictionary<MouseButtonKind, ushort>();
    private volatile IReadOnlyDictionary<MouseButtonKind, ushort> _gestureHook = new Dictionary<MouseButtonKind, ushort>();

    public InputRouter(RingController ring, ActionExecutor actions, HookCoordinator hooks, ILogger log, RingMouseConfig config)
    {
        _ring = ring;
        _actions = actions;
        _hooks = hooks;
        _log = log;
        _resolver = new ProfileResolver(config);
        Update(_resolver, config);
    }

    /// <summary>Vordergrundfenster hat höhere Rechte als RingMouse (einmal pro Prozess gemeldet).</summary>
    public event Action<string>? ElevationBlocked;

    public void Update(ProfileResolver resolver, RingMouseConfig config)
    {
        _resolver = resolver;
        _doubleClickMs = config.General.DoubleClickMs;
        var gestures = resolver.DoubleClickControls();
        _gestureControls = gestures;
        _doubleClick.Reset();

        // Standard-Maustasten (jede Maus) erkennt der Hook; umgeleitete Logitech-Tasten kommen über HID++ (OnButton).
        var hook = new Dictionary<MouseButtonKind, ushort>();
        foreach (var cid in gestures)
            if (Map(ControlIds.GetStandardMouseButton(cid)) is MouseButtonKind.Middle or MouseButtonKind.Back or MouseButtonKind.Forward)
                hook.TryAdd(Map(ControlIds.GetStandardMouseButton(cid))!.Value, cid);
        var changed = !SameMap(hook, _gestureHook);
        _gestureHook = hook;
        RefreshHook();
        if (changed)
            _log.LogInformation(hook.Count > 0 ? "Double-click + hold via mouse hook for {Buttons}" : "Double-click + hold via mouse hook inactive{Buttons}",
                string.Join(", ", hook.Select(kv => $"{kv.Key}={ControlIds.Format(kv.Value)}")));
    }

    /// <summary>Tastenereignis vom DeviceService (HID-Lese-Thread) oder vom Selbsttest.</summary>
    public void OnButton(ButtonEvent e)
    {
        if (_ring.TryHandleTrigger(e)) return;
        if (!e.IsDown)
        {
            Release(e);
            return;
        }

        var cursor = Monitors.CursorPosition();
        var second = _doubleClick.Press(e.ControlId, Environment.TickCount64, cursor.X, cursor.Y, Limits());
        if (_ring.IsOpen) _ring.RequestCancel();

        var foreground = ForegroundWindow.Capture();
        CheckElevation(foreground);
        var profile = _resolver.Resolve(foreground.ProcessName);
        var autoscroll = AutoscrollRunning(e.ControlId, second);
        if (second && profile.DoubleClickActionFor(e.ControlId) is { } gesture)
        {
            if (autoscroll) EndAutoscroll(foreground);
            Dispatch(e, gesture, foreground, profile, doubleClick: true);
        }
        else
            Dispatch(e, profile.ActionFor(e.ControlId), foreground, profile, doubleClick: false);
    }

    private void Release(ButtonEvent e)
    {
        if (_held.TryRemove((e.DeviceKey, e.ControlId), out var button)) InputInjector.SendMouseButton(button, false);
    }

    private void Dispatch(ButtonEvent e, ActionDefinition? action, ForegroundWindowInfo foreground, ResolvedProfile profile, bool doubleClick)
    {
        if (doubleClick)
            _log.LogDebug("Double-click + hold on {Cid} ({Profile}): {Action}", ControlIds.Format(e.ControlId), profile.Name, action?.DescribeForLog());

        switch (action)
        {
            case null or NativeAction:
                Passthrough(e);
                break;
            case OpenRingAction open:
                _ring.RequestOpen(open.Ring, e, foreground, profile, holdOnly: doubleClick);
                break;
            case MouseAction mouse:
                InputInjector.SendMouseButton(mouse.Button, true);
                _held[(e.DeviceKey, e.ControlId)] = mouse.Button;
                break;
            case NoneAction:
                break;
            default:
                var source = doubleClick ? "Double-click" : "Button";
                _actions.Enqueue(action, $"{source} {ControlIds.Format(e.ControlId)} ({profile.Name})", foreground);
                break;
        }
    }

    /// <summary>Umgeleitete Standard-Maustaste ohne eigene Belegung: Originalfunktion per SendInput nachbilden.</summary>
    private void Passthrough(ButtonEvent e)
    {
        if (e.DeviceKey == HookDeviceKey) return; // Hook hat gar nicht erst verschluckt
        var button = Map(ControlIds.GetStandardMouseButton(e.ControlId));
        if (button is null) return;
        InputInjector.SendMouseButton(button.Value, true);
        _held[(e.DeviceKey, e.ControlId)] = button.Value;
    }

    /// <summary>
    /// Merkt sich den Zeiger bei jedem Drücken einer Gesten-Mitteltaste. true = zweites Drücken, und die App hat seit dem
    /// ersten Drücken einen eigenen Zeiger gesetzt – vermutlich läuft dort jetzt das Autoscrollen.
    /// </summary>
    private bool AutoscrollRunning(ushort cid, bool second)
    {
        if (!_gestureControls.Contains(cid) || Map(ControlIds.GetStandardMouseButton(cid)) != MouseButtonKind.Middle) return false;
        var now = SystemCursor.Current();
        var before = Interlocked.Exchange(ref _cursorAtPress, now);
        return second && AutoscrollCheck.LikelyStarted(before, now, SystemCursor.IsStandard(now));
    }

    /// <summary>
    /// Escape beendet das Autoscrollen in Browsern und Office (und wird dabei von der App verschluckt). Ein nachgebildeter
    /// Mittelklick ginge nicht: Er wäre der zweite Klick eines Doppelklicks, danach hängt Edge im Kompass-Modus fest.
    /// </summary>
    private void EndAutoscroll(ForegroundWindowInfo foreground)
    {
        var sent = InputInjector.TapEscape();
        _log.LogInformation(sent ? "Autoscroll suspected in {Process}, ending it with Escape"
            : "Autoscroll suspected in {Process}, but a modifier key is held – not sending Escape", foreground.ProcessName);
    }

    private DoubleClickLimits Limits()
    {
        var (ms, width, height) = SystemDoubleClick.Read();
        return DoubleClickLimits.FromSystem(_doubleClickMs, ms, width, height);
    }

    private void CheckElevation(ForegroundWindowInfo fg)
    {
        if (!fg.IsLikelyElevated || ProcessRights.CanDriveElevatedWindows || fg.ProcessName is null) return;
        lock (_elevationLogged)
        {
            if (!_elevationLogged.Add(fg.ProcessName)) return;
        }
        _log.LogWarning(
            "Foreground window {Process} runs with higher rights ({State}), RingMouse does not – Windows blocks input to it (UIPI). " +
            "Fix: uiAccess installation (tools\\install-uiaccess.ps1) or autostart task with highest privileges (admin accounts only).",
            fg.ProcessName, fg.Elevation);
        ElevationBlocked?.Invoke(fg.ProcessName);
    }

    // ------------------------------------------------------------------ Maus-Hook (Fallback + Doppelklick-Geste)

    public const string HookDeviceKey = "ll-hook";

    /// <summary>Standardtasten, deren HID++-Umleitung auf einem Gerät fehlgeschlagen ist, per WH_MOUSE_LL abfangen.</summary>
    public void UpdateFallback(IEnumerable<DeviceSnapshot> devices)
    {
        var map = new Dictionary<MouseButtonKind, ushort>();
        foreach (var device in devices)
        {
            foreach (var cid in device.FailedControls)
            {
                var button = Map(ControlIds.GetStandardMouseButton(cid));
                if (button is MouseButtonKind.Middle or MouseButtonKind.Back or MouseButtonKind.Forward) map[button.Value] = cid;
            }
        }

        var changed = !SameMap(map, _fallback);
        _fallback = map;
        RefreshHook();
        if (changed)
            _log.LogInformation(map.Count > 0
                ? "Hook fallback active for {Buttons} (HID++ diversion not possible)"
                : "Hook fallback inactive{Buttons}", string.Join(", ", map.Select(kv => $"{kv.Key}={ControlIds.Format(kv.Value)}")));
    }

    /// <summary>Dauerhafter Maus-Hook nur, solange Fallback oder Doppelklick-Geste ihn brauchen.</summary>
    private void RefreshHook() => _hooks.SetFallback(_fallback.Count > 0 || _gestureHook.Count > 0 ? OnHookMouse : null);

    /// <summary>Hook-Thread! Muss schnell zurückkehren; Vordergrund/Profil nur, wenn wirklich etwas zu tun ist.</summary>
    private bool OnHookMouse(in MouseHookEvent e)
    {
        if (e.Injected) return false; // eigene und fremde SendInput-Ereignisse sind keine physischen Klicks
        var button = ButtonOf(e);
        if (button is null) return false;

        ushort? cid = _fallback.TryGetValue(button.Value, out var f) ? f : _gestureHook.TryGetValue(button.Value, out var g) ? g : null;

        if (e.IsButtonDown)
        {
            // Jedes physische Drücken zählt – auch links/rechts, damit ein Klick dazwischen den Doppelklick abbricht.
            var second = _doubleClick.Press(cid ?? StandardCid(button.Value), Environment.TickCount64, e.X, e.Y, Limits());
            if (cid is not { } control) return false;
            lock (_hookSwallowed) _hookSwallowed.Remove(control); // ein verlorenes Loslassen nicht ewig mitschleppen
            var autoscroll = AutoscrollRunning(control, second);

            ForegroundWindowInfo? foreground = null;
            ResolvedProfile? profile = null;
            if (second && _gestureControls.Contains(control))
            {
                foreground = ForegroundWindow.Capture();
                profile = _resolver.Resolve(foreground.ProcessName);
                if (profile.DoubleClickActionFor(control) is { } gesture)
                {
                    lock (_hookSwallowed) _hookSwallowed.Add(control);
                    if (autoscroll) EndAutoscroll(foreground);
                    HookDown(new ButtonEvent(HookDeviceKey, control, true, Stopwatch.GetTimestamp()), gesture, foreground, profile, doubleClick: true);
                    return true;
                }
            }

            if (!_fallback.ContainsKey(button.Value)) return false; // nur Geste: erster Klick geht normal durch
            foreground ??= ForegroundWindow.Capture();
            profile ??= _resolver.Resolve(foreground.ProcessName);
            var action = profile.ActionFor(control);
            if (action is null or NativeAction) return false; // Originalfunktion: gar nicht erst verschlucken
            lock (_hookSwallowed) _hookSwallowed.Add(control);
            HookDown(new ButtonEvent(HookDeviceKey, control, true, Stopwatch.GetTimestamp()), action, foreground, profile, doubleClick: false);
            return true;
        }

        if (e.IsButtonUp && cid is { } released)
        {
            lock (_hookSwallowed)
            {
                if (!_hookSwallowed.Remove(released)) return false;
            }
            var up = new ButtonEvent(HookDeviceKey, released, false, Stopwatch.GetTimestamp());
            if (!_ring.TryHandleTrigger(up)) Release(up);
            return true;
        }
        return false;
    }

    private void HookDown(ButtonEvent e, ActionDefinition action, ForegroundWindowInfo foreground, ResolvedProfile profile, bool doubleClick)
    {
        if (_ring.TryHandleTrigger(e)) return;
        if (_ring.IsOpen) _ring.RequestCancel();
        CheckElevation(foreground);
        Dispatch(e, action, foreground, profile, doubleClick);
    }

    private static MouseButtonKind? ButtonOf(in MouseHookEvent e) => e.Message switch
    {
        MouseMessage.LeftDown or MouseMessage.LeftUp => MouseButtonKind.Left,
        MouseMessage.RightDown or MouseMessage.RightUp => MouseButtonKind.Right,
        MouseMessage.MiddleDown or MouseMessage.MiddleUp => MouseButtonKind.Middle,
        MouseMessage.XDown or MouseMessage.XUp => e.XButton switch { 1 => MouseButtonKind.Back, 2 => MouseButtonKind.Forward, _ => null },
        _ => null,
    };

    /// <summary>Standard-CID einer Maustaste (für die Doppelklick-Zählung, auch ohne Belegung).</summary>
    private static ushort StandardCid(MouseButtonKind button) => button switch
    {
        MouseButtonKind.Left => 0x0050,
        MouseButtonKind.Right => 0x0051,
        MouseButtonKind.Middle => 0x0052,
        MouseButtonKind.Back => 0x0053,
        _ => 0x0056,
    };

    private static bool SameMap(IReadOnlyDictionary<MouseButtonKind, ushort> a, IReadOnlyDictionary<MouseButtonKind, ushort> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && v == kv.Value);

    private static MouseButtonKind? Map(StandardMouseButton button) => button switch
    {
        StandardMouseButton.Left => MouseButtonKind.Left,
        StandardMouseButton.Right => MouseButtonKind.Right,
        StandardMouseButton.Middle => MouseButtonKind.Middle,
        StandardMouseButton.Back => MouseButtonKind.Back,
        StandardMouseButton.Forward => MouseButtonKind.Forward,
        _ => null,
    };
}
