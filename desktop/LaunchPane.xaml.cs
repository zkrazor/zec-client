using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace ZecClient;

public partial class LaunchPane : UserControl
{
    public const double RowHeight = 64;
    readonly CurvePane parent;
    internal long LastCursor { get; private set; }

    internal LaunchPane(CurvePane pane)
    {
        parent = pane;
        InitializeComponent();
        Details(null);
    }

    void Fit(object sender, SizeChangedEventArgs e)
    {
        Rows.Width = e.NewSize.Width;
        Rows.Height = Math.Floor(e.NewSize.Height / RowHeight) * RowHeight;
        if (Rows.SelectedItem != null) Rows.ScrollIntoView(Rows.SelectedItem);
    }

    void SelectEntry(object sender, SelectionChangedEventArgs e) => Details(Rows.SelectedItem as LaunchEntry);
    async void LaunchesClick(object sender, RoutedEventArgs e) => await parent.Listings(false);
    async void RunesClick(object sender, RoutedEventArgs e) => await parent.Listings(true);
    void BackClick(object sender, RoutedEventArgs e) => parent.ReturnToCurves(null);
    void UseClick(object sender, RoutedEventArgs e)
    {
        if (Rows.SelectedItem is LaunchEntry { Mint.Length: > 0 } entry) parent.ReturnToCurves(entry.Mint);
    }

    internal void Show(Listings source)
    {
        var prior = Rows.SelectedItem as LaunchEntry;
        bool runes = source.Cursor.HasValue;
        if (runes) LastCursor = source.Cursor!.Value;
        Launches.SetResourceReference(StyleProperty, runes ? typeof(Button) : "Primary");
        Runes.SetResourceReference(StyleProperty, runes ? "Primary" : typeof(Button));
        Heading.Text = runes ? "Runes" : "Launches";
        Time.Text = FormattableString.Invariant($"{source.Entries.Length} listings   /   {source.At:HH:mm:ss} UTC") +
            (runes ? FormattableString.Invariant($"   /   Index {source.Cursor:N0}") : "");
        Rows.ItemsSource = source.Entries;
        Rows.SelectedItem = source.Entries.FirstOrDefault(x => runes ?
            x.Rune!.Tx == prior?.Rune?.Tx : prior?.Rune == null && x.Mint == prior?.Mint) ?? source.Entries.FirstOrDefault();
        Intro.Visibility = source.Entries.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Hint.Text = "No listings returned.";
        if (Rows.SelectedItem != null) Rows.ScrollIntoView(Rows.SelectedItem);
    }

    void Details(LaunchEntry? entry)
    {
        var rune = entry?.Rune;
        var mint = entry?.Mint ?? "";
        Proof.Visibility = rune == null ? Visibility.Collapsed : Visibility.Visible;
        Art.Visibility = rune == null ? Visibility.Visible : Visibility.Collapsed;
        Use.Visibility = Solana.Visibility = mint == "" ? Visibility.Collapsed : Visibility.Visible;
        Deploy.Text = rune?.Tx ?? "";
        Mint.Text = mint;
        if (entry == null)
        {
            Kind.Text = "Solana   /   Zcash";
            Title.Text = "Launches and runes";
            Subtitle.Text = "Compare token mints and Zcash inscriptions.";
            Notice.Text = "Listings come from ZecTerminal. No orders or payments.";
        }
        else if (rune != null)
        {
            Kind.Text = FormattableString.Invariant($"Rune   /   Block {rune.Height:N0}");
            Title.Text = entry.Symbol;
            Subtitle.Text = FormattableString.Invariant($"Limit   /   {rune.Limit:N0} per mint");
            Meter.Fraction = (double)rune.Minted / rune.Maximum;
            Percentage.Text = rune.Minted > 0 && Meter.Fraction < .0001 ? "< 0.01% minted" :
                rune.Minted < rune.Maximum && Meter.Fraction > .9999 ? "> 99.99% minted" :
                FormattableString.Invariant($"{Meter.Fraction:0.##%} minted");
            Units.Text = FormattableString.Invariant($"{rune.Minted:N0} of {rune.Maximum:N0}");
            Notice.Text = mint == "" ? "No matching Solana mint in this report." :
                "ZecTerminal reports this link. Verify the mint separately.";
        }
        else
        {
            Kind.Text = FormattableString.Invariant($"Listed   /   {entry.Listed:dd MMM yyyy   HH:mm} UTC");
            Title.Text = entry.Symbol;
            Subtitle.Text = entry.Label;
            Notice.Text = "Names can be copied. Use the mint to check for a ZEC curve.";
        }
    }
}

public partial class CurvePane
{
    internal LaunchPane? Directory => DirectorySlot.Content as LaunchPane;
    internal Task Listings(bool runes) => Directory == null ? Task.CompletedTask : owner.LoadListings(Directory, runes);

    void BrowseClick(object sender, RoutedEventArgs e)
    {
        owner.EndCurveWatch();
        DirectorySlot.Content = new LaunchPane(this);
        DirectorySlot.Visibility = Visibility.Visible;
        HeaderBar.Visibility = ContentGrid.Visibility = Visibility.Collapsed;
        owner.Status.Text = "Choose a list to contact ZecTerminal. Curve updates are off.";
    }

    internal void CloseDirectory()
    {
        DirectorySlot.Content = null;
        DirectorySlot.Visibility = Visibility.Collapsed;
        HeaderBar.Visibility = ContentGrid.Visibility = Visibility.Visible;
    }

    internal void ReturnToCurves(string? mint)
    {
        CloseDirectory();
        if (mint != null)
        {
            ResetList();
            LookupMint.Text = mint;
            owner.Status.Text = "Mint selected. Choose Check mint to look for a ZEC curve on Solana.";
        }
        else owner.Status.Text = "Back in Curves. Automatic updates are off.";
    }
}

public partial class Terminal
{
    internal Task LoadListings(LaunchPane pane, bool runes) =>
        Run("Reading ZecTerminal listings…", "Could not read listings. Any previous results are unchanged.", async token =>
        {
            var next = await data.ListingsFor(runes, token);
            token.ThrowIfCancellationRequested();
            if (curves?.Directory != pane) throw new OperationCanceledException();
            if (next.Cursor < pane.LastCursor) return "Older rune index. Kept the previous result.";
            pane.Show(next);
            return runes ? "ZecTerminal index. Transaction details have not been verified on Zcash." :
                "ZecTerminal includes community listings. Check the mint before using a pair.";
        });
}
