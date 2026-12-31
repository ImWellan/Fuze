using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using FusePlayer.Controls;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class LibrarySettingsDialog
{
    private sealed class QuickActionSlot(CardQuickActionCorner corner, string id)
    {
        public CardQuickActionCorner Corner { get; } = corner;
        public string Id { get; set; } = id;
        public ComboBox Selector { get; set; } = null!;
        public Button Preview { get; set; } = null!;
    }
    private readonly List<QuickActionSlot> _quickActionSlots = [];
    private TextBlock _quickActionValidation = null!;
    private bool _populatingQuickActions;
    private CardQuickActionSettings _quickActionsLastValid = new();

    // Other editor reorder saves can request this snapshot while a protected
    // command is temporarily being moved between two corners. Never silently
    // normalize that incomplete draft into a different saved corner assignment.
    public CardQuickActionSettings CardQuickActions =>
        _quickActionSlots.Count == 4 && _quickActionSlots.Any(slot => slot.Id == CardQuickActionCatalog.Selection) &&
        _quickActionSlots.Any(slot => slot.Id == CardQuickActionCatalog.Menu) ? CardQuickActionCatalog.Normalize(new()
    {
        Version = 2,
        TopLeft = _quickActionSlots[0].Id, TopRight = _quickActionSlots[1].Id,
        BottomLeft = _quickActionSlots[2].Id, BottomRight = _quickActionSlots[3].Id
    }) : _quickActionsLastValid.Clone();

    private bool ValidateCardQuickActionEditor()
    {
        var ids = _quickActionSlots.Select(slot => slot.Id).ToArray();
        if (ids.Where(id => id.Length > 0).GroupBy(id => id).Any(group => group.Count() > 1))
        {
            FuzeMessageBox.Show(this, "Choisissez des actions différentes, ou Aucune pour laisser un coin vide.",
                "Actions rapides des cartes", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        if (ids.Contains(CardQuickActionCatalog.Selection) && ids.Contains(CardQuickActionCatalog.Menu)) return true;
        FuzeMessageBox.Show(this,
            "Mode sélection et Trois petits points doivent chacun être affectés à un coin. Vous pouvez changer leur position, mais pas les supprimer.",
            "Actions rapides des cartes", MessageBoxButton.OK, MessageBoxImage.Information);
        return false;
    }

    private void InitializeCardQuickActionEditor(CardQuickActionSettings settings)
    {
        var normalized = CardQuickActionCatalog.Normalize(settings);
        _quickActionsLastValid = normalized.Clone();
        var layout = new Grid();
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(230) });
        layout.ColumnDefinitions.Add(new ColumnDefinition());
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var previewSurface = new Grid { Width = 200, Height = 260 };
        previewSurface.SetResourceReference(Panel.BackgroundProperty, "SurfacePrimaryShade005");
        var caption = new TextBlock
        {
            Text = LocalizationService.Get("Carte média"), TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center, FontSize = 13, Margin = new Thickness(38)
        };
        caption.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        previewSurface.Children.Add(caption);
        var previewBorder = new Border
        {
            Child = previewSurface, BorderThickness = new Thickness(1), Margin = new Thickness(0, 8, 20, 8),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top
        };
        previewBorder.SetResourceReference(Border.BorderBrushProperty, "BorderDefault");
        ThemeService.BindCorner(previewBorder, "ControlCornerRadius");
        layout.Children.Add(previewBorder);
        var editor = new StackPanel();
        Grid.SetColumn(editor, 1);
        layout.Children.Add(editor);
        layout.SizeChanged += (_, _) =>
        {
            // Keep readable corner labels and the common 230-wide control
            // column on narrow settings windows; never add nested scrolling.
            var wide = layout.ActualWidth >= 660;
            layout.ColumnDefinitions[0].Width = wide ? new GridLength(230) : new GridLength(1, GridUnitType.Star);
            layout.ColumnDefinitions[1].Width = wide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            Grid.SetColumn(editor, wide ? 1 : 0);
            Grid.SetRow(editor, wide ? 0 : 1);
            Grid.SetColumnSpan(editor, wide ? 1 : 2);
            previewBorder.HorizontalAlignment = wide ? HorizontalAlignment.Left : HorizontalAlignment.Center;
            previewBorder.Margin = wide ? new Thickness(0, 8, 20, 8) : new Thickness(0, 8, 0, 16);
        };
        _quickActionValidation = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 11.5, Margin = new Thickness(0, 8, 0, 0) };
        _quickActionValidation.SetResourceReference(TextBlock.ForegroundProperty, "Warning");

        // One explicit icon + Label template for popup and selected value.
        // SelectedValue still stores only the stable action Id, never Choice.ToString().
        var choicePanel = new FrameworkElementFactory(typeof(StackPanel));
        choicePanel.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        var icon = new FrameworkElementFactory(typeof(FuseActionIcon));
        icon.SetBinding(FuseActionIcon.IconProperty, new Binding(nameof(CardQuickActionCatalog.Choice.Icon)));
        icon.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 8, 0));
        choicePanel.AppendChild(icon);
        var label = new FrameworkElementFactory(typeof(TextBlock));
        label.SetBinding(TextBlock.TextProperty, new Binding(nameof(CardQuickActionCatalog.Choice.Label)));
        label.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        choicePanel.AppendChild(label);
        var choiceTemplate = new DataTemplate(typeof(CardQuickActionCatalog.Choice)) { VisualTree = choicePanel };
        var choices = CardQuickActionCatalog.Choices.Select(choice => new CardQuickActionCatalog.Choice(choice.Id,
            LocalizationService.Get(choice.Label))).ToArray();
        _populatingQuickActions = true;
        foreach (var corner in CardQuickActionCatalog.Corners)
        {
            var slot = new QuickActionSlot(corner, normalized.ActionAt(corner));
            var combo = new ComboBox
            {
                Style = (Style)FindResource("SettingsComboBox"), Width = 230, Height = 38,
                ItemsSource = choices, ItemTemplate = choiceTemplate,
                SelectedValuePath = nameof(CardQuickActionCatalog.Choice.Id), SelectedValue = slot.Id
            };
            AutomationProperties.SetName(combo, LocalizationService.Get(CardQuickActionCatalog.CornerLabel(corner)));
            slot.Selector = combo;
            var preview = new Button
            {
                Style = (Style)FindResource("LibraryOverlayCircleButton"), Width = CardQuickActionLayout.ButtonSize,
                Height = CardQuickActionLayout.ButtonSize, Focusable = false, IsHitTestVisible = false,
                Content = new FuseActionIcon { Icon = CardActionIconCatalog.Resolve(slot.Id) }
            };
            CardQuickActionLayout.Anchor(preview, corner);
            slot.Preview = preview;
            previewSurface.Children.Add(preview);
            _quickActionSlots.Add(slot);
            editor.Children.Add(new SettingItem { Title = CardQuickActionCatalog.CornerLabel(corner), Content = combo });
            combo.SelectionChanged += (_, _) => QuickActionSelectionChanged(slot);
            UpdateQuickActionPreview(slot);
        }
        _populatingQuickActions = false;
        editor.Children.Add(_quickActionValidation);
        QuickActionsEditorHost.Child = layout;
    }

    private void QuickActionSelectionChanged(QuickActionSlot slot)
    {
        if (_populatingQuickActions || slot.Selector.SelectedValue is not string id) return;
        if (id.Length > 0 && _quickActionSlots.Any(other => other != slot && other.Id == id))
        {
            _populatingQuickActions = true;
            slot.Selector.SelectedValue = slot.Id;
            _populatingQuickActions = false;
            _quickActionValidation.Text = LocalizationService.Get(
                "Cette action occupe déjà un autre coin. Choisissez Aucune dans ce coin pour la déplacer, ou sélectionnez une autre action.");
            return;
        }
        slot.Id = id;
        _quickActionsLastValid = CardQuickActions;
        _quickActionValidation.Text = string.Empty;
        UpdateQuickActionPreview(slot);
    }

    private static void UpdateQuickActionPreview(QuickActionSlot slot)
    {
        slot.Preview.Visibility = slot.Id.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ((FuseActionIcon)slot.Preview.Content).Icon = CardActionIconCatalog.Resolve(slot.Id);
        AutomationProperties.SetName(slot.Preview, LocalizationService.Get(CardQuickActionCatalog.CornerLabel(slot.Corner)) +
            " — " + LocalizationService.Get(CardQuickActionCatalog.Label(slot.Id)));
    }
}
