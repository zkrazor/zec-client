using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace ZecClient;

// Watch-only addresses. Never persist a balance, slot, private key or update preference.
sealed record SavedAccount(string Label, string Address)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string ShortAddress => Address[..7] + "…" + Address[^7..];
    public override string ToString() => $"{Label}, {ShortAddress}";

    internal static bool ValidLabel(string label) => label.Length is > 0 and <= 28 && label == label.Trim() &&
        label.All(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '.' or '_') && label.Any(char.IsLetterOrDigit);

    internal void Validate()
    {
        if (!ValidLabel(Label) || PublicData.KnownSolanaAsset(PublicData.Key58(Address)))
            throw new InvalidDataException();
    }
}

sealed class DuplicateAccountException : Exception { }

sealed class SavedAccounts
{
    internal static string Root => Path.Combine(LocalFolders.Mainnet, "Portfolio");
    readonly ProtectedList<SavedAccount> accounts = new(Root, "accounts.dat",
        "ZecClient/SavedAccounts/1"u8.ToArray(), 24, Validate);

    static void Validate(List<SavedAccount> rows)
    {
        var addresses = new HashSet<string>(StringComparer.Ordinal);
        var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in rows)
        {
            item.Validate();
            if (!addresses.Add(item.Address) || !labels.Add(item.Label)) throw new InvalidDataException();
        }
    }

    internal List<SavedAccount> Read() => accounts.Read();

    internal void Change(SavedAccount? original, SavedAccount? updated, CancellationToken token) =>
        accounts.Change(token, rows =>
        {
            if (original != null && !rows.Remove(original)) throw new InvalidDataException();
            if (updated == null)
            {
                if (original == null) throw new InvalidDataException();
                return;
            }
            updated.Validate();
            if (original != null && original.Address != updated.Address) throw new InvalidDataException();
            if (rows.Any(row => row.Address == updated.Address)) throw new InvalidDataException();
            if (rows.Any(row => row.Label.Equals(updated.Label, StringComparison.OrdinalIgnoreCase)))
                throw new DuplicateAccountException();
            rows.Insert(0, updated);
        });
}
