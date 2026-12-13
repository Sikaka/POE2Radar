using System.Globalization;
using POE2Radar.Overlay.Config;
using POE2Radar.Overlay.Items;
using POE2Radar.Overlay.Web;

namespace POE2Radar.Overlay;

public enum ConfigTab
{
    Radar = 0,
    Highlights = 1,
    Visuals = 2,
    Flasks = 3,
}

/// <summary>
/// UI-agnostic state and action controller for the native Direct2D in-game configuration panel.
/// Mutates <see cref="RadarSettings"/> and <see cref="DisplayRules"/> directly so changes stay in sync
/// with the web dashboard, returning <c>true</c> whenever <see cref="RadarSettings.Save"/> is required.
/// </summary>
public sealed class ConfigPanelController
{
    private static readonly string[] HighlightColorPalette =
    [
        "#33FF99",
        "#FFD926",
        "#33E0FF",
        "#FF6688",
        "#FFA633",
        "#B280FF",
        "#FFFFFF",
    ];

    private static readonly string[] FlaskModes = ["Health", "EnergyShield", "Either"];

    private readonly RadarSettings _settings;
    private readonly DisplayRules? _displayRules;
    private readonly Func<bool>? _isAutoFlaskOn;
    private readonly Func<bool>? _toggleAutoFlask;

    public bool IsOpen { get; private set; }
    public ConfigTab ActiveTab { get; private set; } = ConfigTab.Radar;

    public ConfigPanelController(
        RadarSettings settings,
        DisplayRules? displayRules = null,
        Func<bool>? isAutoFlaskOn = null,
        Func<bool>? toggleAutoFlask = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _displayRules = displayRules;
        _isAutoFlaskOn = isAutoFlaskOn;
        _toggleAutoFlask = toggleAutoFlask;
    }

    public bool IsAutoFlaskEnabled => _isAutoFlaskOn?.Invoke() ?? false;

    public void ToggleOpen() => IsOpen = !IsOpen;

    public void Close() => IsOpen = false;

    /// <summary>
    /// Dispatch a <c>cfg:*</c> action from overlay click handling. Returns <c>true</c> when persisted
    /// settings changed and <see cref="RadarSettings.Save"/> should be called by the host.
    /// </summary>
    public bool HandleAction(string? action)
    {
        if (string.IsNullOrWhiteSpace(action) || !action.StartsWith("cfg:", StringComparison.Ordinal))
            return false;

        if (action == "cfg:noop") return false;
        if (action == "cfg:toggle") { IsOpen = !IsOpen; return false; }
        if (action == "cfg:close") { IsOpen = false; return false; }

        if (action.StartsWith("cfg:tab:", StringComparison.Ordinal))
        {
            TrySetTab(action["cfg:tab:".Length..]);
            return false;
        }

        if (action.StartsWith("cfg:open:", StringComparison.Ordinal))
        {
            if (TrySetTab(action["cfg:open:".Length..]))
                IsOpen = true;
            return false;
        }

        if (action.StartsWith("cfg:radar:", StringComparison.Ordinal))
            return HandleRadarAction(action["cfg:radar:".Length..]);

        if (action.StartsWith("cfg:hl:", StringComparison.Ordinal))
            return HandleHighlightAction(action["cfg:hl:".Length..]);

        if (action.StartsWith("cfg:vis:", StringComparison.Ordinal))
            return HandleVisualAction(action["cfg:vis:".Length..]);

        if (action.StartsWith("cfg:flask:", StringComparison.Ordinal))
            return HandleFlaskAction(action["cfg:flask:".Length..]);

        return false;
    }

    private bool TrySetTab(string name)
    {
        switch (name.ToLowerInvariant())
        {
            case "radar": ActiveTab = ConfigTab.Radar; return true;
            case "highlights": ActiveTab = ConfigTab.Highlights; return true;
            case "visuals": ActiveTab = ConfigTab.Visuals; return true;
            case "flasks": ActiveTab = ConfigTab.Flasks; return true;
            default: return false;
        }
    }

    private bool HandleRadarAction(string key)
    {
        switch (key)
        {
            case "terrain":     _settings.ShowTerrain = !_settings.ShowTerrain; return true;
            case "blip":        _settings.ShowPlayerBlip = !_settings.ShowPlayerBlip; return true;
            case "landmarks":   _settings.UseCuratedLandmarks = !_settings.UseCuratedLandmarks; return true;
            case "hidejunk":    _settings.HideJunk = !_settings.HideJunk; return true;
            case "alwaysshow":  _settings.AlwaysShowOverlay = !_settings.AlwaysShowOverlay; return true;
        }

        if (key.StartsWith("fps:", StringComparison.Ordinal) &&
            int.TryParse(key["fps:".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var delta))
        {
            var next = Math.Clamp(_settings.FpsCap + delta, 0, 360);
            if (next == _settings.FpsCap) return false;
            _settings.FpsCap = next;
            return true;
        }

        return false;
    }

    private bool HandleHighlightAction(string sub)
    {
        var hl = (_settings.ItemHighlight ?? ItemHighlightSettings.CreateDefault()).Clone();
        switch (sub)
        {
            case "master":   hl.Enabled = !hl.Enabled; _settings.ItemHighlight = hl; return true;
            case "npc":      hl.HighlightNpc = !hl.HighlightNpc; _settings.ItemHighlight = hl; return true;
            case "stash":    hl.HighlightStash = !hl.HighlightStash; _settings.ItemHighlight = hl; return true;
            case "quickbar": hl.ShowQuickBar = !hl.ShowQuickBar; _settings.ItemHighlight = hl; return true;
            case "reset":
                hl.Rules = ItemHighlightSettings.BuildDefaultCampaignPresets();
                _settings.ItemHighlight = hl;
                return true;
        }

        var parts = sub.Split(':');
        if (parts.Length < 2) return false;

        var op = parts[0];
        var ruleId = parts[1];
        var idx = hl.Rules.FindIndex(r => string.Equals(r.Id, ruleId, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) return false;
        var rule = hl.Rules[idx];

        switch (op)
        {
            case "toggle":
                rule.Enabled = !rule.Enabled;
                _settings.ItemHighlight = hl;
                return true;

            case "scope":
                rule.Scope = rule.Scope switch
                {
                    "Both" => "Npc",
                    "Npc" => "Stash",
                    _ => "Both",
                };
                _settings.ItemHighlight = hl;
                return true;

            case "color":
                var curIdx = Array.FindIndex(HighlightColorPalette,
                    c => string.Equals(c, rule.Color, StringComparison.OrdinalIgnoreCase));
                rule.Color = HighlightColorPalette[(curIdx + 1) % HighlightColorPalette.Length];
                _settings.ItemHighlight = hl;
                return true;

            case "thresh" when parts.Length >= 3 &&
                int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var delta):
                if (!ItemHighlightEvaluator.TryAdjustPrimaryThreshold(rule, delta)) return false;
                _settings.ItemHighlight = hl;
                return true;

            case "move" when parts.Length >= 3 &&
                int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var dir):
                var targetIdx = idx + (dir < 0 ? -1 : 1);
                if (targetIdx < 0 || targetIdx >= hl.Rules.Count) return false;
                (hl.Rules[idx], hl.Rules[targetIdx]) = (hl.Rules[targetIdx], hl.Rules[idx]);
                _settings.ItemHighlight = hl;
                return true;

            default:
                return false;
        }
    }

    private bool HandleVisualAction(string key)
    {
        switch (key)
        {
            case "hpnormal":  _settings.HpBarNormal = !_settings.HpBarNormal; return true;
            case "hpmagic":   _settings.HpBarMagic = !_settings.HpBarMagic; return true;
            case "hprare":    _settings.HpBarRare = !_settings.HpBarRare; return true;
            case "hpunique":  _settings.HpBarUnique = !_settings.HpBarUnique; return true;
            case "chestunique": return ToggleChestRule("Chest · Unique");
            case "chestrare":   return ToggleChestRule("Chest · Rare");
            case "chestmagic":  return ToggleChestRule("Chest · Magic");
            case "chestnormal": return ToggleChestRule("Chest · Normal");
            case "ground":    _settings.GroundItems.Enabled = !_settings.GroundItems.Enabled; return true;
            case "hover":     _settings.HoverPrice.Enabled = !_settings.HoverPrice.Enabled; return true;
        }

        if (key.StartsWith("uniquemin:", StringComparison.Ordinal) &&
            double.TryParse(key["uniquemin:".Length..], NumberStyles.Float, CultureInfo.InvariantCulture, out var uDelta))
        {
            _settings.GroundItems.UniqueMinEx = Math.Clamp(Math.Round(_settings.GroundItems.UniqueMinEx + uDelta, 2), 0.0, 10000.0);
            return true;
        }

        if (key.StartsWith("currmin:", StringComparison.Ordinal) &&
            double.TryParse(key["currmin:".Length..], NumberStyles.Float, CultureInfo.InvariantCulture, out var cDelta))
        {
            _settings.GroundItems.CurrencyMinEx = Math.Clamp(Math.Round(_settings.GroundItems.CurrencyMinEx + cDelta, 2), 0.0, 10000.0);
            return true;
        }

        if (key.StartsWith("hlmin:", StringComparison.Ordinal) &&
            double.TryParse(key["hlmin:".Length..], NumberStyles.Float, CultureInfo.InvariantCulture, out var hDelta))
        {
            _settings.GroundItems.HighlightMinEx = Math.Clamp(Math.Round(_settings.GroundItems.HighlightMinEx + hDelta, 2), 0.0, 10000.0);
            return true;
        }

        return false;
    }

    private bool ToggleChestRule(string ruleName)
    {
        _displayRules?.ToggleByName(ruleName);
        return false; // DisplayRules.ToggleByName already persists display_rules.json independently.
    }

    private bool HandleFlaskAction(string key)
    {
        if (key == "toggle")
        {
            _toggleAutoFlask?.Invoke();
            return false;
        }

        if (key == "mode")
        {
            var curIdx = Array.FindIndex(FlaskModes,
                m => string.Equals(m, _settings.LifeFlaskMode, StringComparison.OrdinalIgnoreCase));
            _settings.LifeFlaskMode = FlaskModes[(curIdx + 1) % FlaskModes.Length];
            return true;
        }

        if (key.StartsWith("life:", StringComparison.Ordinal) &&
            float.TryParse(key["life:".Length..], NumberStyles.Float, CultureInfo.InvariantCulture, out var lDelta))
        {
            _settings.LifeThresholdPct = Math.Clamp(_settings.LifeThresholdPct + lDelta, 0f, 100f);
            return true;
        }

        if (key.StartsWith("es:", StringComparison.Ordinal) &&
            float.TryParse(key["es:".Length..], NumberStyles.Float, CultureInfo.InvariantCulture, out var eDelta))
        {
            _settings.EsThresholdPct = Math.Clamp(_settings.EsThresholdPct + eDelta, 0f, 100f);
            return true;
        }

        if (key.StartsWith("mana:", StringComparison.Ordinal) &&
            float.TryParse(key["mana:".Length..], NumberStyles.Float, CultureInfo.InvariantCulture, out var mDelta))
        {
            _settings.ManaThresholdPct = Math.Clamp(_settings.ManaThresholdPct + mDelta, 0f, 100f);
            return true;
        }

        return false;
    }
}
