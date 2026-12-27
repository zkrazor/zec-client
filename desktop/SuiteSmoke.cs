using System;
using System.Diagnostics.Tracing;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Controls;
using System.Windows.Automation.Peers;
using Microsoft.Win32;

namespace ZecClient;

// Count managed network operations in the desktop process without reading event payloads.
sealed class NetworkProbe : EventListener
{
    int attempts;
    internal int Attempts => Volatile.Read(ref attempts);

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name is "System.Net.Http" or "System.Net.Sockets" or "System.Net.NameResolution" or "System.Net.Security")
            EnableEvents(source, EventLevel.Informational);
    }

    protected override void OnEventWritten(EventWrittenEventArgs data)
    {
        if (data.EventName is "RequestStart" or "ConnectStart" or "ResolutionStart" or "HandshakeStart")
            Interlocked.Increment(ref attempts);
    }
}

public partial class Suite
{
    internal static async Task TestHomeStartup()
    {
        using var network = new NetworkProbe();
        var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var s = new Suite { ShowInTaskbar = false, ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -24000, Top = -24000 };
        try
        {
            s.ContentRendered += (_, _) => rendered.TrySetResult();
            s.Show();
            await rendered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (s.overview?.IsVisible != true || s.current != s.overview || !s.overview.LoadPrice.IsEnabled ||
                s.main != null || s.terminal != null || s.test != null || s.lab != null || s.checkout != null)
                throw new InvalidOperationException("Home did not start alone");
        }
        finally { s.Close(); }
        File.WriteAllText("desktop-pass.txt", network.Attempts.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    internal static void TestHomeAmounts(ChainWallet wallet)
    {
        var s = new Suite { ShowInTaskbar = false, ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -24000, Top = -24000 };
        try
        {
            s.main = wallet;
            s.overview!.Conceal();
            s.Show();
            s.WalletChanged();
            var home = s.overview!;
            var balance = new TextBlockAutomationPeer(home.Balance);
            var free = new TextBlockAutomationPeer(home.Free);
            void Hidden()
            {
                if (balance.GetName() != "Last balance hidden" || free.GetName() != "Available balance hidden")
                    throw new InvalidOperationException("Home balance not concealed");
            }
            void Toggle() => home.HideValues.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Hidden();
            if ((string)home.HideValues.Content != "Show balance") throw new InvalidOperationException("balance control");
            Toggle();
            if (string.IsNullOrEmpty(wallet.BalanceText) || balance.GetName() != "Last balance, " + wallet.BalanceText ||
                free.GetName() != "Available, " + wallet.AvailableText || home.Connection.Text != "Scanned")
                throw new InvalidOperationException("Home balance label");
            Toggle();
            Hidden();
            Toggle();
            if (home.Next.Visibility == Visibility.Visible)
            {
                void Step(Button arrow) => arrow.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Step(home.Next);
                Hidden();
                if ((string)home.HideValues.Content != "Show names") throw new InvalidOperationException("choose names");
                Toggle();
                Hidden();
                if ((string)home.HideValues.Content != "Hide details" ||
                    (string)((Button)home.Deck.Children[0]).ToolTip != "first")
                    throw new InvalidOperationException("show other wallet name");
                Step(home.Previous);
                Hidden();
                Toggle();
                Hidden();
                if ((string)home.HideValues.Content != "Show balance") throw new InvalidOperationException("balance still masked");
                Toggle();
            }
            home.Conceal();
            Hidden();
            if (home.Free.ToolTip != null || home.Balance.ToolTip != null)
                throw new InvalidOperationException("Home tooltips not cleared");
        }
        finally { s.main = null; s.Close(); }
    }

    static async Task TestHomePrice(Suite s, Action<bool, string> check)
    {
        var home = s.overview!;
        var at = new DateTimeOffset(2026, 1, 2, 5, 7, 0, TimeSpan.Zero);
        var candles = new Candle[24];
        for (int i = 0; i < candles.Length; i++) candles[i] = new Candle(at.AddHours(i - 23), 100 + i);
        var quote = new Market(123, 100, 123, 100, 1000, candles, at);
        Task<Market> Failed(CancellationToken _) => Task.FromException<Market>(new IOException());
        await home.RefreshPrice(Failed);
        check(home.PriceState.Text == "Unavailable" && home.LoadPrice.IsEnabled &&
            !home.DirectOption.IsVisible, "no direct offer on a data error");
        await home.RefreshPrice(_ => Task.FromException<Market>(new RouteUnavailableException()));
        check(home.DirectOption.IsVisible && !home.DirectReview.IsVisible, "Tor outage pauses");
        home.DirectOption.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        check(home.DirectReview.IsVisible && !home.LoadPrice.IsVisible, "separate direct connection review");
        s.Go("Terminal", 2);
        s.Go("Home");
        check(!home.DirectReview.IsVisible && !home.DirectOption.IsVisible && home.LoadPrice.IsVisible,
            "navigation discards direct option");
        await home.RefreshPrice(Failed, directOnce: true);
        check(!home.DirectOption.IsVisible && (string)home.LoadPrice.Content == "Retry via Tor",
            "direct failure returns to Tor");
        await home.RefreshPrice(_ => Task.FromResult(quote), directOnce: true);
        check(home.PriceNote.Text == "Direct once" && (string)home.LoadPrice.Content == "Refresh via Tor",
            "direct success returns to Tor");
        s.Go("Terminal", 2);
        s.Go("Home");
        check(home.PriceNote.Text == "Direct once" && !home.DirectReview.IsVisible &&
            !home.DirectOption.IsVisible && (string)home.LoadPrice.Content == "Refresh via Tor",
            "navigation retains price source without reusing direct permission");
        await home.RefreshPrice(_ => Task.FromResult(quote));
        check(home.PriceNote.Text == "Coinbase via Tor", "protected price");
        var bar = home.Bars.Children[0];
        var price = home.Price.Text;
        var timestamp = home.PriceState.Text;
        await home.RefreshPrice(Failed);
        check(home.PriceNote.Text == "Coinbase via Tor" && home.Price.Text == price && home.Bars.Children[0] == bar &&
            home.PriceState.Text == timestamp.Replace("Updated", "Paused") && home.LoadPrice.IsEnabled, "retain dated price");
        var delayed = new TaskCompletionSource<Market>();
        var cancelling = home.RefreshPrice(token => {
            token.Register(() => delayed.TrySetCanceled(token));
            return delayed.Task;
        });
        check(home.StopPrice.IsVisible, "price cancellation available");
        home.StopPrice.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await cancelling.WaitAsync(TimeSpan.FromSeconds(1));
        check(home.LoadPrice.IsEnabled && !home.StopPrice.IsVisible && home.Price.Text == price &&
            home.PriceNote.Text == "Coinbase via Tor", "price cancellation");
        var prior = new TaskCompletionSource<Market>();
        CancellationToken first = default;
        var pending = home.RefreshPrice(token => { first = token; return prior.Task; });
        int duplicates = 0;
        await home.RefreshPrice(token => { duplicates++; return Failed(token); });
        check(duplicates == 0 && !home.LoadPrice.IsEnabled, "one price refresh at a time");
        s.Go("Terminal", 2);
        check(first.IsCancellationRequested && home.LoadPrice.IsEnabled, "leaving Home cancels refresh");
        s.Go("Home");
        await home.RefreshPrice(_ => Task.FromResult(quote with { Price = 122 }));
        var latest = home.Price.Text;
        prior.SetResult(quote);
        await pending;
        check(latest != price && home.Price.Text == latest, "ignore late price");
        check(home.Bars.Children.Count == 72 && home.Bars.Children[0] == bar &&
            ((FrameworkElement)bar).ToolTip != null, "reuse chart bars");
    }

    internal static async Task Test()
    {
        static void Check(bool ok, string step)
        {
            if (!ok) throw new InvalidOperationException("Suite " + step);
        }
        var s = new Suite { ShowInTaskbar = false, ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -24000, Top = -24000 };
        try
        {
            s.Show();
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            Check(s.main == null && s.terminal == null && s.test == null && s.lab == null, "lazy startup");
            Wallet.Capture(s, "suite-home", 1236, 812);
            await TestHomePrice(s, Check);
            s.Go("Terminal", 2);
            var firstTool = s.terminal!;
            firstTool.Quantity.Text = "1";
            firstTool.OrderMode.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(firstTool.OrderSlot.Content != null && s.main == null && s.test == null, "tools without wallets");
            s.OnPowerChange(s, new PowerModeChangedEventArgs(PowerModes.Suspend));
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            Check(s.current == s.overview && firstTool.OrderSlot.Content == null && firstTool.Quantity.Text == "",
                "suspend clears external order without opening wallet");
            s.Go("Terminal", 0);
            firstTool.Cookie.Password = "rpc:secret";
            s.ObserveSuiteInput();
            s.CheckSuiteInactivity(s.suiteLastInput + 300000);
            Check(s.current == s.overview && firstTool.Cookie.Password.Length == 0,
                "suite idle lock clears terminal when wallets are locked");
            s.WalletAction("Create");
            var wallet = s.main!;
            Wallet.Capture(s, "suite-create", 1236, 812);
            Check(wallet.RepeatBox.IsVisible, "create");
            static void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Click(wallet.Remote);
            Check(wallet.FieldError.IsVisible, "missing name");
            wallet.Profile.Text = "demo";
            Check(wallet.CardName.Text == "demo", "wallet preview name");
            Click(wallet.Remote);
            Check(wallet.SecretError.IsVisible && !wallet.FieldError.IsVisible, "missing passphrase");
            Click(wallet.SwitchSource);
            Check(wallet.Local.IsVisible && !wallet.Remote.IsVisible, "explicit local source");
            Wallet.Capture(s, "suite-local", 1236, 812);
            s.Width = 920;
            s.Height = 635;
            s.UpdateLayout();
            Wallet.Capture(s,"suite-local-compact",920,635);
            Check(wallet.ActualWidth is > 760 and < 940 && wallet.Local.IsVisible &&
                wallet.Local.TranslatePoint(new Point(wallet.Local.ActualWidth, wallet.Local.ActualHeight), wallet).Y <= wallet.ActualHeight,
                "compact wallet setup");
            Check(s.WorkArea.LayoutTransform.Value.M11 * wallet.LayoutTransform.Value.M11 >= .9, "compact wallet scale");
            s.Width = 1236;
            s.Height = 812;
            s.UpdateLayout();
            s.WalletAction("Restore");
            s.UpdateLayout();
            Wallet.Capture(s, "suite-restore", 1236, 812);
            Check(wallet.CardName.Text != "demo", "clear previous wallet preview");
            Check(wallet.RestoreBackup.IsVisible && !wallet.RepeatBox.IsVisible && wallet.GuideArt.Model == "Restore", "restore");
            s.WalletAction("Open");
            s.UpdateLayout();
            Check(wallet.OpenWallet.IsVisible && wallet.GuideArt.Model == "Shield", "open");
            Wallet.Capture(s, "suite-open", 1236, 812);
            Click(wallet.SavedButton);
            Check(wallet.Notice.Text.Contains("No saved wallets"), "empty picker");
            var profileRoot = Environment.GetEnvironmentVariable("ZEC_MAINNET_HOME")!;
            foreach (var name in new[] { "one", "two", "three" })
            {
                var path = Directory.CreateDirectory(Path.Combine(profileRoot, "profile-" + name));
                File.WriteAllBytes(Path.Combine(path.FullName, "recovery.age"), []);
            }
            Click(wallet.SavedButton);
            Check(wallet.SavedNames.Items.Count == 3, "saved wallet picker");
            wallet.SavedNames.SelectedIndex = 1;
            Check(wallet.Profile.Text == "three" && wallet.SavedNames.Items.Count == 0, "select and hide names");
            s.Go("Home");
            var dashboard = s.overview!;
            Check(dashboard.Count.Text == "3 local" && dashboard.Deck.Children.Count == 5, "wallet cards");
            dashboard.Search.Text = "two";
            Click((Button)dashboard.Deck.Children[0]);
            Check(s.current == wallet && wallet.Profile.Text == "two" && dashboard.Search.Text == "", "wallet search");
            s.Width = 920;
            s.Height = 635;
            s.UpdateLayout();
            Wallet.Capture(s, "suite-compact", 920, 635);
            s.Width = 1236;
            s.Height = 812;
            s.UpdateLayout();
            s.Go("Testnet");
            s.UpdateLayout();
            Wallet.Capture(s, "suite-testnet", 1236, 812);
            Check(s.test != null && s.test != s.main, "isolated wallets");
            void CheckToolLayout()
            {
                s.UpdateLayout();
                var tool = s.terminal!;
                var title = tool.ToolTitle.TranslatePoint(new Point(tool.ToolTitle.ActualWidth, 0), tool.Navigation);
                Check(title.X < 0 && tool.ToolTitle.ActualHeight > 0, "heading overlaps tabs");
                Check(tool.Scroll.ScrollableHeight <= 1, tool.ToolTitle.Text + " exceeds the window");
            }
            string[] headings = ["Zcash network", "ZEC / USD", "Swap & bridge", "Address privacy", "Payment request", "ZEC markets"];
            for (int tab = 0; tab < headings.Length; tab++)
            {
                s.Go("Terminal",tab);
                CheckToolLayout();
                Check(s.terminal!.ToolTitle.Text == headings[tab], "terminal heading");
                Wallet.Capture(s, "suite-tool-" + tab, 1236, 812);
            }
            s.Go("Terminal", 7);
            CheckToolLayout();
            Check(s.terminal!.CurveSlot.Content is CurvePane && s.terminal.ToolTitle.Text == "ZEC curves", "curve view");
            Wallet.Capture(s, "suite-curves", 1236, 812);
            s.Go("Terminal",8);
            CheckToolLayout();
            Check(s.terminal.PortfolioSlot.Content is PortfolioPane && s.terminal.ToolTitle.Text == "Portfolio", "portfolio");
            Wallet.Capture(s,"suite-portfolio",1236,812);
            var portfolio = (PortfolioPane)s.terminal.PortfolioSlot.Content;
            var assets = new Holding[20];
            for (int i = 0; i < assets.Length; i++)
                assets[i] = new Holding("SampleToken" + i, "", 2, 123, 0, 1);
            portfolio.Show(new Portfolio(assets, [1, 2, 3], DateTime.UtcNow, true));
            CheckToolLayout();
            Check(portfolio.Rows.ActualHeight >= 6 * PortfolioPane.RowHeight &&
                portfolio.Rows.ItemContainerGenerator.ContainerFromIndex(5) is ListBoxItem { IsVisible: true },
                "portfolio fits complete rows");
            portfolio.Clear();
            wallet.TestPortfolioMask(s, portfolio);
            s.Go("Terminal", 5);
            var pools = s.terminal!.PoolList;
            var rows = new Pool[20];
            for (int i = 0; i < rows.Length; i++)
                rows[i] = new Pool(i.ToString(), "", "", "Pair " + i, i, 1, null);
            pools.ItemsSource = rows;
            pools.SelectedIndex = rows.Length - 1;
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            CheckToolLayout();
            Check(pools.ItemContainerGenerator.ContainerFromIndex(rows.Length - 1) is ListBoxItem row &&
                row.TranslatePoint(new Point(0, row.ActualHeight), pools).Y <= pools.ActualHeight + 1, "selected pool clipped");
            pools.ItemsSource = null;
            s.Go("Terminal",2);
            s.Go("Terminal",4);
            var tools = s.terminal!;
            tools.RequestPayment("sample");
            Check(tools.InvoiceTo.Text == "sample" && tools.Due.Text.Length == 0, "wallet to payment request");
            tools.Holding.Text = "2";
            tools.Due.Text = "1";
            var market = (RadioButton)s.RailItems.Children[3];
            market.IsChecked = true;
            Check(tools.ToolTitle.Text == "NFT market" && s.LocationName == "NFTs", "market selection");
            ((RadioButton)s.RailItems.Children[0]).IsChecked = true;
            Check(s.current == s.overview && !market.IsChecked.GetValueOrDefault(), "home selection");
            market.IsChecked = true;
            Check(s.current == tools && s.LocationName == "NFTs", "return to gallery");
            Wallet.Capture(s, "suite-nfts", 1236, 812);
            s.Width = 920;
            s.Height = 635;
            CheckToolLayout();
            Wallet.Capture(s, "suite-nfts-compact", 920, 635);
            s.Go("Terminal", 7);
            CheckToolLayout();
            for (int tab = 0; tab < headings.Length; tab++)
            {
                s.Go("Terminal", tab);
                CheckToolLayout();
            }
            s.Go("Terminal",8);
            CheckToolLayout();
            s.Go("NFTs");
            s.Width = 1236;
            s.Height = 812;
            s.UpdateLayout();
            s.BeginCheckout(new Collectible(42,null,"","",17,2000000,null,null,false,false));
            var order = s.checkout!;
            Check(await order.Ready.Task.WaitAsync(TimeSpan.FromSeconds(7)), "checkout startup");
            s.WalletAction("Activity");
            Check(s.current == wallet && s.checkout == order, "return to receiving wallet");
            s.Go("Checkout");
            {
                var address = Asset.Native.Example;
                var invoice = new InvoiceTerms(42,17,2000000,address,DateTimeOffset.UtcNow.AddMinutes(20));
                async Task<bool> Offer(InvoiceTerms terms)
                {
                    try { return await s.AcceptInvoice(JsonSerializer.SerializeToUtf8Bytes(terms), order); }
                    catch (InvalidDataException) { return false; }
                }
                Check(!await Offer(invoice with { Amount = 1 }), "changed amount");
                Check(!await Offer(invoice with { Expires = DateTimeOffset.UtcNow }), "expired");
                Check(!await Offer(invoice with { Address = address + "x" }), "invalid receiver");
                Check(await Offer(invoice) && s.current == wallet, "invoice review");
                Check(!await Offer(invoice), "duplicate");
                s.Go("Checkout");
                Check(!await Offer(invoice) && !wallet.CanTakeInvoice, "keep original invoice on return");
                wallet.WithdrawInvoice(order);
                Check(wallet.CanTakeInvoice && wallet.CancelInvoice.Visibility == Visibility.Collapsed,
                    "withdraw inactive order");
                Check(await Offer(invoice), "accept a fresh handoff after refusal");
                s.Go("Checkout");
                s.EndCheckout();
                Check(s.current == tools && s.checkout == null && wallet.CanTakeInvoice &&
                    wallet.CancelInvoice.Visibility == Visibility.Collapsed && !await Offer(invoice),
                    "closing checkout removes unsigned invoice and rejects late replies");
                // Keep a waiting checkout for the session lock test without launching a second process.
                s.checkout = new CheckoutPane(s, new Collectible(42,null,"","",17,2000000,null,null,false,false));
                s.BackToOrder.Visibility = Visibility.Visible;
            }
            Check(Application.Current.Windows.Count == 1, "one window");
            s.OnSessionSwitch(s, new SessionSwitchEventArgs(SessionSwitchReason.SessionLock));
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            Check(s.current == s.overview && s.checkout == null && s.BackToOrder.Visibility == Visibility.Collapsed && !wallet.Unlocked, "lock all");
            Check(tools.InvoiceTo.Text == "" && tools.Due.Text == "" && tools.Holding.Text == "" &&
                !tools.InvoiceTo.CanUndo && !tools.Holding.CanUndo, "clear terminal on lock");
            File.WriteAllText("desktop-pass.txt","verified");
        }
        finally { s.Close(); }
    }
}
