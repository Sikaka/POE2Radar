using POE2Radar.Core;
using POE2Radar.Overlay;
using System.Runtime.InteropServices;

ConsoleQuickEdit.Disable();
Console.WriteLine("POE2Radar — map/radar overlay");
Console.WriteLine("=============================");

var pidIndex = Array.IndexOf(args, "--pid");
if (pidIndex >= 0 && (pidIndex + 1 == args.Length || !int.TryParse(args[pidIndex + 1], out _)))
{
    Console.Error.WriteLine("--pid requires a numeric game process ID.");
    return 1;
}

using var process = pidIndex < 0 ? ProcessHandle.AttachToPoE() : ProcessHandle.AttachToProcess(int.Parse(args[pidIndex + 1]));
if (process is null)
{
    Console.Error.WriteLine("PoE2 not running (no matching process found).");
    return 1;
}
Console.WriteLine($"Attached to {process.ProcessName} (PID {process.ProcessId})");

var reader = new MemoryReader(process);

var slot = Bootstrap.ResolveGameStateSlot(process, reader);
if (slot == 0)
    return 2;

Console.WriteLine();
Console.WriteLine("Radar running. Open the in-game map to see terrain + entities.");
Console.WriteLine("Atlas: open it in-game; rings are auto-positioned. F10 over a tile = inspect its map/content/biome.");
Console.WriteLine("Ctrl+C to exit.");

using var app = new RadarApp(process, reader, slot, inputEnabled: !args.Contains("--no-input"));
Console.CancelKeyPress += (_, e) => { e.Cancel = true; app.RequestShutdown(); };
app.Run();

Console.WriteLine("Done.");
return 0;

// Console selections can block Console.WriteLine and stall the overlay's worker threads.
// This only changes the overlay's own console input mode.
static partial class ConsoleQuickEdit
{
    private const int StdInputHandle = -10;
    private const uint QuickEdit = 0x0040;
    private const uint ExtendedFlags = 0x0080;

    [LibraryImport("kernel32.dll")]
    private static partial nint GetStdHandle(int handle);
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetConsoleMode(nint handle, out uint mode);
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetConsoleMode(nint handle, uint mode);

    public static void Disable()
    {
        var handle = GetStdHandle(StdInputHandle);
        if (handle != 0 && handle != -1 && GetConsoleMode(handle, out var mode) && (mode & QuickEdit) != 0)
            SetConsoleMode(handle, (mode & ~QuickEdit) | ExtendedFlags);
    }
}
