using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ZecClient;

// Account totals can change without a trade. Compare units by mint and never
// infer a fill price, profit, or transaction from two balance snapshots.
sealed record PositionChange(Holding Current, ulong Started, ulong FrozenBefore)
{
    public string Ticker => Current.Ticker;
    public string Type => Started == Current.Units ? "Frozen amount" :
        Started == 0 ? "New balance" : Current.Units == 0 ? "Now zero" :
        Current.Units > Started ? "Increase" : "Decrease";
    public string Summary => Started == Current.Units ? Delta(FrozenBefore, Current.Frozen) : Delta(Started, Current.Units);

    internal string Details
    {
        get
        {
            var total = Started == Current.Units ? "Balance unchanged" : "Net change   " + Summary;
            return FrozenBefore == Current.Frozen ? total : total + "\nFrozen amount   " + Delta(FrozenBefore, Current.Frozen);
        }
    }

    string Delta(ulong before, ulong after)
    {
        // A difference of two u64 amounts may not fit in a signed 64-bit integer.
        ulong magnitude = after > before ? after - before : before - after;
        var value = Current.Format(magnitude);
        if (value.Length > 22) value = FormattableString.Invariant($"{magnitude} raw");
        return (after > before ? "+" : "−") + value;
    }

    public override string ToString() => $"{Ticker}, {Type}, {Summary}";

    internal static List<PositionChange> Between(Portfolio start, Portfolio latest)
    {
        var changes = new List<PositionChange>();
        if (ReferenceEquals(start, latest) || !start.Exists || !latest.Exists) return changes;
        var initial = start.Items.ToDictionary(h => h.Mint, StringComparer.Ordinal);
        foreach (var item in latest.Items)
        {
            initial.Remove(item.Mint, out var old);
            if (old != null && (item.Program != old.Program || item.Scale != old.Scale))
                throw new InvalidDataException();
            var units = old?.Units ?? 0;
            var frozen = old?.Frozen ?? 0;
            if (units != item.Units || frozen != item.Frozen)
                changes.Add(new(item, units, frozen));
        }
        foreach (var old in initial.Values)
        {
            if (old.Units != 0)
                changes.Add(new(old with { Units = 0, Frozen = 0, Accounts = 0 }, old.Units, old.Frozen));
        }
        return changes;
    }
}
