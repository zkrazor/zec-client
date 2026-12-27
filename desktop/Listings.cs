using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ZecClient;

sealed record LaunchEntry(string Symbol, string Label, string Mint, DateTime? Listed, Inscription? Rune)
{
    public string Caption => Rune == null ? Label : FormattableString.Invariant($"Block {Rune.Height:N0}");
    public string Identity => Mint == "" ? "Unlinked" : Mint[..5] + "…" + Mint[^5..];
    public override string ToString() => $"{Symbol}, {Caption}, {Identity}";
}

sealed record Inscription(string Tx, long Height, ulong Maximum, ulong Limit, ulong Minted);
sealed record Listings(LaunchEntry[] Entries, DateTime At, long? Cursor);

sealed partial class PublicData
{
    internal const string LaunchUrl = "https://zecterminal.fun/api/launch";
    internal const string RuneUrl = "https://zecterminal.fun/api/rune";

    internal async Task<Listings> ListingsFor(bool runes, CancellationToken token)
    {
        var root = await Fetch(runes ? RuneUrl : LaunchUrl, null, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return runes ? ReadRunes(root) : ReadLaunches(root, DateTime.UtcNow);
    }

    static JsonElement.ArrayEnumerator DirectoryRows(JsonElement rows)
    {
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > 2048) throw new InvalidDataException();
        return rows.EnumerateArray();
    }

    static string ListingMint(JsonElement row)
    {
        var mint = Key58(row.GetProperty("mint").GetString() ?? "");
        return KnownSolanaAsset(mint) ? throw new InvalidDataException() : mint;
    }

    static string ListingText(JsonElement row, string key, int limit)
    {
        var text = row.GetProperty(key).GetString()?.Trim();
        return text is { Length: > 0 } && text.Length <= limit &&
            text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '$' || key == "name" && c == ' ')
            && text.Any(char.IsAsciiLetterOrDigit) ? text : "";
    }

    internal static Listings ReadLaunches(JsonElement root, DateTime now)
    {
        var entries = new List<LaunchEntry>();
        var mints = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in DirectoryRows(root))
        {
            string mint = ListingMint(row);
            var listed = DateTimeOffset.FromUnixTimeMilliseconds(row.GetProperty("at").GetInt64()).UtcDateTime;
            if (!mints.Add(mint) || listed.Year < 2020 || listed > now.AddMinutes(5)) throw new InvalidDataException();
            var symbol = ListingText(row, "symbol", 14);
            var name = ListingText(row, "name", 40);
            entries.Add(new(symbol.Length == 0 ? mint[..6] : symbol,
                name.Length == 0 ? "Solana token" : name, mint, listed, null));
        }
        entries.Sort((a,b) => Nullable.Compare(b.Listed, a.Listed));
        return new(entries.ToArray(), now, null);
    }

    // Both lists are reports from one provider. Match the actual deployment,
    // never a ticker alone. An entry without a unique match stays unlinked.
    internal static Listings ReadRunes(JsonElement root)
    {
        var index = root.GetProperty("indexed");
        long cursor = Number(index.GetProperty("cursor"));
        if (cursor is < 1 or > int.MaxValue) throw new InvalidDataException();
        var entries = new List<LaunchEntry>();
        var deployments = new Dictionary<string,int>(StringComparer.Ordinal);
        foreach (var row in DirectoryRows(index.GetProperty("list")))
        {
            var symbol = ListingText(row, "tick", 16);
            string tx = Hash(row.GetProperty("deploy"));
            var rune = new Inscription(tx, Number(row.GetProperty("height")), CountUnits(row,"max"),
                CountUnits(row,"lim"), CountUnits(row,"minted"));
            if (symbol == "" || !deployments.TryAdd(tx,entries.Count) || rune.Height < 1 || rune.Height > cursor ||
                rune.Limit == 0 || rune.Limit > rune.Maximum || rune.Minted > rune.Maximum)
                throw new InvalidDataException();
            entries.Add(new(symbol, "Zcash rune", "", null, rune));
        }
        var linked = new HashSet<string>(StringComparer.Ordinal);
        var mintOwners = new Dictionary<string, int?>(StringComparer.Ordinal);
        foreach (var row in DirectoryRows(root.GetProperty("runes")))
        {
            if (row.GetProperty("status").GetString() != "confirmed") continue;
            string reveal = Hash(row.GetProperty("reveal"));
            if (!deployments.TryGetValue(reveal, out var pos)) continue;
            var entry = entries[pos];
            var rune = entry.Rune!;
            if (!linked.Add(reveal) || entry.Symbol != row.GetProperty("tick").GetString() ||
                rune.Height != Number(row.GetProperty("height")) || rune.Maximum != CountUnits(row,"max") ||
                rune.Limit != CountUnits(row,"lim"))
            {
                if (entry.Mint.Length > 0 && mintOwners.TryGetValue(entry.Mint, out var owner) && owner == pos)
                    mintOwners[entry.Mint] = null;
                entries[pos] = entry with { Mint = "" };
                continue;
            }
            string mint = ListingMint(row);
            if (mintOwners.TryGetValue(mint, out var existing))
            {
                if (existing is int prev && entries[prev].Mint == mint)
                    entries[prev] = entries[prev] with { Mint = "" };
                mintOwners[mint] = null;
                entries[pos] = entry with { Mint = "" };
                continue;
            }
            mintOwners[mint] = pos;
            entries[pos] = entry with { Mint = mint };
        }
        entries.Sort((a,b) => b.Rune!.Height.CompareTo(a.Rune!.Height));
        return new(entries.ToArray(), DateTime.UtcNow, cursor);

        static ulong CountUnits(JsonElement row, string key) =>
            ulong.TryParse(row.GetProperty(key).ToString(), System.Globalization.NumberStyles.None, Inv, out var n)
                ? n : throw new InvalidDataException();
    }
}
