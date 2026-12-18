using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace OneC.Desktop.Controls;

/// <summary>What one infobase card shows. Built by the Infobases page from the cloud record.</summary>
public sealed record InfobaseCardModel(
    string Key, string Name, string Meta,
    Pill SyncKind, string SyncTitle, string SyncDetail, double? Progress,
    Pill HereKind, string HereTitle, string HereDetail,
    RowCommand? Primary, IReadOnlyList<RowCommand> Menu)
{
    /// <summary>Opens the base's sync screen: the «Sync details» button. Null: no button.</summary>
    public RowCommand? SyncOpen { get; init; }

    /// <summary>A line that needs the reader (amber), with its one action as a link. Null: no line.</summary>
    public string? Callout { get; init; }
    public RowCommand? CalloutAction { get; init; }
}

/// <summary>
/// One infobase of the chosen company, as a two-line card: line 1 is the name with its two states as
/// pills (sync, and 1C on this computer) and the buttons; line 2 is where the base is and the sync facts;
/// an amber line under them says what the reader must do, when there is something. Everything sits next
/// to the name — nothing is pushed to the far edge of a wide window (the card is capped at
/// <see cref="CardMaxWidth"/> and kept to the left, under the page title). Updated in place:
/// <see cref="Update"/> rewrites only text and colours, so polling never re-creates it.
/// </summary>
public sealed class InfobaseCard : Grid
{
    public const double CardMaxWidth = 1080;

    private readonly FontIcon _icon = new() { Glyph = "", FontSize = 18 };
    private readonly Border _iconTile;
    private readonly TextBlock _name = Text(16, bold: true);
    private readonly Border _syncPill = new();
    private readonly TextBlock _syncTitle = Text(12, bold: true);
    private readonly Border _herePill = new();
    private readonly TextBlock _hereTitle = Text(12, bold: true);
    private readonly TextBlock _meta = Text(13);
    private readonly TextBlock _syncDetail = Text(13);
    private readonly TextBlock _hereDetail = Text(13);
    private readonly ProgressBar _progress = new() { Minimum = 0, Maximum = 100, Width = 140, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _callout = new() { CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 7, 10, 8), Margin = new Thickness(0, 6, 0, 0) };
    private readonly TextBlock _calloutText = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly HyperlinkButton _calloutLink = new()
    {
        Padding = new Thickness(0), FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center
    };
    private readonly StackPanel _actions = new()
    {
        Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Right
    };
    private InfobaseCardModel? _model;

    public string Key { get; }

    public InfobaseCard(string key)
    {
        Key = key;
        CornerRadius = new CornerRadius(8);
        BorderThickness = new Thickness(1);
        Padding = new Thickness(16, 14, 12, 14);
        MaxWidth = CardMaxWidth;
        HorizontalAlignment = HorizontalAlignment.Left;
        ColumnSpacing = 14;
        RowSpacing = 4;
        foreach (var w in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto })
            ColumnDefinitions.Add(new ColumnDefinition { Width = w });
        for (int r = 0; r < 3; r++) RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        _iconTile = new Border
        {
            Width = 40, Height = 40, CornerRadius = new CornerRadius(8), VerticalAlignment = VerticalAlignment.Top, Child = _icon
        };
        MakePill(_syncPill, _syncTitle);
        MakePill(_herePill, _hereTitle);
        // Line 1: the name and its two states. Line 2: where it is and the sync facts.
        var head = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center,
            Children = { _name, _syncPill, _herePill }
        };
        var facts = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 16, VerticalAlignment = VerticalAlignment.Center,
            Children = { _meta, _syncDetail, _progress, _hereDetail }
        };
        _calloutLink.Click += (_, _) => _model?.CalloutAction?.Run();
        _callout.Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { _calloutText, _calloutLink } };

        Place(_iconTile, 0, 0, rowSpan: 2);
        Place(head, 0, 1);
        Place(facts, 1, 1);
        Place(_actions, 0, 2, rowSpan: 2);
        Place(_callout, 2, 1, columnSpan: 2);

        ActualThemeChanged += (_, _) => { if (_model is { } m) Paint(m); };
    }

    private void Place(FrameworkElement e, int row, int column, int rowSpan = 1, int columnSpan = 1)
    {
        Grid.SetRow(e, row);
        Grid.SetColumn(e, column);
        Grid.SetRowSpan(e, rowSpan);
        Grid.SetColumnSpan(e, columnSpan);
        Children.Add(e);
    }

    /// <summary>
    /// The page's width up to <see cref="CardMaxWidth"/>, kept left: «Left» alone shrinks the card to its
    /// content (buttons crowd the name), «Stretch» with a MaxWidth centres it on a wide window.
    /// </summary>
    protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size availableSize)
    {
        double w = Math.Min(availableSize.Width, CardMaxWidth);
        var desired = base.MeasureOverride(new Windows.Foundation.Size(w, availableSize.Height));
        return new Windows.Foundation.Size(double.IsInfinity(w) ? desired.Width : w, desired.Height);
    }

    private static void MakePill(Border b, TextBlock t)
    {
        b.CornerRadius = new CornerRadius(12);
        b.VerticalAlignment = VerticalAlignment.Center;
        b.Child = t;
    }

    private static TextBlock Text(double size, bool bold = false) => new()
    {
        FontSize = size,
        FontWeight = bold ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
        TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap
    };

    public void Update(InfobaseCardModel m)
    {
        bool actionsChanged = _model is null || _model.Primary?.Label != m.Primary?.Label || _model.SyncOpen?.Label != m.SyncOpen?.Label ||
                              !_model.Menu.Select(x => x.Label).SequenceEqual(m.Menu.Select(x => x.Label));
        _model = m;
        Set(_name, m.Name);
        Set(_meta, m.Meta);
        Set(_syncDetail, m.SyncDetail);
        // "on this computer" only repeats the 1C pill; any other detail (where it is instead) is news.
        Set(_hereDetail, m.HereDetail == "on this computer" ? "" : m.HereDetail);
        _hereDetail.Visibility = _hereDetail.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _progress.Visibility = m.Progress is null ? Visibility.Collapsed : Visibility.Visible;
        if (m.Progress is { } p) _progress.Value = p;
        _callout.Visibility = m.Callout is null ? Visibility.Collapsed : Visibility.Visible;
        _calloutText.Text = m.Callout ?? "";
        _calloutLink.Visibility = m.CalloutAction is null ? Visibility.Collapsed : Visibility.Visible;
        if (m.CalloutAction is { } act && !Equals(_calloutLink.Content, act.Label))
        {
            _calloutLink.Content = act.Label;
            AutomationProperties.SetName(_calloutLink, $"{act.Label}: {m.Name}");
        }
        Paint(m);
        if (actionsChanged) BuildActions(m);
        AutomationProperties.SetName(this, $"{m.Name}: {m.SyncTitle}, {m.HereTitle}");
    }

    private static void Set(TextBlock t, string text)
    {
        if (t.Text == text) return;
        t.Text = text;
        ToolTipService.SetToolTip(t, text.Length > 0 ? text : null);
    }

    /// <summary>Colours follow this card's theme: each state is a pill — its state's fill and ink, with a dot.</summary>
    private void Paint(InfobaseCardModel m)
    {
        Background = ThemeBrushes.Get(this, "PanelBackgroundBrush");
        BorderBrush = ThemeBrushes.Get(this, "PanelBorderBrush");
        _iconTile.Background = ThemeBrushes.Get(this, "InfoPillBrush");
        _icon.Foreground = ThemeBrushes.Get(this, "InfoBrush");
        var muted = ThemeBrushes.Get(this, "TextFillColorSecondaryBrush");
        _meta.Foreground = _syncDetail.Foreground = _hereDetail.Foreground = muted;
        Status(_syncPill, _syncTitle, m.SyncKind, m.SyncTitle);
        Status(_herePill, _hereTitle, m.HereKind, HereWords(m.HereTitle));
        _callout.Background = ThemeBrushes.Get(this, "WarnPillBrush");
        _calloutText.Foreground = _calloutLink.Foreground = ThemeBrushes.Get(this, "WarnBrush");
    }

    /// <summary>A one-word engine state names what it is about («Ready» → «1C ready»); a phrase stays as it is.</summary>
    private static string HereWords(string title) =>
        title.Contains(' ') || title.Length == 0 ? title : "1C " + char.ToLowerInvariant(title[0]) + title[1..];

    /// <summary>The table's pill (ResultTable.ShowPill): fill + ink + dot; Neutral is words and a ring, no fill.</summary>
    private void Status(Border pill, TextBlock t, Pill kind, string text)
    {
        bool quiet = kind == Pill.Neutral;
        pill.Background = quiet ? null : ThemeBrushes.Get(this, kind + "PillBrush");
        pill.Padding = quiet ? new Thickness(0) : new Thickness(8, 2, 10, 3);
        t.Foreground = quiet ? ThemeBrushes.Get(this, "TextFillColorSecondaryBrush") : ThemeBrushes.Get(this, kind + "Brush");
        t.Inlines.Clear();
        t.Inlines.Add(new Run { Text = quiet ? "○  " : "●  ", FontSize = 9 });
        t.Inlines.Add(new Run { Text = text });
        ToolTipService.SetToolTip(pill, text);
    }

    private void BuildActions(InfobaseCardModel m)
    {
        _actions.Children.Clear();
        if (m.SyncOpen is { } open)
        {
            var s = new Button { Content = open.Label, Padding = new Thickness(12, 5, 12, 6) };
            s.Click += (_, _) => _model?.SyncOpen?.Run();
            AutomationProperties.SetName(s, $"{open.Label}: {m.Name}");
            _actions.Children.Add(s);
        }
        if (m.Primary is { } p)
        {
            var b = new Button
            {
                Padding = new Thickness(12, 5, 14, 6), MinWidth = 96,
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 8,
                    Children = { new FontIcon { Glyph = p.Glyph, FontSize = 14 }, new TextBlock { Text = p.Label } }
                }
            };
            b.Click += (_, _) => _model?.Primary?.Run();
            AutomationProperties.SetName(b, p.Label);
            _actions.Children.Add(b);
        }
        if (m.Menu.Count == 0) return;
        var menu = new MenuFlyout
        {
            Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight,
            ShouldConstrainToRootBounds = true,
            MenuFlyoutPresenterStyle = (Style)Application.Current.Resources["SolidMenuPresenterStyle"]
        };
        for (int i = 0; i < m.Menu.Count; i++)
        {
            int at = i;
            var cmd = m.Menu[i];
            var item = new MenuFlyoutItem { Text = cmd.Label, Icon = new FontIcon { Glyph = cmd.Glyph } };
            if (cmd.Destructive) item.Foreground = ThemeBrushes.Get(this, "BadBrush");
            item.Click += (_, _) => _model?.Menu.ElementAtOrDefault(at)?.Run();     // the current model's action
            menu.Items.Add(item);
        }
        var more = new Button
        {
            Width = 36, Height = 32, Padding = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0),
            Content = new FontIcon { Glyph = "", FontSize = 16 }, Flyout = menu
        };
        ToolTipService.SetToolTip(more, "More actions");
        AutomationProperties.SetName(more, "More actions");
        _actions.Children.Add(more);
    }
}
