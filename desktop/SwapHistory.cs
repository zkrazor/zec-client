using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace ZecClient;

// No partner key, payout or refund address. A signed handoff keeps its original
// signature so a later status reply must still authenticate the same quote.
sealed record SavedSwap(string Address, string Memo, string Origin, string Destination,
    DateTimeOffset Created, string? Signature, RouteStatus? Last)
{
    internal string Pair => RouteStatus.AssetById(Origin).Name + "  →  " + RouteStatus.AssetById(Destination).Name;
    internal bool SameDeposit(SavedSwap other) => Address == other.Address && Memo == other.Memo;
    internal bool Matches(RouteStatus report) => report.Origin == Origin && report.Destination == Destination &&
        report.Updated >= (Last?.Updated ?? Created.AddSeconds(-30));

    internal void Validate(DateTimeOffset now, bool checkFuture = true)
    {
        PublicData.CheckDeposit(Address, Memo);
        var from = RouteStatus.AssetById(Origin);
        var to = RouteStatus.AssetById(Destination);
        if ((from == Asset.Native) == (to == Asset.Native) || Created.Year < 2024 ||
            checkFuture && Created > now.AddSeconds(30))
            throw new InvalidDataException();
        if (Signature != null)
        {
            if (Memo != "" || Signature.Length is < 72 or > 96 ||
                !Signature.StartsWith("ed25519:", StringComparison.Ordinal) ||
                !Signature[8..].All(c => "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz".Contains(c))) throw new InvalidDataException();
        }
        else if (Last == null) throw new InvalidDataException();
        if (Last != null)
        {
            Last.Validate(now, checkFuture);
            if (Last.Origin != Origin || Last.Destination != Destination || Last.Updated < Created.AddSeconds(-30))
                throw new InvalidDataException();
        }
    }
}

sealed class SwapHistory(string root)
{
    readonly ProtectedList<SavedSwap> receipts = new(root, "swaps.dat", "ZecClient/SwapHistory/1"u8.ToArray(), 24, Validate);
    internal static string Root => Path.Combine(LocalFolders.Mainnet, "Receipts");

    static void Validate(List<SavedSwap> rows)
    {
        var ids = new HashSet<(string, string)>();
        var now = DateTimeOffset.UtcNow;
        foreach (var row in rows)
        {
            if (!ids.Add((row.Address, row.Memo))) throw new InvalidDataException();
            // Do not brick persisted receipts if NTP steps the system clock backward.
            row.Validate(now, checkFuture: false);
        }
    }

    internal List<SavedSwap> Read() => receipts.Read();

    internal void Change(SavedSwap row, bool remove, CancellationToken token) => receipts.Change(token, rows =>
    {
        row.Validate(DateTimeOffset.UtcNow, checkFuture: !remove);
        var index = rows.FindIndex(row.SameDeposit);
        if (index >= 0)
        {
            var old = rows[index];
            if (old.Signature != row.Signature || old.Origin != row.Origin || old.Destination != row.Destination ||
                old.Last != null && (row.Last == null || row.Last.Updated < old.Last.Updated ||
                    remove && row.Last.Updated != old.Last.Updated))
                throw new InvalidDataException();
            rows.RemoveAt(index);
        }
        if (remove && index < 0) throw new InvalidDataException();
        if (!remove) rows.Insert(0, row);
    });
}
