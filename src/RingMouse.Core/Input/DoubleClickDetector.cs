namespace RingMouse.Core.Input;

/// <summary>Grenzen eines Doppelklicks: Zeit zwischen den beiden Drücken und erlaubte Zeigerbewegung (je Achse, ±).</summary>
public readonly record struct DoubleClickLimits(int WindowMs, int ToleranceX, int ToleranceY)
{
    /// <summary>Aus den Windows-Werten (Doppelklickzeit, SM_CXDOUBLECLK/SM_CYDOUBLECLK = Breite/Höhe des ganzen Rechtecks).</summary>
    public static DoubleClickLimits FromSystem(int configuredMs, int systemMs, int rectWidth, int rectHeight) =>
        new(configuredMs > 0 ? configuredMs : systemMs > 0 ? systemMs : 500, Math.Max(2, rectWidth / 2), Math.Max(2, rectHeight / 2));
}

/// <summary>
/// Erkennt das zweite Drücken eines Doppelklicks ("Doppelklick + Halten"). Gefüttert wird jedes physische Drücken einer
/// Maustaste (auch fremder Tasten – die setzen die Zählung zurück). Wie bei Windows zählt die Zeit von Drücken zu Drücken;
/// nach einem erkannten Doppelklick beginnt die Zählung neu (ein dritter Klick ist wieder ein erster).
/// Thread-sicher: Hook-Thread und HID-Lese-Thread melden parallel.
/// </summary>
public sealed class DoubleClickDetector
{
    private readonly object _lock = new();
    private bool _armed;
    private ushort _cid;
    private long _ms;
    private int _x;
    private int _y;

    /// <summary>Meldet ein Drücken. true = zweites Drücken derselben Taste innerhalb der Grenzen.</summary>
    public bool Press(ushort controlId, long nowMs, int x, int y, DoubleClickLimits limits)
    {
        lock (_lock)
        {
            var elapsed = nowMs - _ms;
            if (_armed && controlId == _cid && elapsed >= 0 && elapsed <= limits.WindowMs &&
                Math.Abs(x - _x) <= limits.ToleranceX && Math.Abs(y - _y) <= limits.ToleranceY)
            {
                _armed = false;
                return true;
            }
            _armed = true;
            _cid = controlId;
            _ms = nowMs;
            _x = x;
            _y = y;
            return false;
        }
    }

    /// <summary>Zählung verwerfen (z.B. nach Konfigurationsänderung).</summary>
    public void Reset()
    {
        lock (_lock) _armed = false;
    }
}
