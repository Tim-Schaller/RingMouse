using RingMouse.Core.Config;
using RingMouse.Core.Import;
using RingMouse.Core.Input;
using RingMouse.Core.Profiles;
using Xunit;

namespace RingMouse.Core.Tests;

public class DoubleClickDetectorTests
{
    private const ushort Middle = 0x0052;
    private const ushort Back = 0x0053;
    private static readonly DoubleClickLimits Limits = new(500, 2, 2);

    [Fact]
    public void SecondPress_WithinWindow_IsDetected()
    {
        var d = new DoubleClickDetector();
        Assert.False(d.Press(Middle, 1000, 10, 10, Limits));
        Assert.True(d.Press(Middle, 1400, 11, 9, Limits));
    }

    [Fact]
    public void SecondPress_TooLate_StartsOver()
    {
        var d = new DoubleClickDetector();
        Assert.False(d.Press(Middle, 1000, 0, 0, Limits));
        Assert.False(d.Press(Middle, 1501, 0, 0, Limits)); // zu spät → neuer erster Klick
        Assert.True(d.Press(Middle, 1700, 0, 0, Limits));
    }

    [Fact]
    public void ThirdPress_IsAFirstPressAgain()
    {
        var d = new DoubleClickDetector();
        d.Press(Middle, 1000, 0, 0, Limits);
        Assert.True(d.Press(Middle, 1200, 0, 0, Limits));
        Assert.False(d.Press(Middle, 1300, 0, 0, Limits));
        Assert.True(d.Press(Middle, 1400, 0, 0, Limits));
    }

    [Fact]
    public void OtherButtonInBetween_Resets()
    {
        var d = new DoubleClickDetector();
        d.Press(Middle, 1000, 0, 0, Limits);
        Assert.False(d.Press(Back, 1100, 0, 0, Limits));
        Assert.False(d.Press(Middle, 1200, 0, 0, Limits));
    }

    [Fact]
    public void PointerMovedTooFar_IsNoDoubleClick()
    {
        // Schnelles Mittelklicken auf zwei verschiedene Links darf den Ring nicht öffnen.
        var d = new DoubleClickDetector();
        d.Press(Middle, 1000, 100, 100, Limits);
        Assert.False(d.Press(Middle, 1200, 140, 100, Limits));
    }

    [Fact]
    public void ClockGoingBackwards_IsNoDoubleClick()
    {
        var d = new DoubleClickDetector();
        d.Press(Middle, 1000, 0, 0, Limits);
        Assert.False(d.Press(Middle, 900, 0, 0, Limits));
    }

    [Fact]
    public void Reset_ForgetsTheFirstPress()
    {
        var d = new DoubleClickDetector();
        d.Press(Middle, 1000, 0, 0, Limits);
        d.Reset();
        Assert.False(d.Press(Middle, 1100, 0, 0, Limits));
    }

    [Theory]
    [InlineData(0, 450, 4, 4, 450, 2, 2)]
    [InlineData(300, 450, 4, 4, 300, 2, 2)]
    [InlineData(0, 0, 0, 0, 500, 2, 2)]
    [InlineData(0, 500, 16, 10, 500, 8, 5)]
    public void Limits_FromSystem(int configured, int system, int w, int h, int ms, int tx, int ty) =>
        Assert.Equal(new DoubleClickLimits(ms, tx, ty), DoubleClickLimits.FromSystem(configured, system, w, h));
}

public class DoubleClickHoldConfigTests
{
    private static RingMouseConfig Config()
    {
        var c = TestConfigs.Sample();
        c.DoubleClickHold["0x0052"] = new OpenRingAction { Ring = "main" };
        c.Profiles.Add(new ProfileDefinition { Name = "Off", Processes = ["game.exe"], DoubleClickHold = { ["0x0052"] = new NativeAction() } });
        c.Profiles.Add(new ProfileDefinition { Name = "Keys", Processes = ["excel.exe"], DoubleClickHold = { ["0x0053"] = new KeysAction { Keys = "Ctrl+Z" } } });
        return c;
    }

    [Fact]
    public void Resolver_InheritsAndOverrides()
    {
        var resolver = new ProfileResolver(Config());
        Assert.IsType<OpenRingAction>(resolver.Resolve("notepad.exe").DoubleClickActionFor(0x0052));
        Assert.Null(resolver.Resolve("game.exe").DoubleClickActionFor(0x0052)); // "native" schaltet ab
        var excel = resolver.Resolve("excel.exe");
        Assert.IsType<OpenRingAction>(excel.DoubleClickActionFor(0x0052));
        Assert.IsType<KeysAction>(excel.DoubleClickActionFor(0x0053));
        Assert.Null(resolver.Resolve("notepad.exe").DoubleClickActionFor(0x0053));
    }

    [Fact]
    public void Resolver_ListsGestureControls_WithoutDivertingThem()
    {
        var resolver = new ProfileResolver(Config());
        Assert.Equal(new ushort[] { 0x0052, 0x0053 }, resolver.DoubleClickControls().Order().ToArray());
        Assert.DoesNotContain((ushort)0x0052, resolver.ControlsToDivert());
        Assert.DoesNotContain((ushort)0x0052, resolver.RingControls()); // kein Raw-XY: der Einzelklick bleibt normal
    }

    [Fact]
    public void RoundTrip_KeepsGestures()
    {
        var json = ConfigSerializer.Serialize(Config());
        Assert.Contains("\"doubleClickHold\"", json);
        var parsed = ConfigStore.Parse(json).Config!;
        Assert.IsType<OpenRingAction>(parsed.DoubleClickHold["0X0052"]); // Schlüssel ohne Groß-/Kleinschreibung
        Assert.IsType<NativeAction>(parsed.Profiles[^2].DoubleClickHold["0x0052"]);
    }

    [Fact]
    public void Validator_AcceptsGestureRing_AsTheOnlyRing()
    {
        var c = Config();
        c.Buttons.Clear();
        var issues = ConfigValidator.Validate(c);
        Assert.DoesNotContain(issues, i => i.Severity == IssueSeverity.Error);
        Assert.DoesNotContain(issues, i => i.Path == "buttons");
    }

    [Fact]
    public void Validator_FlagsGesturesThatNeverFire()
    {
        var c = TestConfigs.Sample();
        c.DoubleClickHold["0x00C3"] = new KeysAction { Keys = "Ctrl+C" };   // Sondertaste ohne Einzelbelegung
        c.DoubleClickHold["0x00FD"] = new KeysAction { Keys = "Ctrl+V" };   // erster Klick öffnet schon den Ring
        c.DoubleClickHold["0x0050"] = new KeysAction { Keys = "Ctrl+X" };   // linke Taste
        c.DoubleClickHold["0x0056"] = new SubmenuAction { Ring = "main" };  // nur im Ring erlaubt
        c.DoubleClickHold["0x0053"] = new OpenRingAction { Ring = "missing" };
        var issues = ConfigValidator.Validate(c);
        Assert.Contains(issues, i => i.Path == "doubleClickHold.0x00C3" && i.Severity == IssueSeverity.Warning);
        Assert.Contains(issues, i => i.Path == "doubleClickHold.0x00FD" && i.Severity == IssueSeverity.Warning);
        Assert.Contains(issues, i => i.Path == "doubleClickHold.0x0050" && i.Severity == IssueSeverity.Warning);
        Assert.Contains(issues, i => i.Path == "doubleClickHold.0x0056" && i.Severity == IssueSeverity.Error);
        Assert.Contains(issues, i => i.Path == "doubleClickHold.0x0053.ring" && i.Severity == IssueSeverity.Error);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(400, false)]
    [InlineData(100, true)]
    [InlineData(2000, true)]
    public void Validator_ChecksDoubleClickMs(int ms, bool error)
    {
        var c = TestConfigs.Sample();
        c.General.DoubleClickMs = ms;
        Assert.Equal(error, ConfigValidator.Validate(c).Any(i => i.Path == "general.doubleClickMs"));
    }

    [Fact]
    public void Import_MergesGestures_AndInspectionSeesThem()
    {
        var source = new RingMouseConfig();
        source.DoubleClickHold["0x0052"] = new LaunchAction { Target = "calc.exe", Elevated = true };
        var import = new ImportResult("test") { Config = source };
        Assert.True(import.Available.HasFlag(ImportParts.Buttons));

        var target = Config();
        var merged = ConfigMerge.Apply(target, source, ImportParts.Buttons);
        Assert.IsType<LaunchAction>(merged.DoubleClickHold["0x0052"]);
        Assert.True(ConfigInspection.CountExecutable(source).AnyElevated);
    }
}

public class AutoscrollCheckTests
{
    [Fact]
    public void OwnCursorAfterFirstClick_MeansAutoscroll() =>
        Assert.True(AutoscrollCheck.LikelyStarted(before: 0x10, now: 0x20, nowIsStandard: false));

    [Fact]
    public void SameCursor_IsNoAutoscroll() =>
        Assert.False(AutoscrollCheck.LikelyStarted(0x10, 0x10, false));

    [Fact]
    public void SwitchToStandardCursor_IsNoAutoscroll() =>
        // z.B. Mittelklick auf einen Link: Hand → Pfeil/Sanduhr
        Assert.False(AutoscrollCheck.LikelyStarted(0x10, 0x20, nowIsStandard: true));

    [Theory]
    [InlineData(0, 0x20)]
    [InlineData(0x10, 0)]
    public void UnknownCursor_IsNoAutoscroll(long before, long now) =>
        Assert.False(AutoscrollCheck.LikelyStarted((nint)before, (nint)now, false));
}
