using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ZecClient;

sealed record Holding(string Mint, string Program, int Scale, ulong Units, ulong Frozen, int Accounts)
{
    public string Ticker => Mint switch
    {
        "" => "SOL", PublicData.SolZec => "Bridged ZEC", PublicData.UsdcMint => "USDC",
        PublicData.SolMint => "Wrapped SOL", _ => Mint[..5] + "…" + Mint[^5..]
    };
    public string Type => Mint == "" ? "Native" : Frozen > 0 ? "Frozen funds" :
        Program == PublicData.Token2022 ? "Token-2022" : "SPL";
    public string Balance => Format(Units);
    public string Summary => Balance.Length <= 22 ? Balance : Units.ToString(CultureInfo.InvariantCulture) + " raw";
    public override string ToString() => $"{Ticker}, {Type}, {Balance}";

    public string Format(ulong units)
    {
        if (units == 0) return "0";
        var text = units.ToString(CultureInfo.InvariantCulture);
        if (Scale == 0) return text;
        text = text.PadLeft(Scale + 1, '0');
        return text.Insert(text.Length - Scale, ".").TrimEnd('0').TrimEnd('.');
    }
}

sealed record Portfolio(Holding[] Items, ulong[] Slots, DateTime At, bool Exists);

sealed partial class PublicData
{
    const string SystemProgram = "11111111111111111111111111111111";

    internal static bool KnownSolanaAsset(string address) =>
        address is SolZec or SolMint or UsdcMint or TokenProgram or Token2022 or SystemProgram;

    internal static async Task CheckSolanaAddress(string address, CancellationToken token)
    {
        if (Key58(address) == SystemProgram) return;
        var check = await Inspector.Ask(new { op = "external", network = "solana", address }, token).ConfigureAwait(false);
        if (check.GetProperty("network").GetString() != "solana") throw new InvalidDataException();
        token.ThrowIfCancellationRequested();
    }

    internal async Task<Portfolio> ReadPortfolio(string address, Portfolio? previous, CancellationToken token)
    {
        if (KnownSolanaAsset(address)) throw new InvalidDataException();
        await CheckSolanaAddress(address, token).ConfigureAwait(false);

        Task<JsonElement> Accounts(int id, string program) => Fetch(SolanaRpc, new {
            jsonrpc = "2.0", id, method = "getTokenAccountsByOwner",
            @params = new object[] { address, new { programId = program }, new { commitment = "finalized", encoding = "jsonParsed" } }
        }, token);
        var results = await Task.WhenAll(Fetch(SolanaRpc, new {
            jsonrpc = "2.0", id = 1, method = "getAccountInfo",
            @params = new object[] { address, new { commitment = "finalized", encoding = "base64",
                dataSlice = new { offset = 0, length = 0 } } }
        }, token), Accounts(2,TokenProgram), Accounts(3,Token2022)).ConfigureAwait(false);
        return DecodePortfolio(address, previous, results);
    }

    internal static Portfolio DecodePortfolio(string address, Portfolio? previous, JsonElement[] replies)
    {
        // These are separate finalized reads. Never present them as one atomic slot.
        if (replies.Length != 3) throw new InvalidDataException();
        ulong[] slots = new ulong[3];
        JsonElement Value(int i)
        {
            var root = replies[i];
            if (root.GetProperty("id").GetInt32() != i + 1 || root.GetProperty("jsonrpc").GetString() != "2.0" ||
                root.TryGetProperty("error", out _)) throw new InvalidDataException();
            var result = root.GetProperty("result");
            slots[i] = result.GetProperty("context").GetProperty("slot").GetUInt64();
            if (slots[i] == 0 || previous != null && slots[i] < previous.Slots[i]) throw new InvalidDataException();
            return result.GetProperty("value");
        }
        var sol = Value(0);
        var standard = Value(1);
        var extended = Value(2);
        if (slots.Max() - slots.Min() > 16 || standard.GetArrayLength() + extended.GetArrayLength() > 1024)
            throw new InvalidDataException();
        bool found = sol.ValueKind != JsonValueKind.Null;
        if (found && (sol.GetProperty("executable").GetBoolean() || sol.GetProperty("owner").GetString() != SystemProgram ||
            sol.GetProperty("space").GetInt32() != 0)) throw new InvalidDataException();
        var native = new Holding("", SystemProgram, 9, found ? sol.GetProperty("lamports").GetUInt64() : 0, 0, found ? 1 : 0);
        var mints = new Dictionary<string,Holding>(StringComparer.Ordinal) {
            [SolZec] = new(SolZec,TokenProgram,8,0,0,0),
            [UsdcMint] = new(UsdcMint,TokenProgram,6,0,0,0),
            [SolMint] = new(SolMint,TokenProgram,9,0,0,0)
        };
        var accounts = new HashSet<string>(StringComparer.Ordinal) { address };
        void Add(JsonElement rows, string program)
        {
            foreach (var row in rows.EnumerateArray())
            {
                if (!accounts.Add(Key58(row.GetProperty("pubkey").GetString()!))) throw new InvalidDataException();
                var account = row.GetProperty("account");
                var data = account.GetProperty("data");
                var parsed = data.GetProperty("parsed");
                var info = parsed.GetProperty("info");
                string? state = info.GetProperty("state").GetString();
                if (account.GetProperty("executable").GetBoolean() || account.GetProperty("owner").GetString() != program ||
                    data.GetProperty("program").GetString() != (program == TokenProgram ? "spl-token" : "spl-token-2022") ||
                    parsed.GetProperty("type").GetString() != "account" ||
                    info.GetProperty("owner").GetString() != address || state is not ("initialized" or "frozen"))
                    throw new InvalidDataException();
                string mint = Key58(info.GetProperty("mint").GetString()!);
                var amount = info.GetProperty("tokenAmount");
                int decimals = amount.GetProperty("decimals").GetByte();
                ulong raw = RawUnits(amount.GetProperty("amount").GetString());
                if (!mints.TryGetValue(mint, out var prior)) prior = new(mint,program,decimals,0,0,0);
                if (prior.Program != program || prior.Scale != decimals) throw new InvalidDataException();
                checked
                {
                    mints[mint] = prior with { Units = prior.Units + raw, Accounts = prior.Accounts + 1,
                        Frozen = prior.Frozen + (state == "frozen" ? raw : 0UL) };
                }
            }
        }
        Add(standard,TokenProgram);
        Add(extended,Token2022);
        if (mints[SolZec].Units > 2100000000000000) throw new InvalidDataException();
        var other = mints.Values.Where(h => h.Units > 0 && h.Mint != SolZec && h.Mint != UsdcMint)
            .OrderBy(h => h.Mint, StringComparer.Ordinal);
        return new([mints[SolZec], native, mints[UsdcMint], .. other], slots, DateTime.UtcNow, found || accounts.Count > 1);
    }
}
