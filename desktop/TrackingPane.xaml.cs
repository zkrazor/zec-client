using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace ZecClient;

public partial class TrackingPane : UserControl
{
    readonly Terminal terminal;
    internal DepositTerms? Terms { get; private set; }
    internal RouteStatus? Report { get; private set; }
    int idIndex;

    internal TrackingPane(Terminal owner, DepositTerms? receipt)
    {
        terminal = owner;
        InitializeComponent();
        Deposit.Text = receipt?.Deposit ?? "";
        Terms = receipt;
        ResetReport();
    }

    void Edited(object sender, RoutedEventArgs e)
    {
        Terms = null;
        saved = null;
        ResetReport();
    }

    internal void Clear()
    {
        HideList();
        saved = null;
        Deposit.Clear();
        DepositMemo.Clear();
        Terms = null;
        ResetReport();
    }

    void ClearClick(object sender, RoutedEventArgs e)
    {
        Clear();
        terminal.Status.Text = "Deposit details cleared.";
    }

    void ResetReport()
    {
        Report = null;
        AllowStatus.IsChecked = false;
        TrackState.Text = "NO LOOKUP";
        Source.Text = "1Click report";
        TrackPair.Text = saved?.Pair ?? (Terms == null ? "Swap or bridge" :
            Terms.Swap.Route.From.Name + "  →  " + Terms.Swap.Route.To.Name);
        TrackDescription.Text = "Check one deposit. Confirm any payment in the receiving wallet.";
        TrackTime.Text = Deposited.Text = Paid.Text = Received.Text = Refunded.Text = IdLabel.Text = "";
        TransactionId.Clear();
        Numbers.Visibility = Transactions.Visibility = Visibility.Collapsed;
        EmptyArt.Visibility = Visibility.Visible;
        UpdateActions();
    }

    async void CheckClick(object sender, RoutedEventArgs e) => await terminal.ReadStatus(this);

    internal async Task<string> Lookup(PublicData provider, CancellationToken token)
    {
        if (AllowStatus.IsChecked != true) return "Confirm sharing for this lookup.";
        string address = Deposit.Text, memo = DepositMemo.Text;
        var receipt = Terms;
        var previous = Report;
        ResetReport();
        var stored = saved;
        var status = await provider.Track(address, memo, receipt, stored, token);
        token.ThrowIfCancellationRequested();
        if (Deposit.Text != address || DepositMemo.Text != memo || Terms != receipt || stored != saved)
            return "Input changed. Status discarded.";
        if (previous != null && (previous.Updated > status.Updated || previous.Origin != status.Origin ||
            previous.Destination != status.Destination)) throw new InvalidDataException();
        Display(status);
        return receipt == null && stored?.Signature == null ? "1Click report only. Verify the amount in your wallet." :
            "Signed deposit terms matched. Verify the amount in your wallet.";
    }

    void Display(RouteStatus status)
    {
        Report = status;
        TrackState.Text = status.State.Replace('_',' ');
        TrackDescription.Text = status.Description;
        TrackPair.Text = status.Pair;
        TrackTime.Text = $"Updated by 1Click   /   {status.Updated.UtcDateTime:dd MMM yyyy   HH:mm:ss} UTC";
        var from = RouteStatus.AssetById(status.Origin);
        Deposited.Text = RouteStatus.Amount(from, status.Deposited);
        Paid.Text = RouteStatus.Amount(from, status.Paid);
        Received.Text = RouteStatus.Amount(RouteStatus.AssetById(status.Destination), status.Received);
        Refunded.Text = RouteStatus.Amount(from, status.Refunded);
        EmptyArt.Visibility = Visibility.Collapsed;
        Numbers.Visibility = Visibility.Visible;
        idIndex = 0;
        ShowId();
        UpdateActions();
    }

    void ShowId()
    {
        if (Report is not { } status) return;
        int sources = status.SourceIds.Length, count = sources + status.DestinationIds.Length;
        if (count == 0) return;
        idIndex %= count;
        Transactions.Visibility = Visibility.Visible;
        NextId.Visibility = count > 1 ? Visibility.Visible : Visibility.Collapsed;
        string side = idIndex < sources ? "Origin" : "Destination";
        IdLabel.Text = $"{side} transaction   /   {idIndex + 1} of {count}";
        TransactionId.Text = idIndex < sources ? status.SourceIds[idIndex] : status.DestinationIds[idIndex - sources];
    }

    void NextClick(object sender, RoutedEventArgs e)
    {
        idIndex++;
        ShowId();
    }
}
