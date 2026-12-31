using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FusePlayer.Controls;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class LibrarySettingsDialog
{
    private sealed class ContextMenuActionChoice(ContextMenuActionDefinition definition, ContextMenuActionSettings settings) : INotifyPropertyChanged
    {
        public string Id { get; } = definition.Id;
        public string Label { get; } = LocalizationService.Get(definition.Label);
        public CardActionIcon IconKey { get; } = definition.IconKey;
        public Style IconStyle { get; } = (Style)Application.Current.FindResource(ContextMenuCatalog.IsDestructive(definition.Id)
            ? "FuzeDestructiveContextActionIconStyle" : "FuzeContextActionIconStyle");
        public bool CanHide { get; } = !definition.IsProtected;
        public string ProtectionLabel { get; } = definition.IsProtected ? LocalizationService.Get("Protégée — toujours visible") : string.Empty;
        private bool _isVisible = definition.IsProtected || settings.IsVisible;
        public bool IsVisible
        {
            get => _isVisible;
            set
            {
                if (_isVisible == value) return;
                _isVisible = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsVisible)));
            }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
        public bool IsPrimary { get; set; } = settings.IsPrimary;
    }

    private ContextMenuSettings _contextMenuDraft = new();
    private readonly ObservableCollection<ContextMenuActionChoice> _contextMenuItems = [];
    private ReorderListDragController<ContextMenuActionChoice>? _contextMenuDrag;
    private ContextMenuContext _editingMenuContext;
    private bool _populatingContextMenu;

    public ContextMenuSettings ContextMenuSettings => ContextMenuCatalog.Normalize(_contextMenuDraft);

    private void InitializeContextMenuEditor(ContextMenuSettings settings)
    {
        _contextMenuDraft = ContextMenuCatalog.Normalize(settings);
        ContextMenuActionsList.ItemsSource = _contextMenuItems;
        _populatingContextMenu = true;
        foreach (var context in Enum.GetValues<ContextMenuContext>())
            ContextMenuContextComboBox.Items.Add(new ComboBoxItem
            {
                Content = LocalizationService.Get(ContextMenuCatalog.DisplayName(context)), Tag = context
            });
        ContextMenuContextComboBox.SelectedIndex = 0;
        _populatingContextMenu = false;
        PopulateContextMenuEditor(ContextMenuContext.Film);
        Closed += (_, _) => _contextMenuDrag?.Dispose();
    }

    private void PopulateContextMenuEditor(ContextMenuContext context)
    {
        _contextMenuDrag?.Dispose();
        _populatingContextMenu = true;
        _editingMenuContext = context;
        _contextMenuItems.Clear();
        var definitions = ContextMenuCatalog.For(context).ToDictionary(action => action.Id);
        var profile = _contextMenuDraft.Profiles.Single(profile => profile.Context == context);
        foreach (var action in profile.Actions.OrderBy(action => action.Order))
            _contextMenuItems.Add(new ContextMenuActionChoice(definitions[action.ActionId], action));
        _contextMenuDrag = new ReorderListDragController<ContextMenuActionChoice>(this,
            ContextMenuActionsList, _contextMenuItems, () => { CaptureContextMenuDraft(); NotifyInterfaceOrderChanged(); });
        _populatingContextMenu = false;
    }

    private static bool IsContextMenuToggle(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is CheckBox) return true;
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
    }

    private void CaptureContextMenuDraft()
    {
        if (_populatingContextMenu) return;
        var profile = _contextMenuDraft.Profiles.Single(profile => profile.Context == _editingMenuContext);
        profile.Actions = _contextMenuItems.Select((item, index) => new ContextMenuActionSettings
        {
            ActionId = item.Id, Order = index,
            IsVisible = !item.CanHide || item.IsVisible, IsPrimary = item.IsPrimary
        }).ToList();
    }

    private void ContextMenuContext_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_populatingContextMenu || ContextMenuContextComboBox.SelectedItem is not ComboBoxItem { Tag: ContextMenuContext context }) return;
        CaptureContextMenuDraft();
        PopulateContextMenuEditor(context);
    }

    private void ContextMenuActionToggle_OnChanged(object sender, RoutedEventArgs e)
    {
        if (_populatingContextMenu || sender is not CheckBox { DataContext: ContextMenuActionChoice item } toggle) return;
        if (toggle.Tag as string == "primary") item.IsPrimary = toggle.IsChecked == true;
        else item.IsVisible = !item.CanHide || toggle.IsChecked == true;
        CaptureContextMenuDraft();
    }

    private void ResetContextMenu_OnClick(object sender, RoutedEventArgs e)
    {
        var menuName = LocalizationService.Get(ContextMenuCatalog.DisplayName(_editingMenuContext));
        var confirmation = new ConfirmCloseDialog(
            "Restaurer les valeurs par défaut",
            "Restaurer les valeurs par défaut ?",
            LocalizationService.Format("Menu concerné : {0}", menuName) + "\n\n" +
            LocalizationService.Get("La configuration personnalisée de ce menu trois petits points sera remplacée. L’ordre et la visibilité des actions reviendront aux valeurs par défaut.") +
            "\n\n" + LocalizationService.Get("Cette restauration ne peut pas être annulée. Pour modifier à nouveau le menu, reconfigurez-le manuellement."),
            "Restaurer", destructive: true, expandForLongDescription: true,
            requireExplicitConfirmation: true);
        if (SecondaryWindowService.ShowDialog(confirmation, this) != true || !confirmation.Confirmed)
            return;

        var index = _contextMenuDraft.Profiles.FindIndex(profile => profile.Context == _editingMenuContext);
        _contextMenuDraft.Profiles[index] = ContextMenuCatalog.Defaults(_editingMenuContext);
        PopulateContextMenuEditor(_editingMenuContext);
    }
}
