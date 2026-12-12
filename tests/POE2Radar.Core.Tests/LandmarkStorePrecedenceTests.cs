using POE2Radar.Overlay.Web;
using Xunit;

namespace POE2Radar.Core.Tests;

public sealed class LandmarkStorePrecedenceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _storePath;

    public LandmarkStorePrecedenceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"poe2radar-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _storePath = Path.Combine(_tempDir, "landmarks.json");
    }

    [Fact]
    public void Lookup_FallsBackToRadarTargetsAndHonorsUserOverrideAndSuppression()
    {
        var store = new LandmarkStore(_storePath);
        const string area = "G1_1";
        const string path = "Metadata/Terrain/Woods/Lumbermill/EncampmentFront_01.tdt";

        // Default falls back to RadarTargets.json
        Assert.Equal("Clearfell Encampment", store.Lookup(area, path));

        // User override wins
        store.Set(area, "EncampmentFront_01.tdt", "My Custom Exit");
        Assert.Equal("My Custom Exit", store.Lookup(area, path));

        // User null suppression blocks fallback completely
        store.Set(area, "EncampmentFront_01.tdt", null);
        Assert.Null(store.Lookup(area, path));

        // Removing user override restores fallback
        store.Remove(area, "EncampmentFront_01.tdt");
        Assert.Equal("Clearfell Encampment", store.Lookup(area, path));

        // User suppression stored as normalized .tdt also suppresses raw .tdtx:suffix path
        store.Set(area, "Metadata/Terrain/Woods/Lumbermill/EncampmentFront_01.tdt", null);
        Assert.Null(store.Lookup(area, "Metadata/Terrain/Woods/Lumbermill/EncampmentFront_01.tdtx:1-y:0"));

        // Global "*" user override applies across areas and ExportJson reflects user edits cleanly
        store.Remove(area, "Metadata/Terrain/Woods/Lumbermill/EncampmentFront_01.tdt");
        store.Set("*", "EncampmentFront_01.tdt", "Global Override");
        Assert.Equal("Global Override", store.Lookup(area, path));
        Assert.Contains(store.All(), e => e.Area == "*" && e.Pattern == "EncampmentFront_01.tdt" && e.Source == "user");
        Assert.Contains("Global Override", store.ExportJson());

        // 3-arg Lookup resolves short tileName fallback and honors user override/suppression on short tileName
        Assert.Equal("Stairs Up", store.Lookup("MapSunTemple_1", "Metadata/Terrain/Other.tdt", "stairsup"));
        store.Set("MapSunTemple_1", "stairsup", "Custom Stairs");
        Assert.Equal("Custom Stairs", store.Lookup("MapSunTemple_1", "Metadata/Terrain/Other.tdt", "stairsup"));
        store.Set("MapSunTemple_1", "stairsup", null);
        Assert.Null(store.Lookup("MapSunTemple_1", "Metadata/Terrain/Other.tdt", "stairsup"));

        // LookupRoom falls back to RadarTargetCatalog and honors user suppression
        const string exitRoom = "Metadata/Terrain/Gallows/Act1/1_14/Rooms/Unique/exit_1.arm";
        Assert.Equal("Exit", store.LookupRoom("G1_14", exitRoom));
        store.Set("G1_14", "exit_1.arm", null);
        Assert.Null(store.LookupRoom("G1_14", exitRoom));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); }
        catch { /* best-effort temp cleanup */ }
    }
}
