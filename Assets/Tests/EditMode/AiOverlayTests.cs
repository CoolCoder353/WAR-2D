using Config;
using NUnit.Framework;
using Unity.Mathematics;
using WAR2D.Ai;
using WAR2D.AiView;
using WAR2D.Dev.Overlays;

/// <summary>v0.21 part 2 §3.2–3.3: the snapshot the F10 overlay and panel draw.</summary>
public class AiOverlayTests
{
    [TearDown]
    public void TearDown() => ConfigLoader.ResetForTests();

    [Test]
    public void TheSnapshotIsTakenOnlyWhileDebugIsOnAndShowsTheBase()
    {
        var world = new AiSandbox(256, 5);
        AiBrain brain = world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced);
        world.ThinkNow();
        world.Run(2.0);
        world.State = GameState.Playing;
        world.Run(10.0);
        var debug = (IAiBrainDebug)brain;
        Assert.That(debug.Snapshot, Is.Null, "off: no snapshot taken");
        debug.DebugEnabled = true;
        world.Run(30.0);
        AiDebugSnapshot s = debug.Snapshot;
        Assert.That(s, Is.Not.Null);
        Assert.That(s.Rows.Exists(r => r.name == "style"), Is.True);
        Assert.That(s.Marks.Exists(m => m.Kind == "hq"), Is.True);
        foreach (AiDebugBlueprint b in s.Blueprints) Assert.That(b.Type, Is.Not.EqualTo(BuildingType.None));
        debug.DebugEnabled = false;
        double at = s.Time;
        world.Run(10.0);
        Assert.That(debug.Snapshot.Time, Is.EqualTo(at), "off again: not refreshed");
    }

    [Test]
    public void TheLayerDrawsABoxPerBlueprintAndALinePerLink()
    {
        var s = new AiDebugSnapshot();
        s.Blueprints.Add(new AiDebugBlueprint { Type = BuildingType.GunTurret, Anchor = new int2(10, 10), Size = new int2(2, 2), State = AiBlueprintState.WaitingBuilder });
        s.Links.Add((new float2(0, 0), new float2(5, 5), "attack"));
        var canvas = new OverlayCanvas();
        AiLayer.DrawSnapshot(s, canvas);
        Assert.That(canvas.Lines.Count, Is.EqualTo(4 + 1), "four sides of the blueprint's box and the link");
    }

    [Test]
    public void ACancelledBlueprintIsDrawnCrossedOutInRed()
    {
        var s = new AiDebugSnapshot();
        s.Blueprints.Add(new AiDebugBlueprint { Type = BuildingType.GunTurret, Anchor = new int2(10, 10), Size = new int2(2, 2), State = AiBlueprintState.Cancelled, Reason = AiCancelReason.Stuck });
        var canvas = new OverlayCanvas();
        AiLayer.DrawSnapshot(s, canvas);
        Assert.That(canvas.Lines.Count, Is.EqualTo(5));
        foreach (var (_, _, c) in canvas.Lines) Assert.That(c, Is.EqualTo(AiLayer.ColourOf(AiBlueprintState.Cancelled)));
    }

    [Test]
    public void ABlueprintsBoxIsDrawnRoundItsFootprintNotFromItsAnchor()
    {
        var s = new AiDebugSnapshot();
        s.Blueprints.Add(new AiDebugBlueprint { Type = BuildingType.Barracks, Anchor = new int2(10, 10), Size = new int2(2, 2), State = AiBlueprintState.Building });
        var canvas = new OverlayCanvas();
        AiLayer.DrawSnapshot(s, canvas);
        int2 lo = Footprint.Start(new int2(10, 10), new int2(2, 2));
        float minX = float.MaxValue, minY = float.MaxValue;
        foreach (var (a, b, _) in canvas.Lines) { minX = math.min(minX, math.min(a.x, b.x)); minY = math.min(minY, math.min(a.y, b.y)); }
        Assert.That(new float2(minX, minY), Is.EqualTo((float2)lo), "the box's corner is the footprint's (as the building stands), not the anchor");
    }

    [Test]
    public void TheOverlayLinesUseAShaderPlayerBuildsInclude()
    {
        string src = System.IO.File.ReadAllText("Assets/Scripts/Dev/Overlays/DebugOverlays.cs");
        Assert.That(src, Does.Not.Contain("Universal Render Pipeline/2D/Sprite-Unlit-Default"),
            "not in player builds: Shader.Find returns null there and every line draws in the magenta error shader");
    }
}
