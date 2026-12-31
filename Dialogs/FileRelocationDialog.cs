using System.Windows;
using System.Windows.Controls;
using FusePlayer.Services;

namespace FusePlayer;

internal sealed class FileRelocationDialog : Window
{
    internal FileRelocationCandidate? SelectedCandidate { get; private set; }
    internal FileRelocationDialog(FuzeHealthIssue issue)
    {
        Title = L("Comparer une relocalisation"); Width = 850; Height = 600; MinWidth = 500; MinHeight = 350;
        WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.CanResize;
        AllowsTransparency = true; ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "BackgroundPrimary");
        SetResourceReference(ForegroundProperty, "TextPrimary");
        var root = new Grid { Margin = new Thickness(22) };
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        root.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var header = new DockPanel();
        var close = new Button { Content = "\uE8BB", Width = 38, Height = 38, ToolTip = L("Annuler") };
        close.SetResourceReference(StyleProperty, "DialogCloseWindowButton"); close.Click += (_, _) => DialogResult = false;
        DockPanel.SetDock(close, Dock.Right); header.Children.Add(close);
        var title = new TextBlock { Text = Title, FontSize = 19, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        title.SetResourceReference(TextBlock.ForegroundProperty, "IconAccentBrush");
        title.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == System.Windows.Input.MouseButtonState.Pressed) DragMove(); };
        header.Children.Add(title); root.Children.Add(header);
        var old = new TextBlock
        {
            Text = string.Join("\n", F("Ancien média : {0}", issue.DisplayEntity), issue.Association,
                F("Médiathèque(s) : {0}", string.Join(", ", issue.LibraryNames ?? [])),
                F("Ancien chemin : {0}", issue.Path), issue.Details, issue.TechnicalDetails),
            TextWrapping = TextWrapping.Wrap
        };
        var oldScroll = new ScrollViewer { Content = old, MaxHeight = 160, Margin = new Thickness(0, 12, 0, 12), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetRow(oldScroll, 1); root.Children.Add(oldScroll);
        var list = new ListBox { Margin = new Thickness(0, 4, 0, 12) };
        list.SetResourceReference(BackgroundProperty, "SurfacePrimary"); list.SetResourceReference(ForegroundProperty, "TextPrimary");
        list.SetResourceReference(ListBox.ItemContainerStyleProperty, "FuseHealthResultItem");
        foreach (var c in issue.RelocationCandidates ?? []) list.Items.Add(new ListBoxItem { Content = $"{c.Confidence} — {c.Title}\n{c.Path}", Tag = c, Padding = new Thickness(8) });
        Grid.SetRow(list, 2); root.Children.Add(list);
        var details = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var scroll = new ScrollViewer { Content = details, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetRow(scroll, 3); root.Children.Add(scroll);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var cancel = new Button { Content = L("Annuler"), Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        var confirm = new Button { Content = L("Choisir ce candidat"), Padding = new Thickness(14, 7, 14, 7), IsEnabled = false };
        cancel.SetResourceReference(StyleProperty, "TextButton"); confirm.SetResourceReference(StyleProperty, "TextButton");
        cancel.Click += (_, _) => DialogResult = false;
        confirm.Click += (_, _) => { SelectedCandidate = (list.SelectedItem as ListBoxItem)?.Tag as FileRelocationCandidate; DialogResult = SelectedCandidate is not null; };
        list.SelectionChanged += (_, _) =>
        {
            var c = (list.SelectedItem as ListBoxItem)?.Tag as FileRelocationCandidate;
            confirm.IsEnabled = c is not null;
            details.Text = c is null ? "" : string.Join("\n",
                F("Confiance : {0}", c.Confidence), c.Evidence, F("Taille : {0:N0} octets", c.Size),
                F("Durée locale connue : {0}", c.DurationMilliseconds > 0
                    ? TimeSpan.FromMilliseconds(c.DurationMilliseconds).ToString() : L("inconnue")),
                F("Saison / épisode associé : {0} / {1}", c.SeasonNumber, c.EpisodeNumber), "",
                L("L’identité Fuze, les associations, la progression et les états personnels seront conservés. Aucune modification du fichier ni de sa structure physique. Une confirmation finale est requise."));
        };
        actions.Children.Add(cancel); actions.Children.Add(confirm); Grid.SetRow(actions, 4); root.Children.Add(actions);
        var surface = new Border { Child = root }; surface.SetResourceReference(StyleProperty, "SecondaryDialogSurface");
        Background = System.Windows.Media.Brushes.Transparent;
        Content = surface;
    }

    private static string L(string text) => LocalizationService.Get(text);
    private static string F(string text, params object?[] args) => LocalizationService.Format(text, args);
}
