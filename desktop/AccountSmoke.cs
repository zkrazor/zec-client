using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace ZecClient;

public partial class Terminal
{
    async Task TestAccounts(Replay replay, PortfolioPane pane, Portfolio snapshot, Action<bool,string> check)
    {
        int requests = replay.Seen.Count;
        var storage = new SavedAccounts();
        string file = Path.Combine(SavedAccounts.Root, "accounts.dat");
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        AccountPane Panel() => pane.AccountSlot.Content as AccountPane ??
            throw new InvalidOperationException("Missing account list. " + Status.Text);
        check(!File.Exists(file), "no automatic address storage");
        foreach (string bad in new[] { new string('Q', 88), PublicData.SolZec, new string('A', 32) })
        {
            pane.Address.Text = bad;
            await pane.OpenAccounts(true);
            check(pane.AccountSlot.Content == null && !File.Exists(file), "reject invalid public wallet");
        }

        pane.Address.Text = SampleMint;
        pane.Show(snapshot);
        WatchPortfolio();
        await pane.OpenAccounts(true);
        var add = Panel();
        check(!watch.IsEnabled && add.Accounts.Items.Count == 0, "saving stops automatic updates");
        add.AccountName.Text = "    ";
        await add.Apply();
        check(!File.Exists(file), "empty label");
        add.AccountName.Text = "Watch one";
        await add.Apply();
        var bytes = File.ReadAllBytes(file);
        var saved = storage.Read().Single();
        check(saved == new SavedAccount("Watch one", SampleMint) &&
            bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(SampleMint)) < 0 &&
            bytes.AsSpan().IndexOf("Watch one"u8) < 0, "protected address and label");
        check(add.AccountName.Text == "" && !add.AccountName.CanUndo && add.FullAddress.Text == "" &&
            pane.AddressTitle.Text == saved.Label, "close clears editor");

        pane.Clear();
        await pane.OpenAccounts(false);
        var book = Panel();
        check(book.Accounts.Items.Count == 1 && book.FullAddress.Text == SampleMint, "local accounts list");
        await book.Apply();
        check(pane.Address.Text == SampleMint && pane.Snapshot == null && !pane.Watch.IsEnabled &&
            pane.NativeAmount.Text == "••••", "manual load after selecting account");

        await pane.OpenAccounts(false);
        book = Panel();
        Click(book.Rename);
        book.AccountName.Text = "Revised";
        await book.Apply();
        var newer = new SavedAccounts().Read().Single();
        check(newer == saved with { Label = "Revised" }, "rename persisted");
        try
        {
            storage.Change(saved, null, CancellationToken.None);
            throw new InvalidOperationException("removed a stale account");
        }
        catch (InvalidDataException) { }
        try
        {
            storage.Change(null, new SavedAccount("revised", SampleCurve), CancellationToken.None);
            throw new InvalidOperationException("accepted a duplicate label");
        }
        catch (DuplicateAccountException) { }
        var good = File.ReadAllBytes(file);
        var broken = good.ToArray();
        broken[broken.Length / 2] ^= 1;
        File.WriteAllBytes(file, broken);
        try
        {
            storage.Change(newer, null, CancellationToken.None);
            throw new InvalidOperationException("overwrote unreadable accounts");
        }
        catch (CryptographicException) { }
        check(broken.SequenceEqual(File.ReadAllBytes(file)), "preserve unreadable list");
        File.WriteAllBytes(file, good);
        await pane.OpenAccounts(false);
        book = Panel();
        Click(book.Remove);
        check(File.Exists(file) && (string)book.PrimaryAction.Content == "Confirm removal", "removal confirmation");
        Click(book.CancelEdit);
        check(storage.Read().Single() == newer, "cancel removal");
        Click(book.Remove);
        await book.Apply();
        check(!File.Exists(file) && pane.Address.Text == "" && pane.AddressTitle.ToolTip == null,
            "remove selected account");
        pane.Address.Text = SampleMint;
        await pane.OpenAccounts(true);
        var draft = Panel();
        draft.AccountName.Text = "Temporary";
        SwitchTo(0);
        check(pane.AccountSlot.Content == null && draft.AccountName.Text == "" && draft.FullAddress.Text == "" &&
            pane.Address.Text == "" && !File.Exists(file), "navigation clears unsaved account");
        SwitchTo(8);
        check(replay.Seen.Count == requests, "saved account actions made no network requests");
    }
}
