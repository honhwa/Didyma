using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace Didyma.Installer;

/// <summary>
/// The welcome screen's live demo: a query types itself into a small editor and Didyma completes
/// it, in three looping scenes (initials, a whole join, Tab on *). With reduced motion it shows one
/// still frame instead: the first scene with its list open.
/// </summary>
public partial class QueryDemo : UserControl
{
    private const double Left = 44, Top = 14, LineHeight = 20;
    private const int VisibleLines = 10;

    private static readonly Brush KeywordBrush = Solid(0x9C8DFF), NameBrush = Solid(0xF4F1FF), GoldBrush = Solid(0xFFC23D),
        MarkBrush = Solid(0x8E88C0), DimBrush = Solid(0x3A3285), SelectionBrush = Solid(0x8C7BFF, 0x40);

    private static readonly HashSet<string> Keywords = new() { "SELECT", "FROM", "JOIN", "AS", "ON" };
    private static readonly HashSet<string> Aliases = new() { "SOH", "C" };

    // Sample names from Microsoft's public AdventureWorks schema. Each list is what Didyma shows
    // after "FROM ", "s", "so" and "soh"; [x] marks the letters the typed text matched.
    private static readonly string[][] Tables =
    {
        new[] { "Address|Person", "AddressType|Person", "AWBuildVersion|dbo", "BillOfMaterials|Production", "BusinessEntity|Person" },
        new[] { "[S]hift|HumanResources", "[S]tore|Sales", "[S]hipMethod|Purchasing", "[S]alesPerson|Sales", "[S]alesReason|Sales" },
        new[] { "[S]pecial[O]ffer|Sales", "[S]ales[O]rderDetail|Sales", "[S]ales[O]rderHeader|Sales", "[S]pecial[O]fferProduct|Sales", "[S]ales[O]rderHeaderSalesReason|Sales" },
        new[] { "[S]ales[O]rder[H]eader|Sales", "[S]ales[O]rder[H]eaderSalesReason|Sales", "Tran[s]acti[o]n[H]istory|Production", "[S]alesTerrit[o]ry[H]istory|Sales", "[S]alesPers[o]nQuota[H]istory|Sales" },
    };

    private static readonly string[] Joins =
    {
        "Customer AS C ON C.CustomerID = SOH.CustomerID|foreign key",
        "SalesOrderDetail AS SOD ON SOD.SalesOrderID = SOH.SalesOrderID|foreign key",
        "SalesPerson AS SP ON SP.BusinessEntityID = SOH.SalesPersonID|foreign key",
        "SalesTerritory AS ST ON ST.TerritoryID = SOH.TerritoryID|foreign key",
    };

    private static readonly string[] Columns =
        "SalesOrderID RevisionNumber OrderDate DueDate ShipDate Status OnlineOrderFlag SalesOrderNumber PurchaseOrderNumber AccountNumber CustomerID SalesPersonID TerritoryID BillToAddressID ShipToAddressID ShipMethodID CreditCardID CreditCardApprovalCode CurrencyRateID SubTotal TaxAmt Freight TotalDue Comment rowguid ModifiedDate"
            .Split(' ').Select(c => "SOH." + c)
            .Concat("CustomerID PersonID StoreID TerritoryID AccountNumber rowguid ModifiedDate".Split(' ').Select(c => "C." + c))
            .ToArray();

    private static readonly Geometry TableIcon = Frozen(Geometry.Parse("M0.5,0.5 H11.5 V9.5 H0.5 Z M0.5,3.5 H11.5 M4.5,3.5 V9.5"));
    private static readonly Geometry JoinIcon = Frozen(new GeometryGroup { Children = { new EllipseGeometry(new Point(4.5, 5), 4, 4), new EllipseGeometry(new Point(9.5, 5), 4, 4) } });

    // On for 530 ms, off for 530 ms, as editors blink.
    private static readonly DoubleAnimationUsingKeyFrames Blink = Frozen(new DoubleAnimationUsingKeyFrames
    {
        KeyFrames =
        {
            new DiscreteDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.Zero)),
            new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(530))),
            new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1060))),
        },
        RepeatBehavior = RepeatBehavior.Forever,
    });

    private readonly List<string> _lines = new();
    private int _line, _col;
    private double _charWidth = 8;
    private CancellationTokenSource? _run;

    public QueryDemo()
    {
        InitializeComponent();
        AutomationProperties.SetName(this, Strings.DemoName);
        HintText.Inlines.Add(new Run("Tab ⇥") { FontWeight = FontWeights.Bold, Foreground = GoldBrush });
        HintText.Inlines.Add(new Run("  " + string.Format(Strings.DemoTabHint, Columns.Length)));
        foreach (var _ in Strings.DemoCaptions)
        {
            Dots.Children.Add(new Border { Height = 6, Width = 6, CornerRadius = new CornerRadius(3), Margin = new Thickness(5, 0, 0, 0) });
        }
    }

    /// <summary>Raised when Didyma's list opens, so the artwork's eye can light up with it.</summary>
    public event EventHandler? ListOpened;

    private bool Playing => _run is not null;

    public void Play()
    {
        if (!SystemParameters.ClientAreaAnimation)
        {
            ShowStill();
            return;
        }

        Stop();
        _run = new CancellationTokenSource();
        _ = LoopAsync(_run.Token);
    }

    public void Stop()
    {
        _run?.Cancel();
        _run = null;
        Caret.BeginAnimation(OpacityProperty, null);
    }

    /// <summary>The first scene with its list open: the reduced-motion frame, and the README screenshot.</summary>
    public void ShowStill()
    {
        Stop();
        Reset("SELECT *", "FROM soh");
        Scene(0);
        OpenList(5, Tables[3], join: false);
    }

    private async Task LoopAsync(CancellationToken token)
    {
        var scenes = new Func<CancellationToken, Task>[] { InitialsAsync, JoinAsync, ColumnsAsync };
        try
        {
            while (true)
            {
                Reset("SELECT *", "");
                Page.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(300)));
                for (var i = 0; i < scenes.Length; i++)
                {
                    Scene(i);
                    await scenes[i](token);
                    token.ThrowIfCancellationRequested();
                }

                Page.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(350)));
                await Pause(450, token);
            }
        }
        catch (OperationCanceledException)
        {
            // Stop() ends the loop.
        }
    }

    /// <summary>
    /// A delay that also ends the loop when Stop() came after the delay had elapsed but before
    /// its continuation ran; otherwise a stopped loop would take one more step.
    /// </summary>
    private static async Task Pause(int ms, CancellationToken token)
    {
        await Task.Delay(ms, token);
        token.ThrowIfCancellationRequested();
    }

    /// <summary>FROM soh: the list follows each letter, Enter writes the table with its alias.</summary>
    private async Task InitialsAsync(CancellationToken token)
    {
        await Pause(500, token);
        await TypeAsync("FROM ", token);
        OpenList(5, Tables[0], join: false);
        for (var i = 1; i < Tables.Length; i++)
        {
            await Pause(i == 1 ? 650 : 320, token);
            Key("soh"[i - 1]);
            OpenList(5, Tables[i], join: false);
        }

        await Pause(1500, token);
        Commit(5, "Sales.SalesOrderHeader AS SOH");
        await Pause(1700, token);
    }

    /// <summary>JOIN and a space: whole joins with their ON clause; Enter writes the first.</summary>
    private async Task JoinAsync(CancellationToken token)
    {
        await TypeAsync("\nJOIN ", token);
        OpenList(5, Joins, join: true);
        await Pause(2100, token);
        Commit(5, "Sales.Customer AS C ON C.CustomerID = SOH.CustomerID");
        await Pause(1800, token);
    }

    /// <summary>Back on the *: the Tab hint, then Tab writes the columns of both tables.</summary>
    private async Task ColumnsAsync(CancellationToken token)
    {
        await Pause(400, token);
        _line = 0;
        _col = 8;
        Render();
        await Pause(450, token);

        // Beside the caret rather than under it, where it would hide the FROM line.
        Canvas.SetLeft(Hint, Left + (_col + 1) * _charWidth);
        Canvas.SetTop(Hint, Top - 1);
        Hint.Visibility = Visibility.Visible;
        Hint.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
        await Pause(1700, token);

        Hint.Visibility = Visibility.Collapsed;
        _lines[0] = "SELECT " + Columns[0] + ",";
        _col = _lines[0].Length;
        Render();
        for (var i = 1; i < Columns.Length; i++)
        {
            // All at once in SSMS; a quick cascade here so the eye can follow it.
            await Pause(40, token);
            _lines.Insert(i, new string(' ', 7) + Columns[i] + (i < Columns.Length - 1 ? "," : ""));
            _line = i;
            _col = _lines[i].Length;
            Render();
            Animate(Scroll, TranslateTransform.YProperty, -Math.Max(0, _lines.Count - VisibleLines) * LineHeight, 120);
        }

        await Pause(2800, token);
    }

    private async Task TypeAsync(string text, CancellationToken token)
    {
        foreach (var c in text)
        {
            // An uneven rhythm reads as a person typing.
            await Pause(c == ' ' ? 150 : 70 + c * 7 % 45, token);
            Key(c);
        }
    }

    private void Key(char c)
    {
        if (c == '\n')
        {
            _lines.Insert(++_line, "");
            _col = 0;
        }
        else
        {
            _lines[_line] = _lines[_line].Insert(_col++, c.ToString());
        }

        Render();
    }

    /// <summary>Didyma commits the list's first item: it replaces what was typed from <paramref name="column"/>.</summary>
    private void Commit(int column, string text)
    {
        List.Visibility = Visibility.Collapsed;
        _lines[_line] = _lines[_line].Substring(0, column) + text + _lines[_line].Substring(_col);
        _col = column + text.Length;
        Render();

        // A gold wash over what Didyma wrote, fading out.
        Canvas.SetLeft(Flash, Left + column * _charWidth - 2);
        Canvas.SetTop(Flash, Top + _line * LineHeight);
        Flash.Width = text.Length * _charWidth + 4;
        Flash.Height = LineHeight;
        Flash.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(1100)) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn } });
    }

    private void Reset(params string[] lines)
    {
        foreach (var element in new UIElement[] { Page, Flash, List, Hint })
        {
            element.BeginAnimation(OpacityProperty, null);
        }

        Scroll.BeginAnimation(TranslateTransform.YProperty, null);
        ListSlide.BeginAnimation(TranslateTransform.YProperty, null);
        List.Visibility = Hint.Visibility = Visibility.Collapsed;
        _lines.Clear();
        _lines.AddRange(lines);
        _line = lines.Length - 1;
        _col = lines[_line].Length;
        Render();
    }

    private void Render()
    {
        Code.Inlines.Clear();
        for (var i = 0; i < _lines.Count; i++)
        {
            if (i > 0) Code.Inlines.Add(new LineBreak());
            foreach (Match token in Regex.Matches(_lines[i], @"\w+|\W"))
            {
                Code.Inlines.Add(new Run(token.Value) { Foreground = Paint(token.Value) });
            }
        }

        Gutter.Text = string.Join("\n", Enumerable.Range(1, _lines.Count));
        _charWidth = CharWidth();
        Canvas.SetLeft(Caret, Left + _col * _charWidth - 1);
        Canvas.SetTop(Caret, Top + _line * LineHeight + 2);
        if (Playing) Caret.BeginAnimation(OpacityProperty, Blink); // solid while typing, blinking when idle
    }

    private static Brush Paint(string token) =>
        Keywords.Contains(token) ? KeywordBrush :
        Aliases.Contains(token) ? GoldBrush :
        char.IsLetter(token[0]) ? NameBrush : MarkBrush;

    /// <summary>The editor font is monospaced, so a column is this wide (rounded the way the text is drawn).</summary>
    private double CharWidth()
    {
        var text = new FormattedText(new string('0', 10), CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(Code.FontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), Code.FontSize, Brushes.White, null,
            TextOptions.GetTextFormattingMode(Code), VisualTreeHelper.GetDpi(Code).PixelsPerDip);
        return text.WidthIncludingTrailingWhitespace / 10;
    }

    /// <summary>Shows Didyma's list under the word that starts at <paramref name="column"/>, its first row selected.</summary>
    private void OpenList(int column, IEnumerable<string> rows, bool join)
    {
        Rows.Children.Clear();
        foreach (var row in rows)
        {
            Rows.Children.Add(Row(row, Rows.Children.Count == 0, join));
        }

        // Rows start after the icon column and the selection bar, so the names line up with the typed word.
        List.Width = join ? 440 : 300;
        Canvas.SetLeft(List, Left + column * _charWidth - 28);
        Canvas.SetTop(List, Top + (_line + 1) * LineHeight + 3);
        if (List.Visibility == Visibility.Visible) return;

        List.Visibility = Visibility.Visible;
        if (Playing)
        {
            List.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140)));
            ListSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-4, 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }

        ListOpened?.Invoke(this, EventArgs.Empty);
    }

    private static UIElement Row(string spec, bool selected, bool join)
    {
        var parts = spec.Split('|');
        var name = new TextBlock { FontSize = 12, Foreground = NameBrush, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var pieces = parts[0].Split('[', ']');
        for (var i = 0; i < pieces.Length; i++)
        {
            name.Inlines.Add(i % 2 == 0 ? new Run(pieces[i]) : new Run(pieces[i]) { FontWeight = FontWeights.Bold, Foreground = GoldBrush });
        }

        var icon = new Path { Data = join ? JoinIcon : TableIcon, Stroke = join ? GoldBrush : KeywordBrush, StrokeThickness = 1, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var detail = new TextBlock { Text = parts[1], FontSize = 11, Foreground = MarkBrush, Margin = new Thickness(10, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        var grid = new Grid { Height = 20 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(name, 1);
        Grid.SetColumn(detail, 2);
        grid.Children.Add(icon);
        grid.Children.Add(name);
        grid.Children.Add(detail);
        return new Border
        {
            Child = grid,
            BorderThickness = new Thickness(3, 0, 0, 0),
            BorderBrush = selected ? KeywordBrush : Brushes.Transparent,
            Background = selected ? SelectionBrush : null,
        };
    }

    /// <summary>The caption and the scene marker: done and current scenes gold, the current one long.</summary>
    private void Scene(int index)
    {
        Caption.Text = Strings.DemoCaptions[index];
        if (Playing) Caption.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)));
        for (var i = 0; i < Dots.Children.Count; i++)
        {
            var dot = (Border)Dots.Children[i];
            dot.Background = i <= index ? GoldBrush : DimBrush;
            Animate(dot, WidthProperty, i == index ? 20 : 6, 220);
        }
    }

    /// <summary>Eases a property to <paramref name="to"/>, or sets it at once when not playing.</summary>
    private void Animate(DependencyObject target, DependencyProperty property, double to, int ms)
    {
        ((IAnimatable)target).BeginAnimation(property, Playing
            ? new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } }
            : null);
        if (!Playing) target.SetValue(property, to);
    }

    private static SolidColorBrush Solid(int rgb, byte alpha = 0xFF) =>
        Frozen(new SolidColorBrush(Color.FromArgb(alpha, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb)));

    private static T Frozen<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
