using RingMouse.Platform.Native;

namespace RingMouse.Platform.Input;

/// <summary>Der gerade angezeigte Mauszeiger (systemweit, auch der anderer Programme).</summary>
public static class SystemCursor
{
    // IDC_ARROW, IBEAM, WAIT, CROSS, UPARROW, SIZENWSE…SIZEALL, NO, HAND, APPSTARTING, HELP, PIN, PERSON
    private static readonly int[] StandardIds = [32512, 32513, 32514, 32515, 32516, 32642, 32643, 32644, 32645, 32646, 32648, 32649, 32650, 32651, 32671, 32672];
    private static readonly Lazy<HashSet<nint>> Standard = new(() =>
    {
        var set = new HashSet<nint>();
        foreach (var id in StandardIds)
        {
            var handle = Win32.LoadCursor(IntPtr.Zero, id);
            if (handle != IntPtr.Zero) set.Add(handle);
        }
        return set;
    });

    /// <summary>Handle des aktuellen Zeigers; 0, wenn keiner sichtbar ist oder die Abfrage scheitert.</summary>
    public static nint Current()
    {
        var info = new Win32.CURSORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Win32.CURSORINFO>() };
        return Win32.GetCursorInfo(ref info) && (info.flags & 1) != 0 ? info.hCursor : 0; // 1 = CURSOR_SHOWING
    }

    /// <summary>Einer der Windows-Standardzeiger (Pfeil, Hand, Textcursor, Sanduhr …) – also kein eigener Zeiger einer App.</summary>
    public static bool IsStandard(nint cursor) => Standard.Value.Contains(cursor);
}
