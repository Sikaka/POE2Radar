using System.Text.Json;
using POE2Radar.Overlay;
using POE2Radar.Overlay.Config;
using POE2Radar.Overlay.Items;
using POE2Radar.Overlay.Web;
using Xunit;

namespace POE2Radar.Core.Tests;

public sealed class InGameConfigPanelTests : IDisposable
{
    private readonly string _tempDir;

    public InGameConfigPanelTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"poe2radar-cfgpanel-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private (RadarSettings settings, DisplayRules rules, ConfigPanelController ctrl, Func<bool> getFlask) CreateController()
    {
        var settings = new RadarSettings
        {
            ItemHighlight = ItemHighlightSettings.CreateDefault(),
            ItemHighlightSeeded = true,
        };
        var rules = new DisplayRules(Path.Combine(_tempDir, "display_rules.json"));
        rules.Replace(DisplayRules.BuildDefault(settings.Styles, settings.ShowMonsters, Array.Empty<WatchedEntry>()));
        var flaskOn = false;
        var ctrl = new ConfigPanelController(
            settings,
            rules,
            isAutoFlaskOn: () => flaskOn,
            toggleAutoFlask: () => { flaskOn = !flaskOn; return flaskOn; });
        return (settings, rules, ctrl, () => flaskOn);
    }

    [Fact]
    public void ToggleOpenCloseAndTabSwitch_DoNotMarkSettingsDirty()
    {
        var (_, _, ctrl, _) = CreateController();

        Assert.False(ctrl.IsOpen);
        Assert.Equal(ConfigTab.Radar, ctrl.ActiveTab);

        Assert.False(ctrl.HandleAction("cfg:toggle"));
        Assert.True(ctrl.IsOpen);

        Assert.False(ctrl.HandleAction("cfg:tab:highlights"));
        Assert.Equal(ConfigTab.Highlights, ctrl.ActiveTab);

        Assert.False(ctrl.HandleAction("cfg:open:visuals"));
        Assert.True(ctrl.IsOpen);
        Assert.Equal(ConfigTab.Visuals, ctrl.ActiveTab);

        Assert.False(ctrl.HandleAction("cfg:close"));
        Assert.False(ctrl.IsOpen);

        Assert.False(ctrl.HandleAction("cfg:open:flasks"));
        Assert.True(ctrl.IsOpen);
        Assert.Equal(ConfigTab.Flasks, ctrl.ActiveTab);
    }

    [Fact]
    public void RadarTabActions_ToggleLiveSettingsAndClampFps()
    {
        var (settings, _, ctrl, _) = CreateController();

        Assert.True(ctrl.HandleAction("cfg:radar:terrain"));
        Assert.False(settings.ShowTerrain);

        Assert.True(ctrl.HandleAction("cfg:radar:blip"));
        Assert.False(settings.ShowPlayerBlip);

        Assert.True(ctrl.HandleAction("cfg:radar:landmarks"));
        Assert.False(settings.UseCuratedLandmarks);

        Assert.True(ctrl.HandleAction("cfg:radar:hidejunk"));
        Assert.True(settings.HideJunk);

        Assert.True(ctrl.HandleAction("cfg:radar:alwaysshow"));
        Assert.True(settings.AlwaysShowOverlay);

        Assert.True(ctrl.HandleAction("cfg:radar:fps:+60"));
        Assert.Equal(60, settings.FpsCap);

        Assert.True(ctrl.HandleAction("cfg:radar:fps:+500"));
        Assert.Equal(360, settings.FpsCap);

        Assert.True(ctrl.HandleAction("cfg:radar:fps:-500"));
        Assert.Equal(0, settings.FpsCap);
    }

    [Fact]
    public void HighlightsTabActions_ManageRulesScopeThresholdColorPriorityAndReset()
    {
        var (settings, _, ctrl, _) = CreateController();

        Assert.True(ctrl.HandleAction("cfg:hl:master"));
        Assert.False(settings.ItemHighlight.Enabled);
        Assert.True(ctrl.HandleAction("cfg:hl:npc"));
        Assert.False(settings.ItemHighlight.HighlightNpc);
        Assert.True(ctrl.HandleAction("cfg:hl:stash"));
        Assert.False(settings.ItemHighlight.HighlightStash);

        Assert.True(ctrl.HandleAction("cfg:hl:toggle:ms-boots"));
        Assert.False(settings.ItemHighlight.Rules.First(r => r.Id == "ms-boots").Enabled);

        Assert.True(ctrl.HandleAction("cfg:hl:scope:ms-boots"));
        Assert.Equal("Npc", settings.ItemHighlight.Rules.First(r => r.Id == "ms-boots").Scope);
        Assert.True(ctrl.HandleAction("cfg:hl:scope:ms-boots"));
        Assert.Equal("Stash", settings.ItemHighlight.Rules.First(r => r.Id == "ms-boots").Scope);
        Assert.True(ctrl.HandleAction("cfg:hl:scope:ms-boots"));
        Assert.Equal("Both", settings.ItemHighlight.Rules.First(r => r.Id == "ms-boots").Scope);

        Assert.True(ctrl.HandleAction("cfg:hl:thresh:ms-boots:+5"));
        Assert.True(ItemHighlightEvaluator.TryGetPrimaryThreshold(
            settings.ItemHighlight.Rules.First(r => r.Id == "ms-boots"), out var newThresh));
        Assert.Equal(15, newThresh);

        Assert.True(ctrl.HandleAction("cfg:hl:thresh:salvage:+1"));
        var salvage = settings.ItemHighlight.Rules.First(r => r.Id == "salvage");
        Assert.Equal(0, salvage.MinQuality);
        Assert.Equal(2, salvage.MinSockets);

        var prevColor = settings.ItemHighlight.Rules.First(r => r.Id == "ms-boots").Color;
        Assert.True(ctrl.HandleAction("cfg:hl:color:ms-boots"));
        Assert.NotEqual(prevColor, settings.ItemHighlight.Rules.First(r => r.Id == "ms-boots").Color);

        // Move second rule up to index 0, and moving index 0 up further safely no-ops.
        var secondId = settings.ItemHighlight.Rules[1].Id;
        Assert.True(ctrl.HandleAction($"cfg:hl:move:{secondId}:-1"));
        Assert.Equal(secondId, settings.ItemHighlight.Rules[0].Id);
        Assert.False(ctrl.HandleAction($"cfg:hl:move:{secondId}:-1"));

        Assert.True(ctrl.HandleAction("cfg:hl:reset"));
        Assert.Equal("ms-boots", settings.ItemHighlight.Rules[0].Id);
        Assert.True(settings.ItemHighlight.Rules[0].Enabled);
    }

    [Fact]
    public void VisualsAndFlasksActions_UpdateHpChestsPricingAndFlaskThresholds()
    {
        var (settings, rules, ctrl, getFlask) = CreateController();

        Assert.True(ctrl.HandleAction("cfg:vis:hpnormal"));
        Assert.True(settings.HpBarNormal);

        Assert.False(ctrl.HandleAction("cfg:vis:chestrare"));
        Assert.False(rules.All.First(r => r.Name == "Chest · Rare").Enabled);

        Assert.True(ctrl.HandleAction("cfg:vis:ground"));
        Assert.False(settings.GroundItems.Enabled);

        Assert.True(ctrl.HandleAction("cfg:vis:uniquemin:+2"));
        Assert.Equal(7.0, settings.GroundItems.UniqueMinEx);

        Assert.True(ctrl.HandleAction("cfg:vis:currmin:+1"));
        Assert.Equal(2.0, settings.GroundItems.CurrencyMinEx);

        Assert.True(ctrl.HandleAction("cfg:vis:hlmin:+5"));
        Assert.Equal(15.0, settings.GroundItems.HighlightMinEx);

        Assert.True(ctrl.HandleAction("cfg:vis:hover"));
        Assert.False(settings.HoverPrice.Enabled);

        Assert.False(ctrl.HandleAction("cfg:flask:toggle")); // runtime toggle only, no settings save required
        Assert.True(getFlask());

        Assert.True(ctrl.HandleAction("cfg:flask:mode"));
        Assert.Equal("EnergyShield", settings.LifeFlaskMode);

        var prevLife = settings.LifeThresholdPct;
        Assert.True(ctrl.HandleAction("cfg:flask:life:+10"));
        Assert.Equal(prevLife + 10f, settings.LifeThresholdPct);
        Assert.True(ctrl.HandleAction("cfg:flask:es:-100"));
        Assert.Equal(0f, settings.EsThresholdPct);
        Assert.True(ctrl.HandleAction("cfg:flask:mana:+100"));
        Assert.Equal(100f, settings.ManaThresholdPct);

        // Unknown / malformed actions never throw and return false.
        Assert.False(ctrl.HandleAction(""));
        Assert.False(ctrl.HandleAction("cfg:noop"));
        Assert.False(ctrl.HandleAction("cfg:unknown:foo"));
        Assert.False(ctrl.HandleAction("cfg:hl:thresh:missing:+5"));
    }

    [Fact]
    public void HighlightMoveUsesCopyOnWriteAndSettingsRoundTripSanitizes()
    {
        var (settings, _, ctrl, _) = CreateController();
        var originalListRef = settings.ItemHighlight.Rules;
        var firstBefore = originalListRef[0].Id;
        var secondId = originalListRef[1].Id;

        Assert.True(ctrl.HandleAction($"cfg:hl:move:{secondId}:-1"));
        Assert.NotSame(originalListRef, settings.ItemHighlight.Rules);
        Assert.Equal(firstBefore, originalListRef[0].Id);
        Assert.Equal(secondId, settings.ItemHighlight.Rules[0].Id);

        var camelOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var json = JsonSerializer.Serialize(new ItemHighlightSettings
        {
            Enabled = true,
            Rules = new()
            {
                new ItemHighlightRule
                {
                    Id = "  bad id  ",
                    Name = "Test",
                    Badge = "BadgeTooLongForSlot",
                    Scope = "npc",
                    Color = "not-a-hex",
                    MinQuality = 99,
                    MinSockets = -2,
                },
            },
        }, camelOptions);

        var decoded = JsonSerializer.Deserialize<ItemHighlightSettings>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        decoded.Sanitize();
        Assert.Single(decoded.Rules);
        Assert.Equal("bad id", decoded.Rules[0].Id);
        Assert.Equal("Npc", decoded.Rules[0].Scope);
        Assert.Equal("#FFD926", decoded.Rules[0].Color);
        Assert.Equal(30, decoded.Rules[0].MinQuality);
        Assert.Equal(0, decoded.Rules[0].MinSockets);
        Assert.True(decoded.Rules[0].Badge.Length <= 12);
    }
}
