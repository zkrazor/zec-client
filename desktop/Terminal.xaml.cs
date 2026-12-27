using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace ZecClient;

public partial class Terminal : UserControl
{
    readonly PublicData data;
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    CancellationTokenSource? pending;
    Snapshot? tip;
    Market? market;
    int currentPort, asset;
    bool fromExternal, publicSource, closed;

    internal Terminal(HttpMessageHandler? test = null)
    {
        data = new PublicData(test);
        InitializeComponent();
        UpdatePair();
        watch.Tick += async (_, _) => await RefreshWatch();
        IsVisibleChanged += (_, _) => { if (!IsVisible) StopWatching(); };
    }

    internal void Close()
    {
        closed = true;
        AddressInput.Clear();
        portfolio?.Clear();
        ClearOrder();
        CloseTracking();
        StopWatching();
        StopGallery();
        pending?.Cancel();
        Partner.Clear();
        Cookie.Clear();
        data.Dispose();
    }

    internal void SwitchTo(int page)
    {
        var buttons = Navigation.Children.OfType<RadioButton>();
        if (page < 0 && !buttons.Any(b => b.IsChecked == true && (string)b.Tag == "6")) return;
        buttons.Single(b => (string)b.Tag == Math.Max(0, page).ToString(Inv)).IsChecked = true;
        if (page == 6 && book != null) ShowPortrait(Collectibles.SelectedItem as Collectible);
    }

    internal void LeaveTool()
    {
        AddressInput.Clear();
        portfolio?.Clear();
        curves?.Clear();
        StopWatching();
        pending?.Cancel();
        ResetPoolQuote();
        StopGallery();
        ClearOrder();
        CloseTracking();
        ClearCheckout();
        Partner.Clear();
        Cookie.Clear();
    }

    void SelectPage(object sender, RoutedEventArgs e)
    {
        if (Pages == null) return;
        StopWatching();
        pending?.Cancel();
        var selected = int.Parse((string)((RadioButton)sender).Tag, Inv);
        ToolTitle.Text = selected switch {
            0 => "Zcash network", 1 => "ZEC / USD", 2 => "Swap & bridge", 3 => "Address privacy",
            4 => "Payment request", 5 => "ZEC markets", 7 => "ZEC curves", 8 => "Portfolio", _ => "NFT market"
        };
        if (selected == 7 && curves == null) CurveSlot.Content = curves = new CurvePane(this);
        if (selected != 7) curves?.Clear();
        if (selected == 8)
        {
            if (portfolio == null) PortfolioSlot.Content = portfolio = new PortfolioPane(this);
            MaskNative((Window.GetWindow(this) as Suite)?.main);
        }
        else portfolio?.Clear();
        (Window.GetWindow(this) as Suite)?.ToolChanged(selected);
        if (selected != 5 && PoolInput != null) ResetPoolQuote();
        if (selected != 6 && Checkout != null) { StopGallery(); ClearCheckout(); }
        if (selected == 6 && book != null) ShowPortrait(Collectibles.SelectedItem as Collectible);
        if (selected != 2) { ClearOrder(); CloseTracking(); }
        if (selected != 0) Cookie?.Clear();
        if (selected != 3) AddressInput?.Clear();
        for (int i=0; i<Pages.Children.Count; i++)
            Pages.Children[i].Visibility = i == selected ? Visibility.Visible : Visibility.Collapsed;
        Scroll.ScrollToHome();
        Partner.Clear();
        Status.Text = selected is 3 or 4 ? "Local only. No network request." : "Ready to load.";
    }

    void CancelClick(object sender, RoutedEventArgs e) => pending?.Cancel();

    void PortChanged(object sender, TextChangedEventArgs e)
    {
        Cookie?.Clear();
        if (!publicSource && NodeWatch != null) { StopWatching(); NodeWatch.IsEnabled = false; }
        if (SearchButton!=null && !publicSource) SearchButton.IsEnabled=false;
    }

    async Task Run(string label, string rejected, Func<CancellationToken,Task<string>> action, int timeoutSeconds = 20)
    {
        if (pending!=null || closed) return;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        pending = stop;
        Pages.IsEnabled = false;
        CancelButton.Visibility = Visibility.Visible;
        Status.Text = label;
        try
        {
            string result = await action(stop.Token);
            if (!closed && !stop.IsCancellationRequested) Status.Text = result;
        }
        catch (OperationCanceledException) { Status.Text = "Request cancelled or timed out. No retry."; }
        catch (RouteUnavailableException) { Status.Text = "Tor unavailable. Updates paused. Retry to reconnect privately."; }
        catch (HttpRequestException e)
        {
            Status.Text = e.StatusCode switch
            {
                System.Net.HttpStatusCode.Unauthorized => "Authentication rejected. No retry or fallback.",
                System.Net.HttpStatusCode.TooManyRequests => "Provider rate limit reached. Try again later.",
                System.Net.HttpStatusCode.BadRequest => "Provider declined the request. Check the size and pair.",
                _ => "Source unavailable. Previous readings are historical. No fallback requested."
            };
        }
        catch (FormatException) { Status.Text = "Check the input. Use digits and a decimal point for amounts."; }
        catch (Exception) { Status.Text = rejected; }
        finally
        {
            Pages.IsEnabled = true;
            CancelButton.Visibility = Visibility.Collapsed;
            pending = null;
        }
    }

    async void NodeClick(object sender, RoutedEventArgs e) { StopWatching(); await ReadNode(false); }
    async void PublicClick(object sender, RoutedEventArgs e) { StopWatching(); await ReadNode(true); }
    Task ReadNode(bool remote) => Run(remote ? "Reading ZecBlock once…" : "Waiting for local RPC…",
        "Rejected the mainnet data or checkpoint. The last accepted reading is unchanged.", async token =>
    {
        NodeWatch.IsEnabled=false;
        int port=remote ? 0 : int.Parse(Port.Text, NumberStyles.None, Inv);
        var result=await data.ReadTip(remote, port, remote ? "" : Cookie.Password, tip, token);
        token.ThrowIfCancellationRequested();
        NodeWatch.IsEnabled = true;
        NodeWatch.ToolTip = "Update from " + result.Source + " every minute while Network is open.";
        currentPort=port;
        publicSource=remote;
        tip=result;
        HeightLabel.Text=result.Height.ToString("N0",Inv);
        Supply.Text=(result.Supply/100000000m).ToString("N2",Inv);
        Ratio.Fraction=(double)result.Shielded/result.Supply;
        Shielded.Text=(100m*result.Shielded/result.Supply).ToString("F2",Inv)+"%";
        Source.Text=$"{result.Source}    /    {result.At:HH:mm:ss} UTC    /    {result.Branch}";
        Bars.Children.Clear();
        foreach (var pool in result.Pools.OrderByDescending(p=>p.Value))
        {
            var row=new DockPanel { Height=26 };
            row.Children.Add(new TextBlock { Width=113, Text=Inv.TextInfo.ToTitleCase(pool.Key), FontSize=14 });
            var value=new TextBlock { FontFamily=new FontFamily("Consolas"), Width=126, TextAlignment=TextAlignment.Right,
                Text=(pool.Value/100000000m).ToString("N2",Inv), FontSize=14 };
            DockPanel.SetDock(value,Dock.Right);
            row.Children.Add(value);
            var bar=new Grid { Height=5,Background=(Brush)FindResource("Rule") };
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(pool.Value,GridUnitType.Star) });
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(result.Supply-pool.Value,GridUnitType.Star) });
            bar.Children.Add(new Rectangle { Fill=(Brush)FindResource(pool.Key=="transparent"?"Muted":"Gold") });
            row.Children.Add(bar);
            Bars.Children.Add(row);
        }
        if (watching == "node") return "Updated from " + result.Source + ". Block lookup preserved.";
        SearchHeight.Text=result.Height.ToString(Inv);
        SearchButton.Content=remote?"Ask ZecBlock":"Ask local";
        SearchButton.IsEnabled=true;
        BlockNote.Text="Tip hash from "+result.Source;
        BlockResult.Text=result.Hash;
        return "Snapshot loaded. Chain data is reported by the source, independent of your wallet.";
    });

    async void BlockClick(object sender, RoutedEventArgs e) => await ReadBlock();
    Task ReadBlock() => Run("Reading the selected block…","Invalid height or inconsistent block.",async token =>
    {
        var height=long.Parse(SearchHeight.Text,NumberStyles.None,Inv);
        if (tip==null || height>tip.Height) throw new InvalidDataException();
        var block=await data.Block(publicSource,currentPort,publicSource ? "" : Cookie.Password,height,token);
        token.ThrowIfCancellationRequested();
        if (block.Height==tip.Height && block.Hash!=tip.Hash) throw new InvalidDataException();
        BlockNote.Text=$"{tip.Source}    /    {block.Height:N0}    /    {block.Transactions} tx";
        BlockResult.Text=$"{block.Time:dd MMM yyyy   HH:mm:ss} UTC\n{block.Hash}\n\nParent\n{block.Previous}";
        return "Public block metadata retrieved.";
    });

    async void MarketsClick(object sender, RoutedEventArgs e) { StopWatching(); await ReadMarket(sender == MonthRange); }
    Task ReadMarket(bool daily) => Run("Connecting to Coinbase through Tor…","Price refresh paused. Check Tor or retry later.",async token =>
    {
        PriceWatch.IsEnabled=false;
        var m=await data.ReadMarket(daily,token);
        token.ThrowIfCancellationRequested();
        var change=(m.Price/m.Open-1)*100;
        var position = m.High > m.Low ? (double)((m.Price-m.Low)/(m.High-m.Low)) : 0;
        var first=m.Candles.Min(c=>c.Close);
        var span=m.Candles.Max(c=>c.Close)-first;
        var points=new PointCollection();
        for(int i=0;i<m.Candles.Length;i++)
            points.Add(new Point(960d*i/(m.Candles.Length-1),span==0?100:190-180*(double)((m.Candles[i].Close-first)/span)));
        market=m;
        PriceWatch.IsEnabled = true;
        dailyChart = daily;
        DayRange.Background = (Brush)FindResource(daily ? "Rule" : "Sun");
        DayRange.Foreground = (Brush)FindResource(daily ? "Text" : "Ink");
        MonthRange.Background = (Brush)FindResource(daily ? "Sun" : "Rule");
        MonthRange.Foreground = (Brush)FindResource(daily ? "Ink" : "Text");
        PriceMeasure.Bind(m.Candles.Select(c=>c.Close).ToArray());
        Last.Text=m.Price.ToString("N2",Inv);
        Delta.Text=change.ToString("+0.00;-0.00;0.00",Inv)+"%";
        Delta.Foreground=change<0 ? Brushes.Salmon : Brushes.LightGreen;
        High.Text=m.High.ToString("N2",Inv);
        PricePosition.Value = position;
        Low.Text=m.Low.ToString("N2",Inv);
        Volume.Text=m.Volume.ToString("N0",Inv)+" ZEC   /   24H VOLUME";
        Chart.Points=points;
        FillChart.Points=new PointCollection(points) { new Point(960,200), new Point(0,200) };
        ChartHint.Visibility=Visibility.Collapsed;
        ChartSpan.Text=$"{(daily?"DAILY":"HOURLY")}    /    {m.Candles[0].Time:MMM dd HH:mm} - {m.Candles[^1].Time:MMM dd HH:mm} UTC    /    AS OF {m.At:HH:mm:ss}";
        ShowValue();
        return "Coinbase via Tor. Drag to measure. Shift-click to mark a price. Right-click to clear.";
    }, timeoutSeconds: 90);

    void WatchChanged(object sender,TextChangedEventArgs e) => ShowValue();
    void ShowValue()
    {
        if (Valuation==null) return;
        Valuation.Text="· · ·";
        if (market==null || Holding.Text.Length==0) return;
        try
        {
            var zats=decimal.Parse(Asset.Native.Units(Holding.Text),Inv);
            Valuation.Text=(zats*market.Price/100000000m).ToString("N2",Inv);
        }
        catch (Exception) { Valuation.Text="Check amount"; }
    }

    void ChooseAsset(object sender,RoutedEventArgs e)
    {
        EstimatePanel.Visibility=Visibility.Collapsed;
        DirectoryPanel.Visibility=Visibility.Visible;
        PreviewQuote.IsEnabled = OrderMode.IsEnabled = false;
        AssetSearch.Clear();
        FilterAssets(sender,e);
        AssetList.SelectedItem=Asset.Others[asset];
        AssetList.ScrollIntoView(AssetList.SelectedItem);
        AssetSearch.Focus();
    }

    void FilterAssets(object sender,RoutedEventArgs e)
    {
        var terms=AssetSearch.Text.Split(' ',StringSplitOptions.RemoveEmptyEntries);
        var matches=Asset.Others.Where(a=>terms.All(q=>
            a.Name.Contains(q,StringComparison.OrdinalIgnoreCase) ||
            a.Id.Contains(q,StringComparison.OrdinalIgnoreCase))).ToArray();
        AssetList.ItemsSource=matches;
        AssetList.SelectedIndex=matches.Length==0?-1:0;
        AssetMatches.Text=matches.Length==0?"No matches":$"{matches.Length} assets   /   local list";
        if(matches.Length>0) AssetList.ScrollIntoView(matches[0]);
    }

    void DirectoryKey(object sender,KeyEventArgs e)
    {
        if(e.Key==Key.Escape) CloseDirectory(sender,e);
        else if(e.Key==Key.Enter && e.OriginalSource is not Button) PickAsset(sender,e);
        else if(e.Key==Key.Down && AssetSearch.IsKeyboardFocused) AssetList.Focus();
        else return;
        e.Handled=true;
    }

    void CloseDirectory(object sender,RoutedEventArgs e)
    {
        DirectoryPanel.Visibility=Visibility.Collapsed;
        EstimatePanel.Visibility=Visibility.Visible;
        PreviewQuote.IsEnabled=Asset.Others[asset].CanPreview;
        OrderMode.IsEnabled = true;
        AssetChoice.Focus();
    }

    void PickAsset(object sender,RoutedEventArgs e)
    {
        if(AssetList.SelectedItem is not Asset selected) return;
        asset=Array.IndexOf(Asset.Others,selected);
        CloseDirectory(sender,e);
        Partner.Clear();
        UpdatePair();
        Status.Text="Selected locally. Preview sends the pair and amount to NEAR 1Click.";
    }

    void Flip(object sender,RoutedEventArgs e)
    {
        fromExternal=!fromExternal;
        UpdatePair();
        Status.Text="Direction changed. Review the input asset and amount.";
    }

    void UpdatePair()
    {
        var other=Asset.Others[asset];
        var from=fromExternal?other:Asset.Native;
        var to=fromExternal?Asset.Native:other;
        OrderMode.Visibility = ExternalSwap.Supported(other) ? Visibility.Visible : Visibility.Collapsed;
        RouteMode.Text=other.IsBridge?"BRIDGE":"SWAP";
        AssetId.Text=other.Id;
        PreviewQuote.IsEnabled=other.CanPreview && DirectoryPanel.Visibility!=Visibility.Visible;
        PreviewQuote.Content=other.CanPreview?"Preview with NEAR  →":"Directory only";
        AssetChoice.Content=other.Name+"      ▾";
        FromLabel.Text="FROM   /   "+from.Name;
        ToLabel.Text="Receive   /   "+to.Name;
        Exposure.Text=!other.CanPreview?"No preview available for this network.":(fromExternal
            ? "Your deposit may be public. 1Click documents transparent Zcash payouts."
            : "The deposit amount and destination transfer may be public.")+
            (other.IsBridge?" Bridged ZEC depends on an external bridge.":"");
        ClearQuote();
    }

    void EditedRoute(object sender,RoutedEventArgs e) => ClearQuote();
    void ClearQuote()
    {
        if(QuoteTime==null) return;
        Output.Text=Minimum.Text="· · ·";
        QuoteTime.Text="Enter an amount and preview the rate.";
    }
    async void PreviewClick(object sender,RoutedEventArgs e)=>await GetQuote(DateTimeOffset.UtcNow);
    Task GetQuote(DateTimeOffset when)=>Run("Requesting an estimate from NEAR 1Click…",
        "Quote rejected. Signature, route or freshness check failed. No price shown.",async token=>
    {
        var jwt=Partner.Password;
        Partner.Clear();
        ClearQuote();
        var request=Route.Create(asset,fromExternal,Quantity.Text,when);
        var response=await data.Preview(request,jwt,token);
        var estimate=await request.Validate(response,when,token);
        token.ThrowIfCancellationRequested();
        Output.Text=estimate.Output;
        Minimum.Text=estimate.Minimum;
        QuoteTime.Text=$"Checked {estimate.Time:HH:mm:ss} UTC   /   Expires {request.Deadline:HH:mm:ss} UTC\n"+
            (jwt.Length>0?"Partner pricing requested.":"Public pricing. Provider fees apply.");
        return "Preview only. Refresh for a new price.";
    });

    void ChangeNetwork(object sender, RoutedEventArgs e)
    {
        if (Finding == null) return;
        AddressInput.Clear();
        ResetInspection();
        Status.Text = "Local only. No network request.";
    }

    void ClearAddress(object sender, RoutedEventArgs e)
    {
        AddressInput.Clear();
        AddressInput.Focus();
        Status.Text = "Address cleared.";
    }

    void CleanInspect(object sender, TextChangedEventArgs e)
    {
        if (Finding == null) return;
        ResetInspection();
        if (AddressInput.IsVisible && pending == null) Status.Text = "Local only. No network request.";
    }

    void ResetInspection()
    {
        bool zec = PrivacyZec.IsChecked == true;
        AddressCaption.Text = zec ? "Zcash payment address" :
            PrivacySol.IsChecked == true ? "Solana address" : "Ethereum address";
        NetworkCaption.Text = zec ? "Network" : "Address format";
        VisibilityCaption.Text = zec ? "Public receiver" : "On-chain activity";
        ExposureHeading.Text = zec ? "Receiving ZEC" : "What others can see";
        PublicReceiver.Text = Kind.Text = AddrNet.Text = "· · ·";
        PassToPortfolio.Visibility = Visibility.Collapsed;
        ReceiverList.Text = "";
        Finding.Text = zec ? "Paste a payment address to see how it can receive ZEC." :
            "Inspect the format without looking up a balance or transaction history.";
    }

    void InspectPortfolio(object sender, RoutedEventArgs e)
    {
        if (pending != null || PrivacySol.IsChecked != true || PassToPortfolio.Visibility != Visibility.Visible) return;
        string address = AddressInput.Text.Trim();
        SwitchTo(8);
        portfolio!.Address.Text = address;
        Status.Text = "Address ready. Load balances to share it with Solana RPC.";
    }

    async void InspectClick(object sender,RoutedEventArgs e)=>await Inspect();
    Task Inspect()=>Run("Inspecting locally…","Check the selected network and the full address.",async token=>
    {
        ResetInspection();
        string address = AddressInput.Text.Trim();
        if (PrivacyEth.IsChecked == true)
        {
            if (address.Length != 42 || !address.StartsWith("0x", StringComparison.Ordinal) ||
                address.AsSpan(2).ContainsAnyExcept("0123456789abcdefABCDEF")) throw new InvalidDataException();
            AddrNet.Text = "Ethereum";
            Kind.Text = "Account or contract";
            PublicReceiver.Text = "Public";
            ReceiverList.Text = "ETH AND TOKEN ACTIVITY";
            Finding.Text = "Anyone can look up balances and transfers. The same address can appear on other networks.";
            return "Format only. Checksum, network and ownership are unverified.";
        }
        if (PrivacySol.IsChecked == true)
        {
            await PublicData.CheckSolanaAddress(address, token);
            token.ThrowIfCancellationRequested();
            if (AddressInput.Text.Trim() != address || PrivacySol.IsChecked != true) return "Address changed.";
            bool known = PublicData.KnownSolanaAsset(address);
            AddrNet.Text = "Solana";
            Kind.Text = known ? "Mint or program" : "Account address";
            PublicReceiver.Text = "Public";
            ReceiverList.Text = "SOL AND TOKEN ACTIVITY";
            Finding.Text = known ? "This is a known mint or program. Its activity is public." :
                "Balances and transfers can be linked to this address. Opening Portfolio keeps it local until you load balances.";
            if (!known) PassToPortfolio.Visibility = Visibility.Visible;
            return "Format only. No account or ownership lookup.";
        }
        var info=await Inspector.Ask(new {op="inspect",address},token);
        token.ThrowIfCancellationRequested();
        if (AddressInput.Text.Trim() != address || PrivacyZec.IsChecked != true) return "Address changed.";
        AddrNet.Text=info.GetProperty("network").GetString()!.ToUpperInvariant();
        Kind.Text=info.GetProperty("kind").GetString();
        bool Has(string name)=>info.GetProperty(name).GetBoolean();
        PublicReceiver.Text=Has("transparent")?"Yes":"None detected";
        ReceiverList.Text=string.Join("   /   ",new[]{"transparent","orchard","sapling","unknown"}.Where(Has)).ToUpperInvariant();
        Finding.Text=Has("unknown")?"Unknown receivers are present. No privacy assurance can be made.":
            Has("transparent")?"A public output is possible. A transparent payment records the recipient and amount publicly.":
            "Shielded receivers only. Confirm the recipient before sending.";
        return "Address checked locally. Nothing sent to an explorer.";
    });

    internal void RequestPayment(string receiver)
    {
        InvoiceTo.Text = receiver;
        Due.Clear();
        Due.Focus();
        Status.Text = "Enter the amount you want to receive.";
    }

    internal void ClearWalletData()
    {
        portfolio?.Clear();
        curves?.Clear();
        StopWatching();
        pending?.Cancel();
        ResetPoolQuote();
        StopGallery();
        ClearCheckout();
        savedItems.Clear();
        CollectibleSearch.Clear();
        ClearOrder();
        PoolQuery.Clear();
        foreach (var field in new[] { Holding, Quantity, AddressInput, InvoiceTo, Due })
            field.Clear();
        Partner.Clear();
        Cookie.Clear();
        CloseTracking();
    }

    void ClearInvoice(object sender,TextChangedEventArgs e)
    {
        if(CopyRequest==null) return;
        UriBox.Clear();
        CopyRequest.IsEnabled=false;
        Qr.Source=null;
        DueLabel.Text="REQUEST AMOUNT";
        InvoiceTitle.Text="LOCAL REQUEST";
    }
    async void InvoiceClick(object sender,RoutedEventArgs e)=>await BuildInvoice();
    Task BuildInvoice()=>Run("Encoding request…","Use a shielded unified address with an Orchard receiver and a valid amount.",async token=>
    {
        var address=InvoiceTo.Text.Trim();
        var zats=ulong.Parse(Asset.Native.Units(Due.Text),Inv);
        var info=await Inspector.Ask(new {op="invoice",address,zats},token);
        token.ThrowIfCancellationRequested();
        var network=info.GetProperty("network").GetString() ?? throw new InvalidDataException();
        var unit=network switch
        {
            "mainnet" => "ZEC",
            "testnet" => "TAZ",
            "regtest" => "synthetic ZEC",
            _ => throw new InvalidDataException()
        };
        var rows=info.GetProperty("matrix").EnumerateArray().Select(r=>r.GetString()!).ToArray();
        int size=rows.Length+8;
        var pixels=Enumerable.Repeat((byte)255,size*size).ToArray();
        for(int y=0;y<rows.Length;y++)
            for(int x=0;x<rows.Length;x++)
                if(rows[y][x]=='1') pixels[(y+4)*size+4+x]=0;
        Qr.Source=BitmapSource.Create(size,size,96,96,PixelFormats.Gray8,null,pixels,size);
        UriBox.Text=info.GetProperty("uri").GetString()!;
        DueLabel.Text="REQUEST AMOUNT   /   "+unit;
        InvoiceTitle.Text=network.ToUpperInvariant()+"   /   "+Due.Text+" "+unit;
        CopyRequest.IsEnabled=true;
        return "Check the network and amount before sharing. This app cannot confirm receipt.";
    });

    void CopyInvoice(object sender,RoutedEventArgs e)
    {
        try { Clipboard.SetText(UriBox.Text); Status.Text="Payment link copied. Clipboard history may retain it."; }
        catch(Exception) {Status.Text="Clipboard unavailable.";}
    }
}
