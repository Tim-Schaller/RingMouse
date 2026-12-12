using System.Windows;
using System.Windows.Controls;
using RingMouse.Core.Config;
using RingMouse.Device;
using RingMouse.HidPlusPlus.Features;
using static RingMouse.Core.Localization.Lang;

namespace RingMouse.App.Settings;

/// <summary>
/// Standard-Tastenbelegung (CID → Aktion) plus Zweitbelegung "Doppelklick + Halten". Die Tastenliste kommt per 0x1B04 von den
/// verbundenen Geräten; Mitte/Zurück/Vor stehen immer drin (Geste per Hook mit jeder Maus).
/// </summary>
internal sealed class ButtonsPage : UserControl
{
    private readonly SettingsContext _ctx;
    private readonly ListBox _list = new() { MinHeight = 260 };
    private readonly StackPanel _editor = new();
    private readonly Button _captureButton;
    private readonly TextBlock _captureStatus = Form.Hint("");
    private IReadOnlyList<SettingsContext.KnownControl> _controls = [];
    private ushort? _selected;
    private CancellationTokenSource? _capture;

    public ButtonsPage(SettingsContext ctx)
    {
        _ctx = ctx;
        var grid = new Grid { Margin = new Thickness(12) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(360) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var left = new StackPanel { Margin = new Thickness(0, 0, 16, 0) };
        left.Children.Add(Form.Heading(L("Buttons", "Tasten")));
        _captureButton = Form.Button(L("Press button …", "Taste drücken …"), () => _ = CaptureAsync(), accent: true);
        left.Children.Add(Form.Buttons(_captureButton));
        left.Children.Add(_captureStatus);
        left.Children.Add(_list);
        var manual = new TextBox { Width = 110, Margin = new Thickness(0, 0, 6, 0) };
        var add = Form.Button(L("Add CID", "CID hinzufügen"), () =>
        {
            if (!ControlIds.TryParse(manual.Text, out var cid)) return;
            _ctx.Config.Buttons[ControlIds.Format(cid)] = new KeysAction { Keys = "Ctrl+C" };
            _ctx.MarkDirty();
            Refresh(cid);
        });
        var manualRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        manualRow.Children.Add(manual);
        manualRow.Children.Add(add);
        left.Children.Add(manualRow);
        left.Children.Add(Form.Hint(L("“Press button …” selects the button you press on the mouse. The mouse reports the list " +
                                      "itself (ringmouse-probe controls); for devices that aren't connected, enter the CID manually.",
                                      "„Taste drücken …“ wählt die Taste aus, die du an der Maus drückst. Die Liste meldet die Maus " +
                                      "selbst (ringmouse-probe controls); für nicht verbundene Geräte die CID manuell eintragen.")));
        grid.Children.Add(left);

        var right = new StackPanel();
        right.Children.Add(Form.Heading(L("Assignment (default profile)", "Belegung (Standard-Profil)")));
        right.Children.Add(_editor);
        right.Children.Add(Form.Hint(L("Note: a diverted button loses its built-in function (e.g. DPI switching). " +
                                       "For that there is the action \"Set / cycle DPI\" (e.g. as a ring segment). " +
                                       "App-specific differences go under \"Profiles\" – profiles inherit everything else from here.",
                                       "Hinweis: Eine umgeleitete Taste verliert ihre eingebaute Funktion (z.B. die DPI-Umschaltung). " +
                                       "Dafür gibt es die Aktion \"DPI setzen / umschalten\" (z.B. als Ring-Segment). " +
                                       "App-spezifische Abweichungen legst du unter \"Profile\" an – alles andere erben Profile von hier.")));
        Grid.SetColumn(right, 1);
        grid.Children.Add(right);
        Content = Form.Scroll(grid);

        _list.SelectionChanged += (_, _) =>
        {
            _selected = _list.SelectedIndex >= 0 && _list.SelectedIndex < _controls.Count ? _controls[_list.SelectedIndex].Cid : null;
            BuildEditor();
        };
        Unloaded += (_, _) => _capture?.Cancel();
        Refresh();
    }

    public void Refresh(ushort? select = null)
    {
        _controls = _ctx.KnownControls();
        var keep = select ?? _selected ?? DefaultSelection();
        _list.Items.Clear();
        foreach (var c in _controls) _list.Items.Add(ItemText(c));
        var index = keep is { } k ? _controls.ToList().FindIndex(c => c.Cid == k) : -1;
        _list.SelectedIndex = index >= 0 ? index : _controls.Count > 0 ? 0 : -1;
    }

    /// <summary>Ring-Taste, sonst die erste belegte Taste, sonst die erste umleitbare Sondertaste, sonst die Mitteltaste.</summary>
    private ushort? DefaultSelection()
    {
        var bound = _controls.Where(c => BindingOf(c.Cid) is not null || GestureOf(c.Cid) is not null).ToList();
        return bound.FirstOrDefault(c => BindingOf(c.Cid) is OpenRingAction)?.Cid
               ?? bound.FirstOrDefault()?.Cid
               ?? _controls.FirstOrDefault(c => c.Divertable && !c.Virtual && ControlIds.GetStandardMouseButton(c.Cid) == StandardMouseButton.None)?.Cid
               ?? _controls.FirstOrDefault(c => c.AnyMouse)?.Cid;
    }

    private ActionDefinition? BindingOf(ushort cid) => Find(_ctx.Config.Buttons, cid);

    private ActionDefinition? GestureOf(ushort cid) => Find(_ctx.Config.DoubleClickHold, cid) is { } a and not NativeAction ? a : null;

    private static ActionDefinition? Find(Dictionary<string, ActionDefinition> map, ushort cid) =>
        map.FirstOrDefault(kv => ControlIds.TryParse(kv.Key, out var id) && id == cid).Value;

    /// <summary>Nur über den Maus-Hook bekannt (keine verbundene Logitech-Maus meldet die Taste).</summary>
    private static bool HookOnly(SettingsContext.KnownControl c) => c.AnyMouse && !c.Divertable;

    private string ItemText(SettingsContext.KnownControl c)
    {
        var flags = HookOnly(c) ? L(" (any mouse)", " (jede Maus)")
            : (c.Divertable ? "" : L(" (not divertable)", " (nicht umleitbar)")) + (c.Virtual ? L(" (virtual)", " (virtuell)") : "");
        var text = $"{ControlIds.Format(c.Cid)}  {c.Name}{flags} → {BindingOf(c.Cid)?.Describe() ?? L("Native function", "Originalfunktion")}";
        return GestureOf(c.Cid) is { } gesture ? $"{text}  ·  2× {gesture.Describe()}" : text;
    }

    /// <summary>Nächste gedrückte Maustaste erkennen und auswählen; ein zweiter Klick bricht ab.</summary>
    private async Task CaptureAsync()
    {
        if (_capture is not null)
        {
            _capture.Cancel();
            return;
        }
        if (!_ctx.Host.Devices.Any(d => d.State == DeviceState.Ready))
        {
            _captureStatus.Text = L("No mouse connected – move it once, then try again.", "Keine Maus verbunden – einmal bewegen, dann nochmal.");
            return;
        }

        var cts = _capture = new CancellationTokenSource();
        _captureButton.Content = L("Cancel", "Abbrechen");
        _captureStatus.Text = L("One moment …", "Einen Moment …");
        try
        {
            var pressed = await _ctx.Host.CaptureButtonAsync(
                () => Dispatcher.BeginInvoke(() =>
                {
                    if (!cts.IsCancellationRequested)
                        _captureStatus.Text = L("Now press the desired button on the mouse …", "Jetzt die gewünschte Taste an der Maus drücken …");
                }),
                cts.Token);
            if (pressed is { } e)
            {
                Refresh(e.ControlId);
                _captureStatus.Text = L($"Detected: {ControlIds.Format(e.ControlId)} – {ControlIds.GetName(e.ControlId)}. Choose the action on the right.",
                    $"Erkannt: {ControlIds.Format(e.ControlId)} – {ControlIds.GetName(e.ControlId)}. Rechts die Aktion wählen.");
            }
            else
            {
                _captureStatus.Text = cts.IsCancellationRequested
                    ? L("Canceled.", "Abgebrochen.")
                    : L("No button detected (timed out).", "Keine Taste erkannt (Zeit abgelaufen).");
            }
        }
        catch (InvalidOperationException ex)
        {
            _captureStatus.Text = ex.Message; // Erkennung läuft schon (z.B. in der Ersteinrichtung)
        }
        finally
        {
            cts.Dispose();
            _capture = null;
            _captureButton.Content = L("Press button …", "Taste drücken …");
        }
    }

    private void BuildEditor()
    {
        _editor.Children.Clear();
        if (_selected is not { } cid)
        {
            _editor.Children.Add(Form.Hint(L("No button selected. Use “Press button …” to choose a button on the mouse.",
                "Keine Taste ausgewählt. Mit „Taste drücken …“ eine Taste der Maus wählen.")));
            return;
        }
        var control = _controls.First(c => c.Cid == cid);
        _editor.Children.Add(Form.Row(L("Button", "Taste"), new TextBlock { Text = $"{ControlIds.Format(cid)} – {control.Name}", FontWeight = FontWeights.SemiBold }));
        _editor.Children.Add(Form.Row(L("Device(s)", "Gerät(e)"), new TextBlock { Text = control.Devices }));
        _editor.Children.Add(Form.Row(L("Divertable", "Umleitbar"), new TextBlock
        {
            Text = HookOnly(control)
                ? L("no Logitech mouse reports it – only “double-click + hold” works here (via the mouse hook)",
                    "keine Logitech-Maus meldet sie – hier wirkt nur „Doppelklick + Halten“ (per Maus-Hook)")
                : control.Divertable
                    ? (control.RawXY ? L("yes (with Raw-XY)", "ja (mit Raw-XY)") : L("yes", "ja"))
                    : L("no – standard buttons use the mouse hook fallback", "nein – bei Standardtasten greift der Maus-Hook-Fallback"),
            TextWrapping = TextWrapping.Wrap,
        }));

        var single = BindingEditor(_ctx.Config.Buttons, cid, ActionContext.Button);
        _editor.Children.Add(HookOnly(control)
            ? Form.Group(L("Single click", "Einzelklick"), single,
                Form.Hint(L("Only works with Logitech mice (HID++ diversion).", "Wirkt nur bei Logitech-Mäusen (HID++-Umleitung).")))
            : Form.Group(L("Single click", "Einzelklick"), single));
        _editor.Children.Add(Form.Group(L("Double-click + hold", "Doppelklick + Halten"), BindingEditor(_ctx.Config.DoubleClickHold, cid, ActionContext.DoubleClick),
            Form.Hint(control.AnyMouse
                ? L("The first click keeps its normal function, the second press (within the double-click time) triggers the action and " +
                    "is not passed on. With “Open ring”: keep holding, choose a direction, release (a plain double-click does not leave the ring open). " +
                    "Works with any mouse.",
                    "Der erste Klick behält seine normale Funktion, das zweite Drücken (innerhalb der Doppelklickzeit) löst die Aktion aus " +
                    "und wird nicht weitergegeben. Bei „Ring öffnen“: gedrückt halten, Richtung wählen, loslassen " +
                    "(ein normaler Doppelklick lässt keinen Ring offen). Funktioniert mit jeder Maus.")
                : L("The first click does the single-click function, the second press (within the double-click time) triggers this action. " +
                    "Needs a single-click assignment so that the button is diverted.",
                    "Der erste Klick macht die Einzelklick-Funktion, das zweite Drücken (innerhalb der Doppelklickzeit) löst diese Aktion aus. " +
                    "Braucht eine Einzelklick-Belegung, damit die Taste umgeleitet wird."))));
    }

    /// <summary>Editor für einen Eintrag (CID → Aktion) in <paramref name="map"/>; "keine Belegung" entfernt den Eintrag.</summary>
    private ActionEditor BindingEditor(Dictionary<string, ActionDefinition> map, ushort cid, ActionContext context)
    {
        var key = map.Keys.FirstOrDefault(k => ControlIds.TryParse(k, out var id) && id == cid) ?? ControlIds.Format(cid);
        var editor = new ActionEditor(context, _ctx.RingNames) { Action = map.GetValueOrDefault(key) };
        editor.Changed += () =>
        {
            if (editor.Action is { } action) map[key] = action;
            else map.Remove(key);
            _ctx.MarkDirty();
            var index = _list.SelectedIndex;
            _list.Items[index] = ItemText(_controls[index]);
            _list.SelectedIndex = index;
        };
        return editor;
    }
}
