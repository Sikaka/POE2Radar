using POE2Radar.Core;
using POE2Radar.Core.Game;

namespace POE2Radar.Research;

/// <summary>
/// Finds the GameState root without requiring a character in an area, then optionally
/// recovers the AreaInstance and LocalPlayer hops after entering a zone.
/// </summary>
internal static class Recovery
{
    // cmp [rip+rel32], rbp — the shape only; no trailing jump displacement.
    private static readonly byte?[] CmpRipRbp = [0x48, 0x39, 0x2D, null, null, null, null];

    // NOTE: no alignment requirement. PoE2 stores raw pointers into string blobs and into the
    // middle of buffers (WorldAreas row strings, terrain StdVector end pointers), so demanding
    // 8-byte alignment silently hides exactly the fields a post-patch hunt is looking for.
    private static bool Plausible(nint p) => p >= 0x10000 && p < 0x7FFFFFFFFFFF;

    /// <summary>Non-throwing pointer read; 0 when the page is unmapped or the value is junk.</summary>
    private static nint Ptr(MemoryReader reader, nint addr)
        => reader.TryReadStruct<nint>(addr, out var p) && Plausible(p) ? p : 0;

    public static int Run(ProcessHandle process, MemoryReader reader, bool deep, bool rootOnly)
    {
        Console.WriteLine("\n=== CHAIN RECOVERY ===\n");

        var sections = AobScanner.ReadExecutableSections(process, reader);
        var committedSlots = new HashSet<nint>();
        foreach (var (sectionBase, bytes) in sections)
            foreach (var pattern in AobPatterns.GameStateRefs)
                foreach (var off in AobScanner.FindPattern(bytes, pattern.Bytes))
                    committedSlots.Add(AobScanner.ResolveRipRelative(sectionBase, off, pattern.DispOffset, pattern.InstrLen, bytes));

        var slots = new List<nint>();
        foreach (var (secBase, bytes) in sections)
            foreach (var off in AobScanner.FindPattern(bytes, CmpRipRbp))
            {
                var slot = AobScanner.ResolveRipRelative(secBase, off, 3, 7, bytes);
                if (slot >= process.MainModuleBase && slot < process.MainModuleBase + (nint)process.MainModuleSize)
                    slots.Add(slot);
            }
        slots = slots.Distinct().ToList();
        Console.WriteLine($"Relaxed 'cmp [rip+rel32], rbp' matches: {slots.Count} distinct slots");

        // State objects carry a vtable in the executable image. Checking the first virtual
        // method filters integers and unrelated heap pointers, even on the login screen.
        var roots = new List<(nint Slot, nint Gs, int Valid)>();
        foreach (var slot in slots)
        {
            var gs = Ptr(reader, slot);
            if (!Plausible(gs)) continue;
            var seen = new HashSet<nint>();
            for (var i = 0; i < Poe2.GameState.StateSlotCount; i++)
            {
                var p = Ptr(reader, gs + Poe2.GameState.States + i * Poe2.GameState.StateSlotStride);
                var vtable = p == 0 ? 0 : Ptr(reader, p);
                if (vtable < process.MainModuleBase || vtable >= process.MainModuleBase + (nint)process.MainModuleSize)
                    continue;
                var method = Ptr(reader, vtable);
                if (sections.Any(section => method >= section.Address && method < section.Address + section.Bytes.Length))
                    seen.Add(p);
            }
            if (seen.Count >= 6) roots.Add((slot, gs, seen.Count));
        }
        Console.WriteLine($"Slots passing GameState structural check: {roots.Count}");
        foreach (var r in roots)
            Console.WriteLine($"  module+0x{r.Slot - process.MainModuleBase:X} -> GameState 0x{r.Gs:X16}  " +
                              $"({r.Valid} state objects; overlay signature: {(committedSlots.Contains(r.Slot) ? "match" : "miss")})");

        if (roots.Count == 0)
        {
            Console.WriteLine("\nNo GameState-shaped root found. Check the signature and GameState state-list layout.");
            return 1;
        }
        if (rootOnly) return roots.Count == 1 ? 0 : 1;

        // Stage 1 — do the COMMITTED offsets still work from any of these slots?
        Console.WriteLine("\n--- Stage 1: committed offsets ---");
        var committedResolved = false;
        foreach (var r in roots)
        {
            var live = new Poe2Live(reader, r.Slot);
            if (live.TryResolve(out var igs, out var ai, out var lp))
            {
                Console.WriteLine("  CHAIN OK with committed offsets.");
                Console.WriteLine($"    slot          0x{r.Slot:X16}");
                Console.WriteLine($"    InGameState   0x{igs:X16}");
                Console.WriteLine($"    AreaInstance  0x{ai:X16}");
                Console.WriteLine($"    LocalPlayer   0x{lp:X16}");
                Console.WriteLine($"    AreaCode      {live.AreaCode(ai)}   Level {live.AreaLevel(ai)}  Hash 0x{live.AreaHash(ai):X8}");
                Console.WriteLine(committedSlots.Contains(r.Slot)
                    ? "  Overlay signature and configured chain agree. Check the remaining fields with --verify-fields."
                    : "  The configured chain works. The overlay signature missed this slot.");
                committedResolved = true;
                if (!deep) return 0;
            }
        }
        if (!committedResolved)
            Console.WriteLine("  Configured chain did not resolve. A loaded character is required.");

        // Stage 2 — brute-force the three hops.
        Console.WriteLine("\n--- Stage 2: brute-force InGameState -> AreaInstance -> LocalPlayer ---");
        foreach (var r in roots)
        {
            var igsList = new List<(string Src, nint Ptr)>();
            var vec = Ptr(reader, r.Gs + Poe2.GameState.CurrentStatePtr);
            if (Plausible(vec))
            {
                var f = Ptr(reader, vec);
                if (Plausible(f)) igsList.Add(("CurrentStateVec[0]", f));
            }
            for (var i = 0; i < Poe2.GameState.StateSlotCount; i++)
            {
                var p = Ptr(reader, r.Gs + Poe2.GameState.States + i * Poe2.GameState.StateSlotStride);
                if (Plausible(p)) igsList.Add(($"States[{i}]", p));
            }

            foreach (var (src, igs) in igsList.DistinctBy(x => x.Ptr))
            {
                var igsBlock = new byte[0x800];
                var igsRead = reader.TryReadBytes(igs, igsBlock);

                for (var aiOff = 0; aiOff + 8 <= igsRead; aiOff += 8)
                {
                    var ai = (nint)BitConverter.ToInt64(igsBlock, aiOff);
                    if (!Plausible(ai)) continue;

                    var aiBlock = new byte[0xB00];
                    var areaRead = reader.TryReadBytes(ai, aiBlock);

                    for (var lpOff = 0; lpOff + 8 <= areaRead; lpOff += 8)
                    {
                        var lp = (nint)BitConverter.ToInt64(aiBlock, lpOff);
                        if (!Plausible(lp)) continue;
                        // Entity shape: Details @+0x08 and ComponentList @+0x10 both heap pointers.
                        var details = Ptr(reader, lp + Poe2.Entity.EntityDetailsPtr);
                        if (!Plausible(details)) continue;
                        if (!Plausible(Ptr(reader, lp + Poe2.Entity.ComponentList))) continue;

                        var meta = ReadStdWString(reader, details + Poe2.EntityDetails.Name);
                        if (!meta.StartsWith("Metadata/Characters/", StringComparison.Ordinal)) continue;

                        Console.WriteLine($"  HIT  slot 0x{r.Slot:X16}  via {src}");
                        Console.WriteLine($"      InGameState.AreaInstanceData = 0x{aiOff:X3}   (committed 0x{Poe2.InGameState.AreaInstanceData:X3})");
                        Console.WriteLine($"      AreaInstance+0x{lpOff:X3} contains a character entity; check for a vector header before the inline buffer.");
                        Console.WriteLine($"      InGameState 0x{igs:X16}  AreaInstance 0x{ai:X16}  LocalPlayer 0x{lp:X16}");
                        Console.WriteLine($"      metadata: {meta}");
                        DumpAreaInstanceCandidates(reader, aiBlock);
                        return 0;
                    }
                }
            }
        }

        Console.WriteLine("  no LocalPlayer-shaped entity found under any candidate.");
        return committedResolved ? 0 : 1;
    }

    /// <summary>
    /// Print independent area-header candidates.
    /// </summary>
    private static void DumpAreaInstanceCandidates(MemoryReader reader, byte[] aiBlock)
    {
        // AreaInfoPtr: find the offset whose target's first qword is a UTF-16 area code.
        Console.WriteLine("      AreaInfoPtr candidates (target -> area code string):");
        for (var off = 0; off + 8 <= Math.Min(aiBlock.Length, 0x200); off += 8)
        {
            var p = (nint)BitConverter.ToInt64(aiBlock, off);
            if (!Plausible(p)) continue;
            var s = Ptr(reader, p);
            if (!Plausible(s)) continue;
            var code = reader.ReadStringUtf16(s, 32);
            if (code.Length is >= 3 and <= 31 && code.All(c => char.IsLetterOrDigit(c) || c == '_'))
                Console.WriteLine($"        +0x{off:X3} -> \"{code}\"{(off == Poe2.AreaInstance.AreaInfoPtr ? "   (committed)" : "")}");
        }
    }

    private static string ReadStdWString(MemoryReader reader, nint addr)
    {
        if (!reader.TryReadStruct<int>(addr + 0x10, out var len) || len <= 0 || len > 1024) return string.Empty;
        if (len < 8) return reader.ReadStringUtf16(addr, len);
        var ptr = Ptr(reader, addr);
        return ptr == 0 ? string.Empty : reader.ReadStringUtf16(ptr, len);
    }
}
