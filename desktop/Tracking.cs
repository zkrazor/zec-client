using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace ZecClient;

// Older saved receipts store the swap input as Paid and omit the deposit amount.
sealed record RouteStatus(string State, string Origin, string Destination, DateTimeOffset Updated,
    string? Paid, string? Received, string? Refunded, string[] SourceIds, string[] DestinationIds,
    string? Deposited = null)
{
    internal static Asset AssetById(string id) => id == Asset.Native.Id ? Asset.Native :
        Asset.Others.SingleOrDefault(a => a.Id == id) ?? throw new InvalidDataException();

    internal string Pair => AssetById(Origin).Name + "  →  " + AssetById(Destination).Name;

    internal string Description => State switch
    {
        "PENDING_DEPOSIT" => "Check the sending wallet before paying. A deposit may still be in flight.",
        "KNOWN_DEPOSIT_TX" => "A deposit was reported. Check confirmations in the sending wallet.",
        "INCOMPLETE_DEPOSIT" => "The deposit looks incomplete. Check the original transfer before contacting 1Click. Do not top up.",
        "PROCESSING" => "1Click is processing this swap. Do not send another deposit.",
        "SUCCESS" => "1Click reports completion. Verify the payment in the receiving wallet.",
        "REFUNDED" => "1Click reports a refund. Verify it in the original refund wallet.",
        "FAILED" => "The swap failed. Check your original transfer and refund before retrying.",
        _ => throw new InvalidDataException()
    };

    internal static string Amount(Asset asset, string? units) => units switch
    {
        null => "Unreported",
        "0" => "0 " + asset.Symbol,
        _ => asset.Display(units)
    };

    static string[] Ids(JsonElement details, string key)
    {
        var list = details.GetProperty(key);
        if (list.GetArrayLength() > 32) throw new InvalidDataException();
        // A transaction identifier is text. Never follow an explorer URL from a response.
        return list.EnumerateArray().Select(item => item.GetProperty("hash").GetString()!).ToArray();
    }

    internal void Validate(DateTimeOffset now, bool checkFuture = true)
    {
        var from = AssetById(Origin);
        var to = AssetById(Destination);
        if ((from == Asset.Native) == (to == Asset.Native) ||
            checkFuture && Updated > now.AddSeconds(30) || Updated.Year < 2024) throw new InvalidDataException();
        _ = Description;
        _ = Amount(from, Deposited);
        _ = Amount(from, Paid);
        _ = Amount(to, Received);
        _ = Amount(from, Refunded);
        foreach (var list in new[] { SourceIds, DestinationIds })
        {
            if (list is not { Length: <= 32 }) throw new InvalidDataException();
            foreach (var value in list)
                if (value is not { Length: > 0 and <= 160 } ||
                    !value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ':'))
                    throw new InvalidDataException();
        }
    }

    internal static RouteStatus Read(JsonElement result, string address, string memo, DateTimeOffset now)
    {
        var response = result.GetProperty("quoteResponse");
        var quote = response.GetProperty("quote");
        var request = response.GetProperty("quoteRequest");
        string expectedMemo = "";
        if (quote.TryGetProperty("depositMemo", out var m))
        {
            if (m.ValueKind == JsonValueKind.String) expectedMemo = m.GetString() ?? "";
            else if (m.ValueKind != JsonValueKind.Null) throw new InvalidDataException();
        }
        if (request.GetProperty("dry").GetBoolean() || quote.GetProperty("depositAddress").GetString() != address ||
            expectedMemo != memo) throw new InvalidDataException();
        var details = result.GetProperty("swapDetails");
        string? Units(string key) => details.TryGetProperty(key, out var value) ? value.GetString() : null;
        var report = new RouteStatus(result.GetProperty("status").GetString()!,
            request.GetProperty("originAsset").GetString()!, request.GetProperty("destinationAsset").GetString()!,
            result.GetProperty("updatedAt").GetDateTimeOffset(), Units("amountIn"), Units("amountOut"),
            Units("refundedAmount"), Ids(details,"originChainTxHashes"), Ids(details,"destinationChainTxHashes"),
            Units("depositedAmount"));
        report.Validate(now);
        return report;
    }
}

sealed partial class PublicData
{
    internal const string StatusUrl="https://1click.chaindefuser.com/v0/status?depositAddress=";
    internal static void CheckDeposit(string address, string memo)
    {
        static bool Allowed(char c)=>char.IsAsciiLetterOrDigit(c)||c is ':' or '.' or '-' or '_';
        if(address.Length is <20 or >256 || !address.All(Allowed) || memo.Length>64 || !memo.All(Allowed))
            throw new InvalidDataException();
    }

    internal async Task<RouteStatus> Track(string address, string memo, DepositTerms? receipt, SavedSwap? saved,
        CancellationToken token)
    {
        CheckDeposit(address, memo);
        if (saved != null && (address != saved.Address || memo != saved.Memo)) throw new InvalidDataException();
        var url=StatusUrl+Uri.EscapeDataString(address);
        if(memo.Length>0) url+="&depositMemo="+Uri.EscapeDataString(memo);
        var result=await Fetch(url,null,token).ConfigureAwait(false);
        var status = RouteStatus.Read(result, address, memo, DateTimeOffset.UtcNow);
        if (saved != null && !saved.Matches(status)) throw new InvalidDataException();
        if (receipt != null)
        {
            if (receipt.Deposit != address || memo != "" || status.Updated < receipt.Estimate.Time.AddSeconds(-30))
                throw new InvalidDataException();
            await receipt.CheckReceipt(result.GetProperty("quoteResponse"), token).ConfigureAwait(false);
        }
        else if (saved?.Signature is string expected)
        {
            var response = result.GetProperty("quoteResponse");
            if (response.GetProperty("signature").GetString() != expected) throw new InvalidDataException();
            var fields = await Inspector.Ask(new { op = "order", response }, token).ConfigureAwait(false);
            if (fields.GetProperty("timestamp").GetDateTimeOffset() != saved.Created ||
                fields.GetProperty("depositAddress").GetString() != address) throw new InvalidDataException();
        }
        return status;
    }
}

public partial class Terminal
{
    TrackingPane? tracker;

    void ToggleTracking(object sender, RoutedEventArgs e)
    {
        if (tracker == null) ShowTracking(null);
        else CloseTracking();
    }

    internal void ShowTracking(DepositTerms? receipt)
    {
        if (pending != null || tracker != null) return;
        ClearOrder();
        if (DirectoryPanel.IsVisible) CloseDirectory(this, new RoutedEventArgs());
        Partner.Clear();
        ClearQuote();
        PreviewPane.Visibility = PreviewNote.Visibility = FeeHint.Visibility = OrderMode.Visibility = Visibility.Collapsed;
        TrackMode.Content = "Back to preview";
        SwapHeading.Text = "Track a deposit";
        OrderSlot.Content = tracker = new TrackingPane(this, receipt);
        OrderSlot.Visibility = Visibility.Visible;
        Status.Text = "Local only. Confirm before checking with 1Click.";
        Scroll.ScrollToHome();
    }

    void CloseTracking()
    {
        if (tracker == null) return;
        tracker.Clear();
        tracker = null;
        OrderSlot.Content = null;
        OrderSlot.Visibility = Visibility.Collapsed;
        PreviewPane.Visibility = PreviewNote.Visibility = FeeHint.Visibility = Visibility.Visible;
        TrackMode.Content = "Track & history";
        SwapHeading.Text = "Preview a rate";
        UpdatePair();
        Status.Text = "Deposit details cleared.";
    }

    internal Task ReadStatus(TrackingPane pane) => pane != tracker ? Task.CompletedTask :
        Run("Checking with NEAR 1Click…", "Could not match this deposit. Check the original receipt.",
            token => pane.Lookup(data, token));

    internal Task LocalReceipts(TrackingPane pane, Func<CancellationToken, Task<string>> action) =>
        tracker != pane ? Task.CompletedTask :
        Run("Opening local receipts…", "Could not update history. Reopen Saved and check the receipt.", action);
}
