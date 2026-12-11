using RingMouse.Platform.Native;

namespace RingMouse.Platform.Input;

/// <summary>Doppelklick-Einstellungen von Windows (Systemsteuerung → Maus → Doppelklickgeschwindigkeit).</summary>
public static class SystemDoubleClick
{
    /// <summary>Doppelklickzeit in ms und Breite/Höhe des Rechtecks, in dem der zweite Klick liegen muss (Pixel).</summary>
    public static (int Ms, int Width, int Height) Read() =>
        ((int)Win32.GetDoubleClickTime(), Win32.GetSystemMetrics(Win32.SM_CXDOUBLECLK), Win32.GetSystemMetrics(Win32.SM_CYDOUBLECLK));
}
