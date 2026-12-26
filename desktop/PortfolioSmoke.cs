using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace ZecClient;

public partial class Terminal
{
    const string StandardProgram = "TokenkegQfeZyiNwAJbNbGKPFXCWuBvf9Ss623VQ5DA";
    static object PortfolioReply(int id, string fault = "")
    {
        object Balance(char key, string mint, string amount, int decimals, bool frozen = false)
        {
            string program = id == 3 ? PublicData.Token2022 : StandardProgram;
            var info = new { mint, owner = fault == "owner" ? SampleCurve : SampleMint,
                state = frozen ? "frozen" : "initialized", tokenAmount = new { amount, decimals } };
            var data = new { program = id == 3 ? "spl-token-2022" : "spl-token", parsed = new { type = "account", info } };
            return new { pubkey = new string(key,43), account = new { owner = program, executable = false, data } };
        }
        object? value = id switch {
            1 => new { owner = new string('1',32), lamports = 200000001UL, executable = false, space = 0 },
            2 => new[] {
                Balance('A',PublicData.SolZec,"24000000",8),
                Balance(fault == "duplicate" ? 'A' : 'B',PublicData.SolZec,"1000000",fault == "scale" ? 6 : 8,true),
                Balance('C',PublicData.UsdcMint,"10123000",6)
            },
            3 => new[] { Balance('D',fault == "program" ? PublicData.UsdcMint : SampleCurve,"12000000",6) },
            _ => throw new InvalidDataException()
        };
        if (fault == "missing") value = id == 1 ? null : Array.Empty<int>();
        int slot = fault == "old" ? 99 : fault == "mixed" && id == 3 ? 151 : 100;
        return new { jsonrpc = "2.0", id, result = new { context = new { slot }, value } };
    }

    static object PortfolioFixture(JsonElement request)
    {
        int id = request.GetProperty("id").GetInt32();
        var args = request.GetProperty("params");
        var options = args[id == 1 ? 1 : 2];
        if (request.GetProperty("jsonrpc").GetString() != "2.0" || args[0].GetString() != SampleMint ||
            options.GetProperty("commitment").GetString() != "finalized" ||
            request.GetProperty("method").GetString() != (id == 1 ? "getAccountInfo" : "getTokenAccountsByOwner") ||
            options.GetProperty("encoding").GetString() != (id == 1 ? "base64" : "jsonParsed") ||
            (id == 1 ? args.GetArrayLength() != 2 || options.GetProperty("dataSlice").GetProperty("length").GetInt32() != 0 :
                args.GetArrayLength() != 3 || args[1].GetProperty("programId").GetString() !=
                (id == 2 ? StandardProgram : PublicData.Token2022)))
            throw new InvalidDataException();
        return PortfolioReply(id);
    }

    async Task TestPortfolio(Replay replay, Action<bool,string> check)
    {
        var pane = portfolio!;
        int before = replay.Seen.Count;
        pane.Address.Text = new string('A',88);
        await RefreshPortfolio();
        check(replay.Seen.Count == before && pane.Snapshot == null, "no truncated private input");
        pane.Address.Text = SampleMint;
        await RefreshPortfolio();
        check(replay.Seen.Count == before + 3 && pane.Rows.Items.Count == 4 && pane.Watch.IsEnabled &&
            pane.NativeAmount.Text == "••••", "explicit portfolio lookup");
        var current = pane.Snapshot!;
        check(current.Items[0].Balance == "0.25" && current.Items[0].Frozen == 1000000 &&
            current.Items[0].Accounts == 2 && current.Items[1].Balance == "0.200000001" &&
            current.Items[2].Balance == "10.123" && current.Items[3].Mint == SampleCurve, "holdings by mint");
        JsonElement[] Fixture(string fault) => Enumerable.Range(1,3)
            .Select(i => JsonSerializer.SerializeToElement(PortfolioReply(i,fault))).ToArray();
        foreach (string fault in new[] { "old", "mixed", "owner", "duplicate", "scale", "program" })
        {
            try
            {
                PublicData.DecodePortfolio(SampleMint,current,Fixture(fault));
                throw new InvalidOperationException("accepted invalid portfolio " + fault);
            }
            catch (InvalidDataException) { }
        }
        check(!PublicData.DecodePortfolio(SampleMint,current,Fixture("missing")).Exists, "unallocated address");
        TestChanges(pane, current, check);
        pane.Rows.SelectedIndex = 3;
        pane.Show(PublicData.DecodePortfolio(SampleMint,current,Fixture("")));
        check(pane.Id.Text == SampleCurve && pane.Curve.Visibility == Visibility.Visible, "selection tracks mint");
        WatchPortfolio();
        check(watch.IsEnabled, "watch portfolio");
        OpenHolding(true);
        check(!watch.IsEnabled && pane.Snapshot == null && pane.Address.Text == "" && !pane.Address.CanUndo &&
            pane.Amount.Text == "" && pane.Stamp.ToolTip == null && pane.Id.Text == "" &&
            curves!.LookupMint.Text == SampleCurve && replay.Seen.Count == before + 3, "handoff without address");
        SwitchTo(8);
        pane.Address.Text = SampleMint;
        pane.Show(current);
        WatchPortfolio();
        pane.Address.Text = "";
        check(!watch.IsEnabled && pane.Snapshot == null && pane.Rows.Items.Count == 0, "stop on address edit");
        pane.Address.Text = SampleMint;
        pane.Show(current);
        pane.Forget.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        check(pane.Address.Text == "" && pane.Snapshot == null && !pane.Watch.IsEnabled, "clear portfolio");
        await TestAccounts(replay, pane, current, check);
    }
}

public partial class ChainWallet
{
    internal void TestPortfolioMask(Suite suite, PortfolioPane pane)
    {
        try
        {
            opened = true;
            Total.Text = "1.25 ZEC";
            Confirmed.Text = "1 ZEC available";
            suite.WalletChanged();
            if (pane.NativeAmount.Text != "••••" || (string)pane.NativeButton.Content != "Show balance")
                throw new InvalidOperationException("native amount exposed on portfolio entry");
            pane.NativeButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (pane.NativeAmount.Text != Total.Text || !pane.NativeState.Text.Contains(Confirmed.Text) ||
                pane.Snapshot != null || pane.Address.Text.Length > 0)
                throw new InvalidOperationException("native snapshot");
        }
        finally { LockView(); }
        if (pane.NativeAmount.Text != "••••" || pane.NativeState.Text.Contains("1 ZEC") ||
            (string)pane.NativeButton.Content != "Open wallet")
            throw new InvalidOperationException("portfolio lock");
    }
}
