using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace ZecClient;

public partial class Terminal
{
    static object LaunchFixture() => new[] {
        new { symbol = "ECHO", name = "Earlier", mint = SampleCurve, at = 1735776000000L },
        new { symbol = "ECHO", name = "Later", mint = SampleMint, at = 1735862400000L }
    };

    static object RuneFixture(int cursor, bool conflicting = false)
    {
        string tx = new('a', 64);
        var list = new[] {
            new { tick = "ECHO", deploy = tx, height = 120, max = "1000", lim = "10", minted = "100" },
            new { tick = "OTHER", deploy = new string('b',64), height = 119, max = "90", lim = "30", minted = "0" }
        };
        var runes = new[] {
            new { status = "unpaid", tick = "ECHO", mint = SampleCurve, reveal = tx, height = 120, max = "1000", lim = "10" },
            new { status = "confirmed", tick = "ECHO", mint = SampleMint, reveal = tx, height = 120, max = "1000", lim = "10" },
            new { status = conflicting ? "confirmed" : "taken", tick = "ECHO", mint = SampleCurve, reveal = tx, height = 120, max = "1000", lim = "10" }
        };
        return new { indexed = new { cursor, list }, runes };
    }

    async Task TestListings(Replay replay, Action<bool,string> check)
    {
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var pane = curves!;
        int before = replay.Seen.Count;
        WatchCurves();
        Click(pane.Browse);
        var view = pane.Directory!;
        check(!watch.IsEnabled && view.Rows.Items.Count == 0 && replay.Seen.Count == before, "local launch directory");
        await pane.Listings(false);
        check(view.Rows.Items.Count == 2 && view.Mint.Text == SampleMint && view.Subtitle.Text == "Later" &&
            view.Deploy.Text == "" && replay.Seen.Count == before+1, "latest launch first");
        view.Rows.SelectedIndex = 1;
        await pane.Listings(false);
        check(view.Mint.Text == SampleCurve && view.Subtitle.Text == "Earlier", "select by mint despite repeated symbols");
        await pane.Listings(true);
        check(view.Mint.Text == SampleMint && view.Deploy.Text == new string('a',64) &&
            view.LastCursor == 125 && view.Kind.Text.Contains("120") && view.Percentage.Text == "10% minted", "match reported deployment");
        view.Rows.SelectedIndex = 1;
        check(view.Mint.Text == "" && view.Use.Visibility == Visibility.Collapsed, "unsupported rune stays separate");
        replay.IndexHeight = 124;
        await pane.Listings(true);
        check(view.LastCursor == 125 && Status.Text.Contains("Older"), "reject older index");
        view.Rows.SelectedIndex = 0;
        Click(view.Use);
        check(pane.Directory == null && pane.LookupMint.Text == SampleMint && pane.Book == null &&
            pane.Mint.Text == "" && replay.Seen.Count == before+4, "local handoff only");
        var valid = JsonSerializer.Serialize(RuneFixture(125));
        var start = valid.IndexOf("\"runes\"", StringComparison.Ordinal);
        foreach (var mismatch in new[] { ("\"ECHO\"", "\"OTHER\""), ("\"height\":120", "\"height\":119"),
            ("\"1000\"", "\"999\""), ("\"10\"", "\"9\""), (new string('a',64), new string('c',64)) })
        {
            var altered = valid[..start] + valid[start..].Replace(mismatch.Item1, mismatch.Item2);
            using var doc = JsonDocument.Parse(altered);
            check(PublicData.ReadRunes(doc.RootElement).Entries[0].Mint == "", "mismatched deployment");
        }
        var ambiguous = PublicData.ReadRunes(JsonSerializer.SerializeToElement(RuneFixture(126, true)));
        check(ambiguous.Entries[0].Mint == "", "ignore ambiguous mint association");
        var mintCollision = PublicData.ReadRunes(JsonSerializer.SerializeToElement(new {
            indexed = new {
                cursor = 126,
                list = new[] {
                    new { tick = "ECHO", deploy = new string('a', 64), height = 120, max = "1000", lim = "10", minted = "100" },
                    new { tick = "OTHER", deploy = new string('b', 64), height = 119, max = "90", lim = "30", minted = "0" }
                }
            },
            runes = new[] {
                new { status = "confirmed", tick = "ECHO", mint = SampleMint, reveal = new string('a', 64), height = 120, max = "1000", lim = "10" },
                new { status = "confirmed", tick = "OTHER", mint = SampleMint, reveal = new string('b', 64), height = 119, max = "90", lim = "30" }
            }
        }));
        check(mintCollision.Entries[0].Mint == "" && mintCollision.Entries[1].Mint == "",
            "unlink both runes on Solana mint collision");
        try
        {
            PublicData.ReadRunes(JsonSerializer.SerializeToElement(RuneFixture(118)));
            throw new InvalidOperationException("accepted future deployment");
        }
        catch (InvalidDataException) { }
        using (var doc = JsonDocument.Parse(valid.Replace("\"minted\":\"100\"", "\"minted\":\"1001\"")))
        {
            try
            {
                PublicData.ReadRunes(doc.RootElement);
                throw new InvalidOperationException("accepted excessive supply");
            }
            catch (InvalidDataException) { }
        }
        Click(pane.Browse);
        pane.Clear();
        check(pane.Directory == null && pane.LookupMint.Text == "" && pane.ContentGrid.Visibility == Visibility.Visible, "close listing on clear");
    }
}
