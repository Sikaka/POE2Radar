using System.Diagnostics;
using POE2Radar.Core;
using POE2Radar.Core.Game;

namespace POE2Radar.Research;

internal static class LaunchWatch
{
    public static int Run(ProcessHandle process, MemoryReader reader, int seconds, bool monitor)
    {
        using var client = Process.GetProcessById(process.ProcessId);
        var timer = Stopwatch.StartNew();
        var limit = TimeSpan.FromSeconds(Math.Clamp(seconds, 0, 14400));
        var candidates = AobScanner.FindGameStateSlots(process, reader)
            .Select(slot => new Poe2Live(reader, slot)).ToList();
        if (candidates.Count == 0)
        {
            Console.Error.WriteLine("No GameState signature candidates. Run --recover --root-only.");
            return 1;
        }

        Console.WriteLine($"{candidates.Count} GameState candidate(s). Waiting for a loaded area.");
        nint previousArea = 0;
        uint previousId = 0;
        var samples = 0;
        var attempts = 0;
        var sawArea = false;
        do
        {
            if (client.HasExited) { Console.Error.WriteLine("The game client exited."); return 1; }
            Poe2Live? current = null;
            nint area = 0;
            uint id = 0;
            foreach (var candidate in candidates)
            {
                if (!candidate.TryResolve(out _, out area, out _)) continue;
                current = candidate;
                id = candidate.AreaHash(area);
                break;
            }
            if (current is null) area = 0;
            if (area != previousArea || id != previousId)
            {
                previousArea = area;
                previousId = id;
                samples = 0;
                attempts = 0;
            }
            if (current != null)
            {
                samples++;
                if (!monitor)
                {
                    Console.WriteLine($"Loaded area at 0x{area:X}.");
                    return 0;
                }
                // Give the map UI and entity tree time to finish loading. Retry one incomplete sample.
                if ((samples >= 3 && attempts == 0) || (samples >= 9 && attempts == 1))
                {
                    Console.WriteLine($"\n{DateTimeOffset.Now:O} area 0x{area:X}, instance {id}");
                    attempts = RecoveryVerify.ReportArea(current, coreOnly: true) == 0 ? 2 : attempts + 1;
                    sawArea = true;
                }
            }
            if (timer.Elapsed >= limit) break;
            Thread.Sleep(500);
        } while (timer.Elapsed < limit);

        Console.WriteLine(sawArea ? "Area capture finished." : "No loaded area during the capture window.");
        return sawArea ? 0 : 2;
    }
}
