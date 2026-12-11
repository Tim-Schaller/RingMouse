namespace RingMouse.Core.Input;

/// <summary>
/// Erkennt, ob der erste Mittelklick eines "Doppelklick + Halten" in der App das Autoscrollen gestartet hat
/// (Browser, Office: Scroll-Kompass). Merkmal: Die App hat den Mauszeiger zwischen erstem und zweitem Drücken
/// gegen einen eigenen Zeiger getauscht. Ein Wechsel auf einen Windows-Standardzeiger (Hand, Pfeil, Sanduhr …)
/// zählt nicht – den gibt es auch nach einem Mittelklick auf einen Link.
/// </summary>
public static class AutoscrollCheck
{
    /// <param name="before">Zeiger beim ersten Drücken (0 = unbekannt/unsichtbar).</param>
    /// <param name="now">Zeiger beim zweiten Drücken (0 = unbekannt/unsichtbar).</param>
    /// <param name="nowIsStandard">Der jetzige Zeiger ist ein Windows-Standardzeiger.</param>
    public static bool LikelyStarted(nint before, nint now, bool nowIsStandard) =>
        before != 0 && now != 0 && before != now && !nowIsStandard;
}
