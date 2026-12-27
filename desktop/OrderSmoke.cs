using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace ZecClient;

public partial class Terminal
{
    static async Task<DepositTerms> TestOrderTerms(string transparent, JsonElement preview)
    {
        static void Require(bool ok, string step)
        {
            if (!ok) throw new InvalidOperationException("Swap " + step);
        }

        static async Task Reject(Func<Task> check, string step)
        {
            try { await check(); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("Swap accepted " + step);
        }

        var now = DateTimeOffset.UtcNow;
        var token = CancellationToken.None;
        var sol = new string('1', 31) + "2";
        var other = new string('1', 31) + "3";
        var route = Route.Create(0, true, "0.1", now);
        var request = new ExternalSwap(route, sol, transparent);
        Require(Asset.Others.Count(ExternalSwap.Supported) == 3, "supported pairs");
        Require(!ExternalSwap.Supported(route.From with { Decimals = 8 }) &&
            !ExternalSwap.Supported(route.From with { Id = "other" }), "asset identity");
        await request.ValidateInputs(token);
        await new ExternalSwap(Route.Create(0, false, "0.1", now), transparent, sol).ValidateInputs(token);
        await Reject(() => (request with { Recipient = Asset.Native.Example }).ValidateInputs(token), "shielded handoff");
        await Reject(() => (request with { Refund = route.From.Example }).ValidateInputs(token), "sample refund");
        await Reject(() => (request with { Refund = PublicData.Token2022 }).ValidateInputs(token), "known Solana program");
        await Reject(() => (request with { Recipient = other }).ValidateInputs(token), "wrong receiver chain");
        await Reject(() => request.Verify(preview, token), "preview signature");

        // Check the desktop policy separately from the Rust provider-signature tests.
        var fields = JsonSerializer.SerializeToNode(request.Body())!.AsObject();
        Require(fields["dry"]!.GetValue<bool>() == false && fields["refundTo"]!.GetValue<string>() == sol &&
            fields["recipient"]!.GetValue<string>() == transparent, "explicit wallet addresses");
        fields["timestamp"] = now;
        fields["amountIn"] = route.Amount;
        fields["minAmountIn"] = route.Amount;
        fields["amountOut"] = "12500000";
        fields["minAmountOut"] = "12375000";
        fields["depositAddress"] = other;
        fields["withdrawFee"] = "250";
        fields["refundFee"] = "10000";
        Task<DepositTerms> Read() => request.ReadSignedFields(JsonSerializer.SerializeToElement(fields), now, token);
        var accepted = await Read();
        Require(accepted.Estimate.Minimum == "0.12375 ZEC" && accepted.WithdrawalFee == "0.0000025 ZEC" &&
            accepted.RefundFee == "0.00001 SOL" && accepted.Active(now) && !accepted.Active(accepted.SendBy),
            "exact units and deposit cutoff");

        async Task Change(string name, JsonNode value)
        {
            var prior = fields[name];
            fields[name] = value;
            await Reject(Read, name);
            fields[name] = prior;
        }
        await Change("recipient", sol);
        await Change("refundTo", other);
        await Change("depositAddress", sol);
        await Change("depositAddress", "not-an-address");
        await Change("dry", true);
        await Change("originAsset", "other");
        await Change("destinationAsset", "other");
        await Change("timestamp", now.AddMinutes(-3));
        await Change("deadline", now.AddMinutes(4));
        await Change("timeWhenInactive", now.AddMinutes(4));
        fields["timeWhenInactive"] = now.AddMinutes(10);
        var shorter = await Read();
        Require(shorter.EffectiveDeadline < route.Deadline && shorter.SendBy == shorter.EffectiveDeadline.AddMinutes(-5),
            "earlier timeWhenInactive tightens SendBy");
        fields.Remove("timeWhenInactive");
        await Change("amountIn", "1");
        await Change("minAmountOut", "12374999");
        await Change("refundFee", "-1");
        return accepted;
    }

    async Task TestOrderView(Replay replay, DepositTerms accepted, Action<int> page, Action<string> capture)
    {
        static void Require(bool ok, string name)
        {
            if (!ok) throw new InvalidOperationException("Order screen " + name);
        }
        var args = new System.Windows.RoutedEventArgs();
        page(2);
        int prior = replay.Seen.Count;
        var swap = accepted.Swap;
        Quantity.Text = "0.1";
        ToggleOrder(this, args);
        var pane = OrderSlot.Content as SwapPane ?? throw new InvalidOperationException("missing order pane");
        pane.Refund.Text = swap.Refund;
        pane.Consent.IsChecked = true;
        pane.Payout.Text = swap.Recipient;
        Require(!pane.Request.IsEnabled && pane.Consent.IsChecked != true, "edit resets consent");
        capture("external");
        await pane.RequestTerms(data, CancellationToken.None);
        pane.Payout.Text = "invalid";
        pane.Consent.IsChecked = true;
        await pane.RequestTerms(data, CancellationToken.None);
        Require(replay.Seen.Count == prior && pane.Consent.IsChecked != true, "bad address stays local");
        pane.Payout.Text = swap.Recipient;
        pane.Key.Password = "test.only.key";
        pane.Consent.IsChecked = true;
        replay.Order = swap;
        try
        {
            await pane.RequestTerms(data, CancellationToken.None);
            throw new InvalidOperationException("untrusted deposit displayed");
        }
        catch (InvalidDataException) { }
        finally { replay.Order = null; }
        Require(!replay.Bad && replay.Seen.Count == prior + 1 && replay.WithKey == 2 &&
            pane.Consent.IsChecked == false && pane.Key.Password.Length == 0 && pane.DepositAddress.Text == "",
            "one request, no fallback");
        pane.Present(accepted);
        Require(pane.Payout.IsReadOnly && pane.Refund.IsReadOnly && pane.DepositAddress.Text == "", "review first");
        capture("order-review");
        pane.RevealClick(this, args);
        Require(pane.DepositAddress.Text == accepted.Deposit, "reveal deposit");
        capture("order-deposit");
        pane.TrackClick(this, args);
        var tracking = tracker ?? throw new InvalidOperationException("missing tracking handoff");
        Require(tracking.Deposit.Text == accepted.Deposit && tracking.AllowStatus.IsChecked == false &&
            OrderSlot.Content == tracking && pane.DepositAddress.Text == "" && pane.Refund.Text == "" &&
            !pane.Refund.CanUndo && replay.Seen.Count == prior + 1, "track without sending");
        tracking.AllowStatus.IsChecked = true;
        await ReadStatus(tracking);
        Require(tracking.TrackState.Text == "NO LOOKUP" && tracking.Terms == accepted && replay.Seen.Count == prior + 2 &&
            tracking.AllowStatus.IsChecked == false, "reject success without original signed terms");
        tracking.Deposit.Clear();
        Require(tracking.Terms == null, "forget receipt on address edit");
        CloseTracking();

        ShowTracking(accepted with { Signature = "ed25519:" + new string('A', 88) });
        await tracker!.Store(false);
        CloseTracking();
        ShowTracking(null);
        var restored = tracker!;
        await restored.Browse();
        ((System.Windows.Controls.Button)restored.SavedRows.Children[0]).RaiseEvent(
            new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        Require(restored.Deposit.Text == accepted.Deposit && restored.Report == null &&
            !restored.SaveButton.IsEnabled && replay.Seen.Count == prior + 2, "saved pending order");
        restored.AllowStatus.IsChecked = true;
        await ReadStatus(restored);
        Require(restored.Report == null && replay.Seen.Count == prior + 3 &&
            restored.AllowStatus.IsChecked == false, "saved order requires original signature");
        await restored.Store(true);
        CloseTracking();
        ToggleOrder(this, args);
        pane = OrderSlot.Content as SwapPane ?? throw new InvalidOperationException("missing order pane");
        pane.Present(accepted with { Swap = swap with { Route = swap.Route with { Deadline = DateTimeOffset.UtcNow } } });
        pane.RevealClick(this, args);
        Require(pane.DepositAddress.Text == "" && pane.Expired.Visibility == System.Windows.Visibility.Visible,
            "expired instructions");
        page(1);
        Require(OrderSlot.Content == null && tracking.Deposit.Text == "", "navigation cleanup");
        page(2);
        ToggleOrder(this, args);
        pane = OrderSlot.Content as SwapPane ?? throw new InvalidOperationException("missing order pane");
        pane.Payout.Text = swap.Recipient;
        pane.Refund.Text = swap.Refund;
        pane.Consent.IsChecked = true;
        ClearWalletData();
        Require(OrderSlot.Content == null && Quantity.Text == "" && pane.Payout.Text == "" &&
            pane.Consent.IsChecked == false && !pane.Payout.CanUndo, "lock cleanup");
    }
}
