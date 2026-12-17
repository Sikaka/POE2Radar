using System.Collections.Generic;

namespace POE2Radar.Core.Game;

/// <summary>
/// Reads the live Currency Exchange. The panel references its ratio label immediately after
/// its two stock vectors. This lets us identify a one-sided market without relying on English
/// text, or accepting arbitrary UI elements with a single vector of numbers.
/// </summary>
public sealed class Poe2CurrencyExchange
{
    private readonly MemoryReader _reader;
    private nint _panel; // cached panel element (0 = closed / unresolved)

    public Poe2CurrencyExchange(MemoryReader reader) => _reader = reader;

    /// <summary>One order-book row: amounts the order receives/gives + listed stock. Ratio is Get/Give.</summary>
    public readonly record struct StockEntry(int Get, int Give, int ListedCount)
    {
        public double Ratio => Give != 0 ? Get / (double)Give : 0.0;
        public bool IsRest => Get == 0 && Give == 0; // the "< rest" everything-below bucket
    }

    /// <summary>The two sides of the live book. <see cref="Open"/> is false when the exchange isn't on screen.
    /// <see cref="HaveQty"/> is the "I Have" quantity the user is selling (0 if not readable).</summary>
    public sealed class Book
    {
        public static readonly Book Closed = new(System.Array.Empty<StockEntry>(), System.Array.Empty<StockEntry>(), false, 0, 0);
        public Book(IReadOnlyList<StockEntry> offered, IReadOnlyList<StockEntry> wanted, bool open, int haveQty, nint panel)
        { Offered = offered; Wanted = wanted; Open = open; HaveQty = haveQty; PanelAddr = panel; }
        public IReadOnlyList<StockEntry> Offered { get; }
        public IReadOnlyList<StockEntry> Wanted { get; }
        public bool Open { get; }
        public int HaveQty { get; }
        public nint PanelAddr { get; }   // the panel UI element (for pinning the overlay to its screen rect)
    }

    /// <summary>Read the live book (both sides + the "I Have" quantity) for the currently-open exchange pair.
    /// <see cref="Book.Closed"/> when the panel isn't open. Cheap: resolve the panel (cached) then two small
    /// vector reads + decode + one child-text read.</summary>
    public Book Read(nint inGameState)
    {
        var panel = ResolvePanel(inGameState);
        if (panel == 0) return Book.Closed;
        var offered = ReadStock(panel + Poe2.CurrencyExchange.OfferedStockVec);
        var wanted = IsStockVec(panel + Poe2.CurrencyExchange.WantedStockVec)
            ? ReadStock(panel + Poe2.CurrencyExchange.WantedStockVec) : new List<StockEntry>();
        if (offered.Count == 0) return Book.Closed;
        return new Book(offered, wanted, true, ReadHaveQty(panel), panel);
    }

    /// <summary>The "I Have" quantity = the integer text of the panel's <see cref="Poe2Offsets.CurrencyExchange.HaveQtyChildIndex"/>
    /// direct child (the count input). 0 when blank / not readable.</summary>
    private int ReadHaveQty(nint panel)
    {
        if (!Children(panel, out var first, out var n)) return 0;
        var idx = Poe2.CurrencyExchange.HaveQtyChildIndex;
        if (idx < 0 || idx >= n) return 0;
        var child = Ptr(first + (nint)(idx * 8));
        if (child == 0) return 0;
        var text = ReadStdWString(child + Poe2.UiElement.Text).Trim();
        return int.TryParse(text, System.Globalization.NumberStyles.AllowThousands,
            System.Globalization.CultureInfo.InvariantCulture, out var q) && q > 0 ? q : 0;
    }

    private string ReadStdWString(nint addr)
    {
        if (!_reader.TryReadStruct<int>(addr + 0x10, out var len) || len <= 0 || len > 256) return "";
        if (len < 8) return _reader.ReadStringUtf16(addr, len);
        var ptr = Ptr(addr);
        return ptr == 0 ? "" : _reader.ReadStringUtf16(ptr, len);
    }

    // ── panel resolution (structural; self-healing) ────────────────────────────────────────────────

    private nint ResolvePanel(nint inGameState)
    {
        var gameUi = Ptr(inGameState + Poe2.InGameState.UiRoot);
        if (gameUi == 0) return 0;
        if (_panel != 0 && Ptr(_panel + Poe2.UiElement.Parent) == gameUi && Matches(_panel))
            return _panel;
        _panel = 0;
        if (!Children(gameUi, out var first, out var n)) return 0;
        for (long i = 0; i < n; i++)
        {
            var child = Ptr(first + (nint)(i * 8));
            if (child != 0 && Matches(child)) return _panel = child;
        }
        return 0;
    }

    private bool Matches(nint panel)
    {
        if (!Visible(panel) || !Children(panel, out var first, out var n) ||
            n <= Poe2.CurrencyExchange.RatioLabelChild) return false;
        var label = Ptr(panel + Poe2.CurrencyExchange.RatioLabel);
        return label != 0 && label == Ptr(first + Poe2.CurrencyExchange.RatioLabelChild * 8)
            && Ptr(label + Poe2.UiElement.Parent) == panel
            && IsStockVec(panel + Poe2.CurrencyExchange.OfferedStockVec);
    }

    /// <summary>True when the std::vector at <paramref name="vecAddr"/> looks like a real stock list: a clean
    /// stride-0x10 array with ≥1 priced order (Get&gt;0 &amp;&amp; Give&gt;0 &amp;&amp; ListedCount&gt;0) among its first entries.</summary>
    private bool IsStockVec(nint vecAddr)
    {
        if (!_reader.TryReadStruct<StdVector>(vecAddr, out var v) || v.First == 0 || v.End < v.Last) return false;
        var bytes = (long)v.Last - (long)v.First;
        if (bytes <= 0 || bytes > 0x80000 || bytes % Poe2.CurrencyExchange.EntryStride != 0) return false;
        var count = bytes / Poe2.CurrencyExchange.EntryStride;
        if (count is < 1 or > 5000) return false;
        var probe = (int)System.Math.Min(count, 4);
        for (var k = 0; k < probe; k++)
        {
            var e = ReadEntry(v.First + (nint)(k * Poe2.CurrencyExchange.EntryStride));
            if (e.Get > 0 && e.Give > 0 && e.ListedCount > 0) return true;
        }
        return false;
    }

    private List<StockEntry> ReadStock(nint vecAddr)
    {
        var result = new List<StockEntry>();
        if (!_reader.TryReadStruct<StdVector>(vecAddr, out var v) || v.First == 0 || v.End < v.Last) return result;
        var bytes = (long)v.Last - (long)v.First;
        if (bytes <= 0 || bytes > 0x80000 || bytes % Poe2.CurrencyExchange.EntryStride != 0) return result;
        var count = (int)(bytes / Poe2.CurrencyExchange.EntryStride);
        if (count is < 1 or > 5000) return result;
        for (var k = 0; k < count; k++)
            result.Add(ReadEntry(v.First + (nint)(k * Poe2.CurrencyExchange.EntryStride)));
        return result;
    }

    private StockEntry ReadEntry(nint addr)
    {
        _reader.TryReadStruct<ushort>(addr + Poe2.CurrencyExchange.EntryGet, out var get);
        _reader.TryReadStruct<ushort>(addr + Poe2.CurrencyExchange.EntryGive, out var give);
        _reader.TryReadStruct<int>(addr + Poe2.CurrencyExchange.EntryListedCount, out var listed);
        return new StockEntry(get, give, listed);
    }

    private bool Visible(nint el)
        => _reader.TryReadStruct<uint>(el + Poe2.UiElement.Flags, out var f) && (f & (1u << Poe2.UiElement.FlagVisibleBit)) != 0;

    private bool Children(nint el, out nint first, out long n)
    {
        first = Ptr(el + Poe2.UiElement.Children); n = 0;
        if (first == 0 || !_reader.TryReadStruct<nint>(el + Poe2.UiElement.ChildrenEnd, out var last)) return false;
        n = ((long)last - (long)first) / 8;
        return n is > 0 and <= 4000;
    }

    private nint Ptr(nint addr)
    {
        if (!_reader.TryReadStruct<nint>(addr, out var p)) return 0;
        var u = (ulong)p;
        return (u < 0x10000 || u > 0x7FFFFFFFFFFF) ? 0 : p;
    }
}
