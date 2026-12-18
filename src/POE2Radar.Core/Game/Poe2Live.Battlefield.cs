using System.Globalization;

namespace POE2Radar.Core.Game;

public static class Poe2Battlefield
{
    public sealed record TroopInfo(string Id, string Name, string Description, IReadOnlyList<string> Properties,
        IReadOnlyList<string> Tags, IReadOnlyList<string> Resistances);
    public sealed record PlayerSlot(int SlotIndex, int Count, TroopInfo Troop, float X, float Y, float W, float H);
    public sealed record EnemySquad(int Lane, bool IsFront, int Count, TroopInfo Troop);
    public sealed record Snapshot(bool Open, bool SiegeAvailable, int PlayerPower, int EnemyPower,
        IReadOnlyList<PlayerSlot> PlayerSlots, IReadOnlyList<EnemySquad> EnemySquads);
    public static readonly Snapshot Closed = new(false, false, 0, 0, [], []);
}

public sealed partial class Poe2Live
{
    private nint _battlefieldRoot;
    private nint _battlefieldPanel;
    private nint _battlefieldEnemyGrid;
    private nint _battlefieldEnemyPower;
    private long _battlefieldRetryAt;
    private long _battlefieldEnemyRetryAt;
    private readonly Dictionary<nint, Poe2Battlefield.TroopInfo> _battlefieldTroops = new();

    /// <summary>Read the visible planning screen. All UI and troop table access is passive.</summary>
    public Poe2Battlefield.Snapshot ReadBattlefield(nint inGameState, float width, float height)
    {
        var root = Ptr(inGameState + Poe2.InGameState.UiRoot);
        if (root != _battlefieldRoot)
        {
            _battlefieldRoot = root;
            ClearBattlefield();
            _battlefieldRetryAt = 0;
        }
        if (root == 0) return Poe2Battlefield.Closed;
        if (!IsBattlefieldPanel(_battlefieldPanel, root))
        {
            ClearBattlefield();
            var now = Environment.TickCount64;
            if (now < _battlefieldRetryAt || !ChildSpan(root, out var children, out var childCount)) return Poe2Battlefield.Closed;
            _battlefieldRetryAt = now + 250;
            for (var i = 0; i < Math.Min(childCount, 512); i++)
            {
                var candidate = Ptr(children + i * 8);
                if (!IsBattlefieldPanel(candidate, root)) continue;
                _battlefieldPanel = candidate;
                break;
            }
        }
        if (_battlefieldPanel == 0) return Poe2Battlefield.Closed;

        var rosterPanel = BattlefieldChild(_battlefieldPanel, 5);
        var bar = BattlefieldChild(rosterPanel, 0);
        var roster = BattlefieldChild(bar, 1);
        if (!ChildSpan(roster, out var first, out var count) || count is < 1 or > 8) return Poe2Battlefield.Closed;

        var players = new List<Poe2Battlefield.PlayerSlot>();
        for (var i = 0; i < count; i++)
        {
            var slot = Ptr(first + i * 8);
            if (ReadBattlefieldSlot(slot) is not { } troop) continue;
            if (!TryUiElementRect(slot, width, height, out var x, out var y, out var w, out var h)) continue;
            players.Add(new(i + 1, troop.Count, troop.Troop, x, y, w, h));
        }
        if (!players.Any(p => p.Count > 0)) return Poe2Battlefield.Closed;

        if (!IsBattlefieldEnemyGrid(_battlefieldEnemyGrid) && Environment.TickCount64 >= _battlefieldEnemyRetryAt)
        {
            _battlefieldEnemyRetryAt = Environment.TickCount64 + 1000;
            FindBattlefieldEnemyGrid(root);
        }
        var enemies = new List<Poe2Battlefield.EnemySquad>();
        if (ChildSpan(_battlefieldEnemyGrid, out var enemyFirst, out var enemyCount) && enemyCount == 8)
        {
            for (var i = 0; i < enemyCount; i++)
            {
                if (ReadBattlefieldSlot(Ptr(enemyFirst + i * 8)) is { Count: > 0 } enemy)
                    enemies.Add(new(i % 4, i >= 4, enemy.Count, enemy.Troop));
            }
        }
        // No enemy data means there's no reliable matchup to advise on. Let the game's UI stand alone.
        if (enemies.Count == 0) return Poe2Battlefield.Closed;
        var playerPower = BattlefieldNumber(BattlefieldChild(BattlefieldChild(bar, 2), 1));
        var enemyPower = BattlefieldNumber(_battlefieldEnemyPower);
        var siege = BattlefieldVisible(BattlefieldChild(rosterPanel, 1));
        return new(true, siege, playerPower, enemyPower, players, enemies);
    }

    private void ClearBattlefield()
    {
        _battlefieldPanel = _battlefieldEnemyGrid = _battlefieldEnemyPower = 0;
        _battlefieldEnemyRetryAt = 0;
        _battlefieldTroops.Clear();
    }

    private bool IsBattlefieldPanel(nint panel, nint root)
    {
        if (!BattlefieldVisible(panel) || Ptr(panel + Poe2.UiElement.Self) != panel ||
            Ptr(panel + Poe2.UiElement.Parent) != root) return false;
        var title = BattlefieldChild(BattlefieldChild(panel, 1), 0);
        var button = BattlefieldChild(BattlefieldChild(BattlefieldChild(panel, 2), 0), 0);
        return BattlefieldTextIs(title, "Battlefield") || BattlefieldTextIs(button, "Start Battle");
    }

    private bool BattlefieldTextIs(nint el, string text) => el != 0 &&
        string.Equals(ReadStdWString(el + Poe2.UiElement.Text).Trim(), text, StringComparison.OrdinalIgnoreCase);

    private bool BattlefieldVisible(nint el) => el != 0 &&
        _reader.TryReadStruct<uint>(el + Poe2.UiElement.Flags, out var flags) &&
        (flags & (1u << Poe2.UiElement.FlagVisibleBit)) != 0;

    private nint BattlefieldChild(nint el, int index)
    {
        if (el == 0 || !ChildSpan(el, out var first, out var count) || index < 0 || index >= count) return 0;
        var child = Ptr(first + index * 8);
        return child != 0 && Ptr(child + Poe2.UiElement.Self) == child ? child : 0;
    }

    private int BattlefieldNumber(nint el)
    {
        if (el == 0) return 0;
        var text = ReadStdWString(el + Poe2.UiElement.Text).Replace(",", "").Replace(" ", "");
        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number > 0 ? number : 0;
    }

    private bool IsBattlefieldEnemyGrid(nint grid)
    {
        if (grid == 0 || Ptr(grid + Poe2.UiElement.Self) != grid || !ChildSpan(grid, out var first, out var count) || count != 8) return false;
        for (var i = 0; i < 8; i++)
            if (ReadBattlefieldSlot(Ptr(first + i * 8)) is not null) return true;
        return false;
    }

    private void FindBattlefieldEnemyGrid(nint root)
    {
        _battlefieldEnemyGrid = _battlefieldEnemyPower = 0;
        // The preview card can survive under a hidden World panel after entering the battlefield.
        // Test the known World subtree first, then the neighbouring child layout from the 1.0 fork.
        foreach (var index in new[] { Poe2.AtlasPanel.UiRootChildIndex, Poe2.AtlasPanel.UiRootChildIndex - 1 })
        {
            var world = BattlefieldChild(root, index);
            var preview = BattlefieldChild(BattlefieldChild(BattlefieldChild(world, 20), 1), 25);
            var grid = BattlefieldChild(BattlefieldChild(preview, 2), 0);
            if (!IsBattlefieldEnemyGrid(grid)) continue;
            _battlefieldEnemyGrid = grid;
            _battlefieldEnemyPower = BattlefieldChild(BattlefieldChild(BattlefieldChild(BattlefieldChild(preview, 1), 0), 0), 2);
            return;
        }

        // A bounded fallback checks the actual preview label and its nearby troop grids, so a changed
        // nested child index cannot cause a random inventory grid to be treated as an enemy army.
        var queue = new Queue<(nint Element, int Depth)>();
        var seen = new HashSet<nint>();
        queue.Enqueue((root, 0));
        while (queue.TryDequeue(out var entry) && seen.Count < 3500)
        {
            var (element, depth) = entry;
            if (element == 0 || depth > 9 || !seen.Add(element) || Ptr(element + Poe2.UiElement.Self) != element) continue;
            var text = ReadStdWString(element + Poe2.UiElement.Text);
            if (text.StartsWith("Enemy Power", StringComparison.OrdinalIgnoreCase))
            {
                var parent = Ptr(element + Poe2.UiElement.Parent);
                var ancestor = parent;
                for (var up = 0; up < 5 && ancestor != 0 && ancestor != root; up++)
                {
                    if (ChildSpan(ancestor, out var children, out var count))
                        for (var i = 0; i < Math.Min(count, 32); i++)
                        {
                            var grid = BattlefieldChild(Ptr(children + i * 8), 0);
                            if (!IsBattlefieldEnemyGrid(grid)) continue;
                            _battlefieldEnemyGrid = grid;
                            _battlefieldEnemyPower = BattlefieldChild(parent, 2);
                            return;
                        }
                    ancestor = Ptr(ancestor + Poe2.UiElement.Parent);
                }
            }
            if (ChildSpan(element, out var first, out var size) && size <= 128)
                for (var i = 0; i < size; i++) queue.Enqueue((Ptr(first + i * 8), depth + 1));
        }
    }

    private (Poe2Battlefield.TroopInfo Troop, int Count)? ReadBattlefieldSlot(nint slot)
    {
        var portrait = BattlefieldChild(slot, 0);
        if (portrait == 0) return null;
        var holder = Ptr(portrait + Poe2.Battlefield.TroopHolder);
        var row = Ptr(portrait + Poe2.Battlefield.TroopRow);
        var fileName = holder == 0 ? 0 : Ptr(holder + Poe2.AreaInfo.FileName);
        if (row == 0 || fileName == 0 || !string.Equals(_reader.ReadStringUtf16(fileName, 64),
                "Data/Balance/ConquerorsTroopTypes.dat", StringComparison.OrdinalIgnoreCase)) return null;
        if (!_battlefieldTroops.TryGetValue(row, out var info))
        {
            var bytes = new byte[Poe2.Battlefield.TroopStride];
            if (_reader.TryReadBytes(row, bytes) != bytes.Length) return null;
            var id = BattlefieldRowText(bytes, Poe2.Battlefield.TroopId, 64);
            var name = BattlefieldRowText(bytes, Poe2.Battlefield.TroopName, 64);
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name)) return null;
            info = new Poe2Battlefield.TroopInfo(id, name, BattlefieldRowText(bytes, Poe2.Battlefield.TroopDescription, 192),
                BattlefieldRefs(bytes, Poe2.Battlefield.TroopProperties), BattlefieldRefs(bytes, Poe2.Battlefield.TroopTags),
                BattlefieldRefs(bytes, Poe2.Battlefield.TroopResistances));
            _battlefieldTroops[row] = info;
        }
        return (info, BattlefieldNumber(BattlefieldChild(portrait, 0)));
    }

    private string BattlefieldRowText(byte[] row, int offset, int maxChars)
    {
        var pointer = (nint)BitConverter.ToInt64(row, offset);
        return pointer >= 0x10000 && pointer < 0x7FFFFFFFFFFF ? _reader.ReadStringUtf16(pointer, maxChars) : "";
    }

    private string[] BattlefieldRefs(byte[] row, int offset)
    {
        var count = BitConverter.ToInt64(row, offset);
        var pointer = (nint)BitConverter.ToInt64(row, offset + 8);
        if (count is < 1 or > 24 || pointer < 0x10000 || pointer >= 0x7FFFFFFFFFFF) return [];
        var names = new List<string>((int)count);
        for (var i = 0; i < count; i++)
        {
            var reference = Ptr(pointer + i * 16);
            if (reference == 0) continue;
            var text = Ptr(reference);
            if (text == 0) continue;
            var name = _reader.ReadStringUtf16(text, 64);
            if (name.Length > 0) names.Add(name);
        }
        return names.ToArray();
    }
}
