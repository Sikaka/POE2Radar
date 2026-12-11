using POE2Radar.Core;
using POE2Radar.Core.Game;

namespace POE2Radar.Overlay;

/// <summary>
/// Resolves the PoE2 GameState global-pointer slot via the "Game States" AOB pattern, validated
/// by confirming the full chain resolves to a real local player. Returns the slot address (the
/// thing the RIP-relative instruction points at); deref it each tick to get the live GameState.
/// </summary>
internal static class Bootstrap
{
    public static nint ResolveGameStateSlot(ProcessHandle process, MemoryReader reader)
    {
        Console.WriteLine("Scanning for GameState via 'Game States' AOB pattern...");
        var slots = AobScanner.FindGameStateSlots(process, reader);
        foreach (var slot in slots)
        {
            var live = new Poe2Live(reader, slot);
            if (!live.TryResolve(out _, out _, out var localPlayer)) continue;
            Console.WriteLine($"  GameState slot: 0x{slot:X16}  (LocalPlayer 0x{localPlayer:X16})");
            return slot;
        }

        Console.Error.WriteLine(slots.Count == 0
            ? "No GameState signature candidates in this client."
            : "No GameState candidate resolved to an in-game chain.");
        Console.Error.WriteLine("Make sure you're loaded into a zone (not at login / character select).");
        return 0;
    }
}
