using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace ZecClient;

public partial class AccountPane : UserControl
{
    public const double RowHeight = 72;
    readonly PortfolioPane parent;
    readonly SavedAccounts storage;
    SavedAccount? original;
    bool removing;

    internal AccountPane(PortfolioPane parent, SavedAccounts storage, List<SavedAccount> rows, string address)
    {
        this.parent = parent;
        this.storage = storage;
        InitializeComponent();
        Accounts.ItemsSource = rows;
        Empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var existing = rows.Find(row => row.Address == address);
        if (address.Length > 0 && existing == null)
        {
            Title.Text = "Save this address";
            FullAddress.Text = address;
            Edit();
        }
        else if (rows.Count > 0)
        {
            Accounts.SelectedItem = existing ?? rows[0];
            Accounts.ScrollIntoView(Accounts.SelectedItem);
        }
        else
        {
            Title.Text = "Save an account";
            Notice.Text = "Paste a public Solana address in Portfolio, then choose Save. No balance lookup is needed.";
            PrimaryAction.Content = "Enter address";
            Manage.Visibility = Visibility.Collapsed;
        }
    }

    void FitAccounts(object sender, SizeChangedEventArgs e)
    {
        Accounts.Width = e.NewSize.Width;
        Accounts.Height = Math.Floor(e.NewSize.Height / RowHeight) * RowHeight;
        if (Accounts.SelectedItem != null) Accounts.ScrollIntoView(Accounts.SelectedItem);
    }

    void SelectAccount(object sender, SelectionChangedEventArgs e) => ShowAccount();

    void ShowAccount()
    {
        if (Accounts.SelectedItem is not SavedAccount account) return;
        original = account;
        removing = false;
        AccountName.Clear();
        Title.Text = account.Label;
        FullAddress.Text = account.Address;
        Notice.Text = "Use this address in Portfolio. Balances load only when you ask.";
        PrimaryAction.Content = "Use address";
        EditPanel.Visibility = CancelEdit.Visibility = Visibility.Collapsed;
        Manage.Visibility = Visibility.Visible;
    }

    void Edit()
    {
        AccountName.Text = original?.Label ?? "";
        Notice.Text = "Only the name and address are saved on this PC. Use a name you recognize.";
        PrimaryAction.Content = original == null ? "Save on this PC" : "Save changes";
        Manage.Visibility = Visibility.Collapsed;
        EditPanel.Visibility = CancelEdit.Visibility = Visibility.Visible;
    }

    void BackClick(object sender, RoutedEventArgs e) => parent.CloseAccounts();

    internal void Clear()
    {
        Accounts.ItemsSource = null;
        original = null;
        AccountName.Clear();
        FullAddress.Text = Title.Text = "";
    }

    void RenameClick(object sender, RoutedEventArgs e)
    {
        Edit();
        AccountName.Focus();
        AccountName.SelectAll();
    }

    void RemoveClick(object sender, RoutedEventArgs e)
    {
        removing = true;
        Notice.Text = "Remove this address from the list on this PC? The account and its funds will stay on Solana.";
        PrimaryAction.Content = "Confirm removal";
        Manage.Visibility = Visibility.Collapsed;
        CancelEdit.Visibility = Visibility.Visible;
    }

    void CancelClick(object sender, RoutedEventArgs e)
    {
        if (original == null) parent.CloseAccounts();
        else ShowAccount();
    }

    async void ActionClick(object sender, RoutedEventArgs e) => await Apply();

    internal Task Apply()
    {
        if (!removing && EditPanel.Visibility != Visibility.Visible)
        {
            parent.UseAccount(original);
            return Task.CompletedTask;
        }

        var prior = original;
        SavedAccount? updated = null;
        if (!removing)
        {
            var label = AccountName.Text.Trim();
            if (!SavedAccount.ValidLabel(label))
            {
                Notice.Text = "Use up to 28 letters, numbers, spaces, periods, underscores or hyphens.";
                AccountName.Focus();
                return Task.CompletedTask;
            }
            updated = new SavedAccount(label, FullAddress.Text);
        }
        return parent.Owner.LocalAccounts(async token =>
        {
            try { await Task.Run(() => storage.Change(prior, updated, token), token); }
            catch (LocalListFullException) { return "The list holds 24 accounts. Remove one to add another."; }
            catch (DuplicateAccountException) { return "That name is already saved. Choose a different name."; }
            token.ThrowIfCancellationRequested();
            if (updated == null)
            {
                if (prior?.Address == parent.Address.Text.Trim()) parent.Clear();
                else parent.CloseAccounts();
                return "Removed from this PC.";
            }
            parent.UseAccount(updated);
            return "Saved on this PC. No balance request.";
        });
    }
}

public partial class PortfolioPane
{
    internal Terminal Owner => owner;

    async void BookClick(object sender, RoutedEventArgs e) => await OpenAccounts(false);
    async void SaveAccountClick(object sender, RoutedEventArgs e) => await OpenAccounts(true);

    internal Task OpenAccounts(bool save)
    {
        owner.EndPortfolioWatch();
        Mask((Window.GetWindow(this) as Suite)?.main);
        string address = save ? Address.Text.Trim() : "";
        return owner.LocalAccounts(async token =>
        {
            if (save)
            {
                if (PublicData.KnownSolanaAsset(address)) return "Enter a Solana wallet address. This is a mint or program.";
                try { await PublicData.CheckSolanaAddress(address, token); }
                catch (InvalidDataException) { return "Check the public Solana address. Nothing was saved."; }
            }
            var storage = new SavedAccounts();
            var rows = await Task.Run(storage.Read, token);
            token.ThrowIfCancellationRequested();
            if (save && address != Address.Text.Trim()) return "Address changed. Nothing was saved.";
            var panel = new AccountPane(this, storage, rows, address);
            AccountSlot.Content = panel;
            Balances.Visibility = AssetDetails.Visibility = Visibility.Collapsed;
            AccountSlot.Visibility = Visibility.Visible;
            return "Local only. Automatic updates are off.";
        });
    }

    internal void CloseAccounts()
    {
        if (AccountSlot.Content is not AccountPane panel) return;
        panel.Clear();
        AccountSlot.Visibility = Visibility.Collapsed;
        AccountSlot.Content = null;
        Balances.Visibility = AssetDetails.Visibility = Visibility.Visible;
        owner.Status.Text = "Back in Portfolio. Automatic updates are off.";
    }

    internal void UseAccount(SavedAccount? account)
    {
        CloseAccounts();
        if (account == null)
        {
            Address.Focus();
            return;
        }
        if (Address.Text.Trim() != account.Address) Address.Text = account.Address;
        AddressTitle.Text = account.Label;
        AddressTitle.ToolTip = account.Label;
        SaveAccount.Visibility = Visibility.Collapsed;
        owner.Status.Text = "Address selected. Load balances to share it with Solana RPC.";
    }
}

public partial class Terminal
{
    internal Task LocalAccounts(Func<System.Threading.CancellationToken,Task<string>> action) =>
        Run("Opening saved accounts…", "Could not update saved accounts. Reopen the list and try again.", action);
}
