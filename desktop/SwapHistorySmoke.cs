using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace ZecClient;

public partial class Terminal
{
    async Task TestSwapHistory(Replay replay, TrackingPane pane, Action<bool,string> check)
    {
        string file = Path.Combine(SwapHistory.Root, "swaps.dat");
        int prior = replay.Seen.Count;
        check(!File.Exists(file) && pane.Report?.State == "REFUNDED", "no automatic saves");
        await pane.Store(false);
        var stored = File.ReadAllBytes(file);
        check(stored.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Replay.DepositId)) < 0 &&
            stored.AsSpan().IndexOf("REFUNDED"u8) < 0, "encrypted swap file");
        var vault = new SwapHistory(SwapHistory.Root);
        var first = vault.Read().Single();
        check(first.Memo == "123" && first.Last!.State == "REFUNDED" && first.Signature == null, "manual receipt saved");
        var legacy = JsonSerializer.SerializeToNode(new[] { first })!;
        legacy[0]!["Last"]!.AsObject().Remove("Deposited");
        File.WriteAllBytes(file, ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(legacy),
            "ZecClient/SwapHistory/1"u8.ToArray(), DataProtectionScope.CurrentUser));
        check(vault.Read().Single().Last is { Deposited: null, Paid: "0" }, "legacy receipt has no deposit amount");
        // Persisted receipts remain readable if NTP steps the local clock backward.
        var ahead = first with {
            Created = DateTimeOffset.UtcNow.AddMinutes(10),
            Last = first.Last! with { Updated = DateTimeOffset.UtcNow.AddMinutes(11) }
        };
        File.WriteAllBytes(file, ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(new[] { ahead }),
            "ZecClient/SwapHistory/1"u8.ToArray(), DataProtectionScope.CurrentUser));
        check(vault.Read().Single().Created == ahead.Created, "clock skew does not brick persisted receipts");
        try
        {
            vault.Change(ahead, false, CancellationToken.None);
            throw new InvalidOperationException("accepted future receipt on write");
        }
        catch (InvalidDataException) { }
        File.WriteAllBytes(file, stored);
        CloseTracking();
        check(pane.Report == null && pane.Deposit.Text == "" && pane.SavedRows.Children.Count == 0, "close clears lookup");
        ShowTracking(null);
        var reopened = tracker!;
        await reopened.Browse();
        check(reopened.SavedRows.Children.Count == 1 && reopened.AllowStatus.IsChecked != true, "browse offline");
        ((Button)reopened.SavedRows.Children[0]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        check(reopened.Report?.State == "REFUNDED" && reopened.Source.Text.Contains("offline") &&
            reopened.Deposited.Text == "1.2346 ZEC" && reopened.Paid.Text == "0 ZEC" &&
            reopened.DepositMemo.Text == "123" && reopened.AllowStatus.IsChecked != true, "reopen saved report");
        await ReadStatus(reopened);
        check(replay.Seen.Count == prior, "reopening does not contact the provider");

        var invalid = first with { Last = first.Last! with { Updated = first.Created.AddMinutes(-1) } };
        try
        {
            vault.Change(invalid, false, CancellationToken.None);
            throw new InvalidOperationException("accepted stale receipt");
        }
        catch (InvalidDataException) { }
        check(stored.SequenceEqual(File.ReadAllBytes(file)), "stale entry left receipt intact");
        var broken = stored.ToArray();
        broken[broken.Length / 2] ^= 1;
        File.WriteAllBytes(file, broken);
        try
        {
            vault.Change(first, false, CancellationToken.None);
            throw new InvalidOperationException("overwrote unreadable history");
        }
        catch (CryptographicException) { }
        check(broken.SequenceEqual(File.ReadAllBytes(file)), "unreadable record preserved");
        File.WriteAllBytes(file, stored);
        await reopened.Store(true);
        check(!File.Exists(file) && reopened.Deposit.Text == "" && reopened.Report == null, "forget last saved receipt");

        var pinned = first with {
            Memo = "", Signature = "ed25519:" + new string('B',88), Last = null
        };
        vault.Change(pinned, false, CancellationToken.None);
        try
        {
            vault.Change(first with { Memo = "" }, false, CancellationToken.None);
            throw new InvalidOperationException("downgraded saved quote");
        }
        catch (InvalidDataException) { }
        check(vault.Read().Single() == pinned, "signature retained without refund and payout addresses");
        vault.Change(pinned, true, CancellationToken.None);
        await Task.Run(() =>
        {
            for (int i = 0; i < 24; i++)
                vault.Change(first with { Memo = "receipt_" + i }, false, CancellationToken.None);
            var full = File.ReadAllBytes(file);
            try
            {
                vault.Change(first, false, CancellationToken.None);
                throw new InvalidOperationException("accepted a 25th receipt");
            }
            catch (LocalListFullException) { }
            check(File.ReadAllBytes(file).SequenceEqual(full), "history full retained every entry");
            var oldest = vault.Read().Last();
            vault.Change(oldest, false, CancellationToken.None);
            var updated = vault.Read();
            check(updated.Count == 24 && updated[0].Memo == "receipt_0", "update at capacity");
            File.Delete(file);
        });
        CloseTracking();
        check(replay.Seen.Count == prior, "local history makes no network request");
    }
}
