using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Nectar.WinUI.Services;
using Nectar.WinUI.Services.Integrations;

namespace Nectar.WinUI.Windows;

public sealed partial class SettingsWindow
{
    private readonly Dictionary<Border, string> _searchLabels = [];
    private readonly HashSet<Border> _expandedCards = [];
    private readonly Dictionary<Border, TextBlock> _searchLocations = [];
    private string _currentPage = "general";
    private bool _navigationChanging;

    private void InitializeNavigation()
    {
        foreach (var page in SettingsNavigation.Pages)
        {
            var row = new Grid { ColumnSpacing = 10, MinHeight = 32 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(new FontIcon { Glyph = page.Glyph, FontSize = 15, VerticalAlignment = VerticalAlignment.Center });
            var label = new TextBlock { Text = page.Title, FontSize = 13, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(label, 1);
            row.Children.Add(label);
            var item = new ListViewItem { Tag = page.Id, Content = row, Padding = new Thickness(8, 4, 8, 4), HorizontalContentAlignment = HorizontalAlignment.Stretch, MinHeight = 40 };
            AutomationProperties.SetName(item, page.Title);
            CategoryNav.Items.Add(item);
        }
        foreach (var card in SettingsCardsPanel.Children.OfType<Border>())
        {
            string page = (string)card.Tag;
            // Cache declared labels before live status, catalog rows or credential values are populated.
            var pageName = SettingsNavigation.Pages.Single(p => p.Id == page).Title;
            string labels = string.Join(" ", Labels(card));
            _searchLabels[card] = labels + " " + pageName + " " + SettingsNavigation.Aliases(labels);
            var location = new TextBlock { Text = pageName, FontSize = 11, Opacity = .65, Visibility = Visibility.Collapsed };
            Body(card).Children.Insert(0, location);
            _searchLocations[card] = location;
            if (IsFoldable(card))
            {
                var header = (Button)((StackPanel)card.Child).Children[0];
                header.Click += (_, _) =>
                {
                    bool opening = Body(card).Visibility != Visibility.Visible;
                    if (opening) ExpandCard(card); else _expandedCards.Remove(card);
                    SetFold(card, opening);
                };
            }
        }
    }

    private void SettingsRoot_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not Grid root || PageHeading is null || SettingsScroll is null) return;
        bool compact = e.NewSize.Width < 860;
        root.ColumnDefinitions[0].Width = new GridLength(compact ? 174 : 210);
        double inset = compact ? 14 : 26;
        PageHeading.Padding = new Thickness(inset, 22, inset, 16);
        SettingsScroll.Padding = new Thickness(inset, 0, inset, 24);
    }

    private static StackPanel Body(Border card) => (StackPanel)((StackPanel)card.Child).Children[1];

    private static bool IsFoldable(Border card) =>
        card.Child is StackPanel sp && sp.Children[0] is Button { Tag: "fold" };

    private static void SetFold(Border card, bool open)
    {
        Body(card).Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        var header = (Button)((StackPanel)card.Child).Children[0];
        if (header.Content is Grid grid && grid.Children[1] is FontIcon chevron)
            chevron.Glyph = open ? "\uE70E" : "\uE70D";
        AutomationProperties.SetHelpText(header, open ? "Expanded; activate to collapse." : "Collapsed; activate to expand.");
    }

    private void ExpandCard(Border card)
    {
        foreach (var other in _expandedCards.Where(other => other != card && Equals(other.Tag, card.Tag)).ToArray())
        {
            _expandedCards.Remove(other);
            SetFold(other, false);
        }
        _expandedCards.Add(card);
    }

    private void NavigateTo(string page)
    {
        if (_navigationChanging) return;
        _navigationChanging = true;
        try
        {
            _currentPage = page;
            SettingsSearchBox.Text = "";
            CategoryNav.SelectedItem = CategoryNav.Items.OfType<ListViewItem>().FirstOrDefault(item => Equals(item.Tag, page));
        }
        finally { _navigationChanging = false; }
        if (page == "catalog" && !_catalogLoaded) { RenderIntegrationsHealth(); RenderIntegrationCatalog(); }
        FilterSettings();
    }

    private void CategoryNav_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_navigationChanging && CategoryNav.SelectedItem is ListViewItem { Tag: string page })
            NavigateTo(page);
    }

    private void CategoryNav_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (!_navigationChanging && e.ClickedItem is ListViewItem { Tag: string page } &&
            (_currentPage != page || SettingsSearchBox.Text.Length > 0))
            NavigateTo(page);
    }

    private void SettingsSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_navigationChanging && _searchLabels.Count > 0) FilterSettings();
    }

    private void FilterSettings()
    {
        var terms = SettingsNavigation.Terms(SettingsSearchBox.Text);
        bool searching = terms.Length != 0;
        var page = SettingsNavigation.Pages.Single(p => p.Id == _currentPage);
        PageTitle.Text = searching ? "Search results" : page.Title;
        PageDescription.Text = searching ? "Matching settings across Nectar." : page.Description;
        int visible = 0;
        foreach (var (card, labels) in _searchLabels)
        {
            bool match = searching ? SettingsNavigation.Matches(labels, terms) : Equals(card.Tag, _currentPage);
            card.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
            _searchLocations[card].Visibility = searching ? Visibility.Visible : Visibility.Collapsed;
            if (IsFoldable(card)) SetFold(card, (searching && match) || _expandedCards.Contains(card));
            if (match)
            {
                visible++;
                if (Equals(card.Tag, "catalog") && !_catalogLoaded) { RenderIntegrationsHealth(); RenderIntegrationCatalog(); }
            }
        }
        bool hasGestures = false;
        foreach (var link in GestureResults.Children.OfType<Button>())
        {
            bool match = searching && link.Tag is int id && EverydayRules.MatchesGesture(id, terms);
            link.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
            hasGestures |= match;
        }
        GestureResults.Visibility = hasGestures ? Visibility.Visible : Visibility.Collapsed;

        AppSearchResults.Children.Clear();
        if (searching)
        {
            var apps = IntegrationCatalog.All.Where(app => SettingsNavigation.Matches(app.DisplayName, terms)).ToArray();
            if (apps.Length > 0)
            {
                AppSearchResults.Children.Add(new TextBlock { Text = "Apps", FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
                foreach (var app in apps)
                {
                    var link = new Button { Content = app.DisplayName + "  →", HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
                    link.Click += (_, _) => ShowIntegration(app.Id);
                    AppSearchResults.Children.Add(link);
                }
            }
        }
        AppSearchResults.Visibility = AppSearchResults.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        NothingFound.Visibility = visible == 0 && !hasGestures && AppSearchResults.Visibility == Visibility.Collapsed ? Visibility.Visible : Visibility.Collapsed;
        if (SettingsScroll.IsLoaded) SettingsScroll.ChangeView(null, 0, null, true);
    }

    // Only declared labels are indexed, never current text-box values, credentials or dynamic status.
    private static IEnumerable<string> Labels(UIElement root)
    {
        object? label = root switch
        {
            TextBlock text => text.Text,
            ToggleSwitch toggle => toggle.Header,
            TextBox box => box.Header,
            PasswordBox secret => secret.Header,
            ComboBox combo => combo.Header,
            ContentControl button => button.Content,
            _ => null
        };
        if (label is string value && !string.IsNullOrWhiteSpace(value)) yield return value;
        if (root is Panel panel)
            foreach (var child in panel.Children)
                foreach (var item in Labels(child)) yield return item;
        if (root is Border { Child: UIElement inner })
            foreach (var item in Labels(inner)) yield return item;
        if (root is ScrollViewer { Content: UIElement content })
            foreach (var item in Labels(content)) yield return item;
        if (root is ContentControl { Content: UIElement childContent })
            foreach (var item in Labels(childContent)) yield return item;
        if (root is ComboBox options)
            foreach (var item in options.Items.OfType<ComboBoxItem>())
                if (item.Content is string option) yield return option;
    }
}
