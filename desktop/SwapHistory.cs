using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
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

    internal void Validate(DateTimeOffset now)
    {
        PublicData.CheckDeposit(Address, Memo);
        var from = RouteStatus.AssetById(Origin);
        var to = RouteStatus.AssetById(Destination);
        if ((from == Asset.Native) == (to == Asset.Native) || Created.Year < 2024 || Created > now.AddSeconds(30))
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
            Last.Validate(now);
            if (Last.Origin != Origin || Last.Destination != Destination || Last.Updated < Created.AddSeconds(-30))
                throw new InvalidDataException();
        }
    }
}

sealed class HistoryFullException : Exception { }

sealed class SwapHistory(string root)
{
    const int Limit = 24;
    const int MaxBytes = 512 * 1024;
    static readonly byte[] Purpose = "ZecClient/SwapHistory/1"u8.ToArray();
    static readonly JsonSerializerOptions Options = new()
    {
        MaxDepth = 8, AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true
    };

    readonly string file = Path.Combine(root, "swaps.dat");
    internal static string Root => Path.Combine(
        Environment.GetEnvironmentVariable("ZEC_MAINNET_HOME") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ZecClient", "Mainnet"),
        "Receipts");

    internal List<SavedSwap> Read()
    {
        if (!Path.IsPathFullyQualified(root)) throw new InvalidDataException();
        if (!File.Exists(file)) return [];
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length is <= 0 or > MaxBytes) throw new InvalidDataException();
        var cipher = new byte[stream.Length];
        stream.ReadExactly(cipher);
        var bytes = ProtectedData.Unprotect(cipher, Purpose, DataProtectionScope.CurrentUser);
        try
        {
            var rows = JsonSerializer.Deserialize<List<SavedSwap>>(bytes, Options);
            if (rows is not { Count: > 0 and <= Limit }) throw new InvalidDataException();
            var ids = new HashSet<(string, string)>();
            foreach (var row in rows)
            {
                if (row == null || !ids.Add((row.Address, row.Memo))) throw new InvalidDataException();
                row.Validate(DateTimeOffset.UtcNow);
            }
            return rows;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal void Change(SavedSwap row, bool remove, CancellationToken token)
    {
        row.Validate(DateTimeOffset.UtcNow);
        if (!Path.IsPathFullyQualified(root)) throw new InvalidDataException();
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(root);
        using var lease = new FileStream(file + ".lock", FileMode.OpenOrCreate, FileAccess.Write,
            FileShare.None, 1, FileOptions.DeleteOnClose);
        var rows = Read();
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
        if (!remove)
        {
            if (rows.Count == Limit) throw new HistoryFullException();
            rows.Insert(0, row);
        }
        token.ThrowIfCancellationRequested();
        if (rows.Count == 0) { File.Delete(file); return; }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(rows, Options);
        byte[] cipher;
        try { cipher = ProtectedData.Protect(bytes, Purpose, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        if (cipher.Length > MaxBytes) throw new InvalidDataException();
        var next = file + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(next, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(cipher);
                stream.Flush(true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(next, file, true);
        }
        finally { File.Delete(next); }
    }
}
