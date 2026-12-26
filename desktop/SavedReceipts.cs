using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace ZecClient;

public partial class TrackingPane
{
    const int PageSize = 4;
    readonly SwapHistory history = new(SwapHistory.Root);
    List<SavedSwap>? rows;
    SavedSwap? saved;
    int start;
    bool confirming;

    SavedSwap? Current()
    {
        if (saved != null) return saved with { Last = Report ?? saved.Last };
        if (Terms is { } terms)
        {
            if (terms.Signature == null) return null;
            var route = terms.Swap.Route;
            return new SavedSwap(terms.Deposit, "", route.From.Id, route.To.Id,
                terms.Estimate.Time, terms.Signature, Report);
        }
        return Report is { } report
            ? new SavedSwap(Deposit.Text, DepositMemo.Text, report.Origin, report.Destination, report.Updated, null, report)
            : null;
    }

    void UpdateActions()
    {
        confirming = false;
        LocalActions.Visibility = Current() == null ? Visibility.Collapsed : Visibility.Visible;
        SaveNote.Text = saved == null
            ? "Save the address, memo and report under your Windows account. Separate from wallet backups."
            : "Saved on this PC. Anyone using this Windows account can open it.";
        RemoveButton.Content = "Forget";
        RemoveButton.Visibility = saved == null ? Visibility.Collapsed : Visibility.Visible;
        SaveButton.Content = saved == null ? "Save on this PC" : "Save update";
        SaveButton.IsEnabled = saved == null || Report != null && Report != saved.Last;
    }

    async void SaveClick(object sender, RoutedEventArgs e) => await Store(false);

    async void RemoveClick(object sender, RoutedEventArgs e)
    {
        if (saved == null) return;
        if (!confirming)
        {
            confirming = true;
            RemoveButton.Content = "Confirm removal";
            SaveNote.Text = "Remove this local receipt? This will not cancel the swap.";
            return;
        }
        await Store(true);
    }

    internal Task Store(bool remove) => terminal.LocalReceipts(this, async token =>
    {
        var value = remove ? saved : Current();
        if (value == null) return "Choose a deposit first.";
        AllowStatus.IsChecked = false;
        try { await Task.Run(() => history.Change(value, remove, token), token); }
        catch (LocalListFullException) { return "History is full. Forget a receipt before saving another."; }
        token.ThrowIfCancellationRequested();
        if (remove)
        {
            Clear();
            return "Local receipt removed. The swap is unchanged.";
        }
        saved = value;
        UpdateActions();
        return "Saved under your Windows account. Check for updates manually.";
    });

    async void SavedClick(object sender, RoutedEventArgs e) => await Browse();

    internal Task Browse() => terminal.LocalReceipts(this, async token =>
    {
        AllowStatus.IsChecked = false;
        UpdateActions();
        var list = await Task.Run(history.Read, token);
        token.ThrowIfCancellationRequested();
        rows = list;
        start = 0;
        ListPage();
        SavedPanel.Visibility = Visibility.Visible;
        LookupPanel.Visibility = Visibility.Collapsed;
        return "Saved on this PC. No network request.";
    });

    void ListPage()
    {
        SavedRows.Children.Clear();
        if (rows == null) return;
        int end = Math.Min(rows.Count, start + PageSize);
        Earlier.IsEnabled = start > 0;
        Later.IsEnabled = end < rows.Count;
        Range.Text = rows.Count == 0 ? "Nothing saved" : $"{start + 1} to {end} of {rows.Count}";
        if (rows.Count == 0)
        {
            SavedRows.Children.Add(new TextBlock { Text = "No saved swaps yet", FontSize = 20,
                HorizontalAlignment = HorizontalAlignment.Center });
            return;
        }
        for (int i = start; i < end; i++)
        {
            var item = rows[i];
            var state = item.Last?.State.Replace('_',' ') ?? "UNCHECKED";
            var when = (item.Last?.Updated ?? item.Created).UtcDateTime;
            var button = new Button {
                Content = $"{item.Pair}    ···{item.Address[^4..]}\n{when:dd MMM HH:mm} UTC    {state}",
                Padding = new Thickness(10,10,10,10), Margin = new Thickness(0,4,0,4)
            };
            button.Click += (_, _) => OpenSaved(item);
            SavedRows.Children.Add(button);
        }
    }

    void EarlierClick(object sender, RoutedEventArgs e)
    {
        if (start < PageSize) return;
        start -= PageSize;
        ListPage();
    }

    void LaterClick(object sender, RoutedEventArgs e)
    {
        if (rows == null || start + PageSize >= rows.Count) return;
        start += PageSize;
        ListPage();
    }

    void HideList()
    {
        rows = null;
        SavedRows.Children.Clear();
        SavedPanel.Visibility = Visibility.Collapsed;
        LookupPanel.Visibility = Visibility.Visible;
    }

    void BackClick(object sender, RoutedEventArgs e) => HideList();

    void OpenSaved(SavedSwap item)
    {
        Clear();
        Deposit.Text = item.Address;
        DepositMemo.Text = item.Memo;
        saved = item;
        ResetReport();
        if (item.Last != null) Display(item.Last);
        Source.Text = "Saved receipt   /   offline";
        terminal.Status.Text = "Saved details only. Confirm to check with 1Click.";
    }
}
