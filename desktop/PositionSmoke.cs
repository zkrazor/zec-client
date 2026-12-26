using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace ZecClient;

public partial class Terminal
{
    static void TestChanges(PortfolioPane pane, Portfolio start, Action<bool,string> check)
    {
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var entries = start.Items;
        var token = entries[3];
        var next = new Portfolio([
            entries[0] with { Frozen = 0 },
            entries[1] with { Units = entries[1].Units - 1 },
            entries[2] with { Units = entries[2].Units + 1000001 },
            token with { Mint = PublicData.SolMint, Scale = 9, Program = StandardProgram, Units = 1 }
        ], [101, 101, 102], start.At.AddMinutes(1), true);
        var movements = PositionChange.Between(start, next);
        check(movements.Count == 5 && movements[0].Details == "Balance unchanged\nFrozen amount   −0.01" &&
            movements[1].Summary == "−0.000000001" && movements[2].Summary == "+1.000001" &&
            movements[3].Summary == "+0.000000001" && movements[4].Summary == "−12" &&
            movements[4].Current.Mint == token.Mint && movements[4].Current.Accounts == 0, "exact changes and empty positions");
        var max = new PositionChange(token with { Units = ulong.MaxValue, Scale = 0 }, 0, 0);
        check(max.Summary == "+18446744073709551615" &&
            new PositionChange(token with { Units = 0, Scale = 0 }, ulong.MaxValue, 0).Summary == "−18446744073709551615",
            "full-width position changes");

        Click(pane.Compare);
        check(pane.Rows.Items.Count == 0 && !pane.Restart.IsEnabled, "starting snapshot");
        pane.Show(next);
        check(pane.Rows.Items.Count == 5 && pane.Restart.IsEnabled && pane.Note.Text == movements[0].Details,
            "refresh while changes are visible");
        pane.Rows.SelectedIndex = 2;
        check(pane.Id.Text == PublicData.UsdcMint && pane.Amount.Text == "11.123001" && pane.Note.Text.Contains("+1.000001"),
            "change separate from current balance");
        Click(pane.Compare);
        check(pane.SelectedHolding?.Mint == PublicData.UsdcMint && pane.Rows.Items.Count == 4, "selection follows mint");
        Click(pane.Compare);
        var invalid = next.Items.ToArray();
        invalid[0] = invalid[0] with { Scale = invalid[0].Scale + 1 };
        try
        {
            pane.Show(next with { Items = invalid });
            throw new InvalidOperationException("compared incompatible units");
        }
        catch (InvalidDataException) { }
        check(ReferenceEquals(pane.Snapshot, next) && pane.Rows.Items.Count == 5, "ignore failed refresh");
        Click(pane.Restart);
        check(pane.Rows.Items.Count == 0 && pane.Note.Text == "" && !pane.Restart.IsEnabled,
            "reset clears previous changes");
        pane.Show(start with { At = next.At.AddMinutes(1), Slots = [103,103,103] });
        check(pane.Rows.Items.Count == 5 && pane.Rows.Items.Cast<PositionChange>()
            .Single(change => change.Current.Mint == token.Mint).Summary == "+12", "new comparison point");
        pane.Clear();
        pane.Address.Text = SampleMint;
        pane.Show(start);
        Click(pane.Compare);
        check(pane.Rows.Items.Count == 0 && !pane.Restart.IsEnabled, "forget changes on clear");
        Click(pane.Compare);
    }
}
