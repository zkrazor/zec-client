using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace ZecClient;

public partial class Terminal
{
    // Only a source and interval selected on the visible page can be watched.
    readonly DispatcherTimer watch = new() { Interval = TimeSpan.FromMinutes(1) };
    string watching = "";
    bool dailyChart;
    int watchVersion;
    Pool[] pools = [];

    void SetWatch(string target)
    {
        if (target == watching) { StopWatching(); return; }
        StopWatching();
        if (pending != null || closed) return;
        if (target == "node" && tip != null && NodeWatch.IsEnabled)
        {
            NodeWatch.Content = "Stop updates";
            Status.Text = $"Checking {tip.Source} every minute while Network is open.";
        }
        else if (target == "market" && market != null && PriceWatch.IsEnabled)
        {
            PriceWatch.Content = "Stop updates";
            Status.Text = "Checking Coinbase through Tor every minute while Markets is open.";
        }
        else if (target == "portfolio" && portfolio?.Watch.IsEnabled == true && portfolio.Snapshot != null)
        {
            portfolio.Watch.Content = "Stop updates";
            Status.Text = "Sending this address to Solana RPC every minute while Portfolio is open.";
        }
        else if (target == "curves" && curves?.Watch.IsEnabled == true && curves.Book != null)
        {
            curves.Watch.Content = "Stop updates";
            Status.Text = curves.Book.Page == 0 ? "Refreshing this mint on Solana every minute." :
                "Refreshing this page with GeckoTerminal and Solana every minute.";
        }
        else if (target == "pool" && PoolWatch.IsEnabled && PoolChart.Visibility == Visibility.Visible &&
            PoolList.SelectedItem is Pool p && PoolLine.Points?.Count > 1)
        {
            PoolWatch.Content = "Stop updates";
            Status.Text = $"Checking {p.Label} prices and trades on GeckoTerminal every minute.";
        }
        else return;
        watching = target;
        watch.Start();
    }

    void CookieEdited(object sender, RoutedEventArgs e)
    {
        if (watching == "node" && !publicSource) StopWatching();
    }

    void WatchClick(object sender, RoutedEventArgs e) => SetWatch(sender == NodeWatch ? "node" : sender == PoolWatch ? "pool" : "market");

    void StopWatching()
    {
        watchVersion++;
        watch.Stop();
        if (watching == "") return;
        pending?.Cancel();
        watching = "";
        NodeWatch.Content = PriceWatch.Content = "Update every minute";
        PoolWatch.Content = "Update every minute";
        if (portfolio != null) portfolio.Watch.Content = "Update every minute";
        if (curves != null) curves.Watch.Content = "Update every minute";
        Status.Text = "Automatic updates stopped.";
    }

    async Task RefreshWatch()
    {
        watch.Stop();
        if (watching == "" || closed || !IsVisible ||
            Window.GetWindow(this)?.WindowState == WindowState.Minimized)
        {
            StopWatching();
            return;
        }
        if (pending != null)
        {
            // Keep an unrelated user-initiated operation running; retry on the next tick.
            watch.Start();
            return;
        }
        int version = watchVersion;
        var previousTip = tip;
        var previousMarket = market;
        var previousPool = PoolLine.Points;
        var previousBook = curves?.Book;
        var previousPortfolio = portfolio?.Snapshot;
        if (watching == "node") await ReadNode(publicSource);
        else if (watching == "pool") await RefreshTape();
        else if (watching == "portfolio" && previousPortfolio != null) await RefreshPortfolio(true);
        else if (watching == "curves" && previousBook != null) await RefreshCurves(previousBook.Page, true);
        else if (watching == "market") await ReadMarket(dailyChart);
        else { StopWatching(); return; }
        if (version != watchVersion) return;
        if (ReferenceEquals(previousTip,tip) && ReferenceEquals(previousMarket,market) &&
            ReferenceEquals(previousPortfolio,portfolio?.Snapshot) &&
            ReferenceEquals(previousBook,curves?.Book) && ReferenceEquals(previousPool,PoolLine.Points))
        {
            string error = Status.Text;
            StopWatching();
            Status.Text = error + " Updates stopped.";
        }
        else watch.Start();
    }

    void FilterPools(object sender, TextChangedEventArgs e)
    {
        if (PoolList != null) ApplyPools();
    }

    void SortPools(object sender, RoutedEventArgs e)
    {
        byLiquidity = !byLiquidity;
        SortPoolButton.Content = byLiquidity ? "By liquidity" : "By volume";
        ApplyPools();
    }

    bool byLiquidity;
    void ApplyPools()
    {
        string query = PoolQuery.Text.Trim();
        var shown = pools.Where(p => p.Label.Contains(query,StringComparison.OrdinalIgnoreCase) ||
            p.Address.Contains(query,StringComparison.Ordinal) || p.Base.Contains(query,StringComparison.Ordinal) ||
            p.Quote.Contains(query,StringComparison.Ordinal))
            .OrderByDescending(p => byLiquidity ? p.Liquidity : p.Volume).ToArray();
        var item = PoolList.SelectedItem as Pool;
        PoolList.ItemsSource = shown;
        if (shown.Length == 0)
        {
            PoolPage.Text = pools.Length == 0 ? "Load pools to search." : "No matches on this page.";
            return;
        }
        PoolList.SelectedItem = item != null && shown.Contains(item) ? item : shown[0];
        PoolList.ScrollIntoView(PoolList.SelectedItem);
        PoolPage.Text = $"Page {poolPage}   /   {shown.Length} of {pools.Length} pools   /   {poolTime:HH:mm:ss} UTC";
    }
    DateTime poolTime;
}
