using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace ZecClient;

public partial class PortfolioPane : UserControl
{
    public const double RowHeight = 44;
    readonly Terminal owner;
    internal Portfolio? Snapshot { get; private set; }
    Portfolio? start;
    List<PositionChange>? changes;
    bool comparing;
    bool revealed;
    internal Holding? SelectedHolding => Rows.SelectedItem is PositionChange value ? value.Current : Rows.SelectedItem as Holding;

    internal PortfolioPane(Terminal parent)
    {
        owner = parent;
        InitializeComponent();
    }

    // Keep whole rows visible without letting the list expand the outer scroll area.
    void FitHoldings(object sender, SizeChangedEventArgs e)
    {
        Rows.Width = e.NewSize.Width;
        Rows.Height = Math.Floor(e.NewSize.Height / RowHeight) * RowHeight;
        Canvas.SetTop(Rows, (e.NewSize.Height - Rows.Height) / 2);
    }

    internal void Mask(ChainWallet? wallet)
    {
        revealed = false;
        NativeAmount.Text = "••••";
        NativeState.Text = "Last local scan";
        NativeButton.Content = wallet?.Unlocked == true ? "Show balance" : "Open wallet";
    }

    void NativeClick(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is not Suite suite) return;
        if (suite.main is not { Unlocked: true } wallet)
        {
            Mask(null);
            suite.WalletAction("Open");
        }
        else if (revealed) Mask(wallet);
        else
        {
            revealed = true;
            NativeAmount.Text = wallet.BalanceText;
            NativeState.Text = wallet.Confirmed.Text + "   /   Last scan";
            NativeButton.Content = "Hide balance";
        }
    }

    internal void Clear()
    {
        CloseAccounts();
        Mask((Window.GetWindow(this) as Suite)?.main);
        Address.Clear();
        ResetRows();
    }

    void ResetRows()
    {
        Snapshot = start = null;
        changes = null;
        comparing = false;
        RowsHeading.Text = "Solana holdings";
        System.Windows.Automation.AutomationProperties.SetName(Rows, RowsHeading.Text);
        Compare.Visibility = Restart.Visibility = Visibility.Collapsed;
        Compare.Content = "Changes";
        Restart.IsEnabled = false;
        Rows.ItemsSource = null;
        Empty.Visibility = Visibility.Visible;
        Hint.Text = Address.Text.Trim().Length == 0 ? "Enter a public address to view its holdings." :
            "Choose Load balances to view these holdings.";
        Watch.IsEnabled = false;
        Count.Text = "";
        Load.Content = "Load balances";
        Stamp.ToolTip = null;
        Stamp.Text = "Read only. Cleared when you leave.";
        ResetDetail();
    }

    void ResetDetail()
    {
        Intro.Visibility = Visibility.Visible;
        Detail.Visibility = Visibility.Collapsed;
        Id.Clear();
        Id.ToolTip = Amount.ToolTip = State.ToolTip = null;
        NameLabel.Text = State.Text = Amount.Text = Note.Text = "";
    }

    void Edited(object sender, TextChangedEventArgs e)
    {
        owner.EndPortfolioWatch();
        AddressTitle.Text = "Solana address";
        AddressTitle.ToolTip = null;
        SaveAccount.Visibility = Address.Text.Trim().Length is >= 32 and <= 44 ? Visibility.Visible : Visibility.Collapsed;
        ResetRows();
    }

    void ForgetClick(object sender, RoutedEventArgs e)
    {
        Clear();
        owner.Status.Text = "Balances hidden and address cleared.";
    }

    async void ReadClick(object sender, RoutedEventArgs e) => await owner.RefreshPortfolio();
    void WatchClick(object sender, RoutedEventArgs e) => owner.WatchPortfolio();
    void CurveClick(object sender, RoutedEventArgs e) => owner.OpenHolding(true);
    void PoolClick(object sender, RoutedEventArgs e) => owner.OpenHolding(false);

    internal void Show(Portfolio next)
    {
        if (next.Exists)
        {
            start ??= next;
            changes = PositionChange.Between(start, next);
        }
        else
        {
            start = null;
            changes = null;
            comparing = false;
        }
        Snapshot = next;
        Watch.IsEnabled = next.Exists;
        Load.Content = next.Exists ? "Refresh balances" : "Load balances";
        DrawRows();
    }

    void CompareClick(object sender, RoutedEventArgs e)
    {
        if (start == null) return;
        comparing = !comparing;
        DrawRows();
    }

    void RestartClick(object sender, RoutedEventArgs e)
    {
        if (Snapshot is not { Exists: true } current) return;
        start = current;
        changes = [];
        DrawRows();
        owner.Status.Text = "Future changes will use this snapshot. No new lookup.";
    }

    void DrawRows()
    {
        var next = Snapshot!;
        var selected = SelectedHolding?.Mint;
        Compare.Visibility = next.Exists ? Visibility.Visible : Visibility.Collapsed;
        Restart.Visibility = comparing ? Visibility.Visible : Visibility.Collapsed;
        Restart.IsEnabled = !ReferenceEquals(start, next);
        RowsHeading.Text = comparing ? "Balance changes" : "Solana holdings";
        System.Windows.Automation.AutomationProperties.SetName(Rows, RowsHeading.Text);
        Stamp.ToolTip = FormattableString.Invariant($"Slots {next.Slots.Min():N0} to {next.Slots.Max():N0}");
        object? pick;
        if (comparing)
        {
            var values = changes!;
            Count.Text = values.Count == 1 ? "1 asset" : $"{values.Count} assets";
            Compare.Content = "Holdings";
            Stamp.Text = FormattableString.Invariant($"From {start!.At:dd MMM HH:mm:ss}   /   To {next.At:dd MMM HH:mm:ss} UTC");
            Hint.Text = ReferenceEquals(start, next) ? "Refresh balances to compare with this snapshot." :
                "No changes since the starting balance.";
            Rows.ItemsSource = values;
            pick = values.FirstOrDefault(item => item.Current.Mint == selected);
        }
        else
        {
            int held = next.Items.Count(v => v.Units > 0);
            Count.Text = next.Exists ? (held == 1 ? "1 asset held" : $"{held} assets held") : "";
            Compare.Content = changes is { Count: > 0 } ? $"Changes ({changes.Count})" : "Changes";
            Hint.Text = "No wallet or token accounts found.";
            Stamp.Text = FormattableString.Invariant($"Finalized   /   {next.At:dd MMM yyyy   HH:mm:ss} UTC");
            Rows.ItemsSource = next.Exists ? next.Items : null;
            pick = next.Items.FirstOrDefault(item => item.Mint == selected);
        }
        Empty.Visibility = Rows.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (Rows.Items.Count == 0) { ResetDetail(); return; }
        Rows.SelectedItem = pick ?? Rows.Items[0];
        Rows.ScrollIntoView(Rows.SelectedItem);
    }

    void Selected(object sender, SelectionChangedEventArgs e)
    {
        ResetDetail();
        if (SelectedHolding is not Holding h) return;
        Intro.Visibility = Visibility.Collapsed;
        Detail.Visibility = Visibility.Visible;
        bool native = h.Mint.Length == 0;
        NameLabel.Text = h.Ticker + "   /   Solana";
        IdLabel.Text = native ? "Wallet address" : "Token mint";
        Id.Text = native ? Address.Text.Trim() : h.Mint;
        Amount.Text = h.Summary;
        Amount.ToolTip = h.Balance;
        State.Text = native ? "Native SOL" : h.Accounts == 0 ? "No balance at this address" :
            (h.Accounts == 1 ? "1 token account" : $"{h.Accounts} token accounts") +
            (h.Frozen == 0 ? "" : h.Format(h.Frozen).Length > 22 ? "   /   Includes frozen funds" : "   /   " + h.Format(h.Frozen) + " frozen");
        if (h.Frozen > 0) State.ToolTip = "Frozen   " + h.Format(h.Frozen);
        Note.Text = Rows.SelectedItem is PositionChange movement ? movement.Details : h.Mint switch {
            PublicData.SolZec => "Bridged ZEC is separate from native Zcash. Check the mint before trading.",
            "" => "SOL is used for Solana network fees. Wrapped SOL is listed separately.",
            _ => "Balances can include restricted tokens. Verify the full mint before using a pair."
        };
        Curve.Visibility = h.Scale == 6 && h.Mint != PublicData.UsdcMint ? Visibility.Visible : Visibility.Collapsed;
    }
}

public partial class Terminal
{
    PortfolioPane? portfolio;
    internal void EndPortfolioWatch() { if (watching == "portfolio") StopWatching(); }
    internal void WatchPortfolio() => SetWatch("portfolio");
    internal void MaskNative(ChainWallet? wallet) => portfolio?.Mask(wallet);

    internal Task RefreshPortfolio(bool refresh = false)
    {
        if (!refresh) StopWatching();
        var pane = portfolio ?? throw new InvalidOperationException();
        var address = pane.Address.Text.Trim();
        if (address.Length is < 32 or > 44)
        {
            Status.Text = "Enter a public Solana wallet address. Nothing was sent.";
            return Task.CompletedTask;
        }
        return Run("Reading public Solana balances…", "Lookup failed. Check the address and the time of any previous reading.", async token =>
        {
            var prior = pane.Snapshot;
            var next = await data.ReadPortfolio(address, prior, token);
            token.ThrowIfCancellationRequested();
            if (address != pane.Address.Text.Trim()) throw new OperationCanceledException();
            if (!next.Exists && refresh) return "Wallet no longer found. Previous balances are historical.";
            pane.Show(next);
            return next.Exists ? "Public balances only. Clearing the address stops updates." :
                "Check the address. Solana reported no accounts.";
        });
    }

    internal void OpenHolding(bool curve)
    {
        if (pending != null || portfolio?.SelectedHolding is not Holding h) return;
        string mint = h.Mint == "" ? PublicData.SolMint : h.Mint;
        SwitchTo(curve ? 7 : 5);
        if (curve)
        {
            curves!.LookupMint.Text = mint;
            Status.Text = "Choose Check mint to inspect this token on Solana.";
        }
        else
        {
            PoolQuery.Text = mint;
            Status.Text = "Filtered by mint. Load pools to refresh or browse other pages.";
        }
    }
}
