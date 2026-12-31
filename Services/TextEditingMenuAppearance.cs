using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;

namespace FusePlayer.Services;

/// <summary>
/// Extend WPF's text editor menus without taking over the right-click,
/// clipboard or keyboard handling.
/// </summary>
internal static class TextEditingMenuAppearance
{
    private static readonly RoutedCommand SelectWord = new(nameof(SelectWord), typeof(TextEditingMenuAppearance));
    private static readonly Regex WordPattern = new(@"\w+(?:['’-]\w+)*");

    internal static void Initialize()
    {
        CommandManager.RegisterClassCommandBinding(typeof(TextBoxBase),
            new CommandBinding(SelectWord, ExecuteSelectWord, CanSelectWord));

        // An unconfigured TextBox or RichTextBox creates a transient menu.
        // Observe the menu itself (including a template's editable TextBox),
        // not a particular screen or TextBox style.
        var apply = new RoutedEventHandler(Apply);
        EventManager.RegisterClassHandler(typeof(ContextMenu), FrameworkElement.LoadedEvent, apply, true);
        EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent, apply, true);
    }

    private static void Apply(object sender, RoutedEventArgs args)
    {
        if (sender is not ContextMenu { PlacementTarget: TextBoxBase or PasswordBox } menu ||
            !ReferenceEquals(sender, args.OriginalSource) ||
            !menu.Items.OfType<MenuItem>().Any(item => LabelFor(item.Command) is not null))
            return;

        if (menu.PlacementTarget is TextBoxBase editor && menu.ItemsSource is null)
            AddTextCommands(menu, editor);

        UseFuseStyle(menu, "FuzeContextMenuStyle");
        foreach (var entry in menu.Items)
        {
            switch (entry)
            {
                case MenuItem item:
                    UseFuseStyle(item, "FuzeContextMenuItemStyle");
                    if (item.Header is string && LabelFor(item.Command) is { } label)
                        item.SetCurrentValue(HeaderedItemsControl.HeaderProperty, LocalizationService.Get(label));
                    break;
                case Separator separator:
                    UseFuseStyle(separator, "FuzeContextMenuSeparatorStyle");
                    break;
            }
        }
    }

    private static void AddTextCommands(ContextMenu menu, TextBoxBase editor)
    {
        var items = menu.Items.OfType<MenuItem>().ToArray();
        var selectAll = items.FirstOrDefault(item => item.Command == ApplicationCommands.SelectAll);
        var select = items.FirstOrDefault(item => item.Command == SelectWord);

        if (!items.Any(item => item.Command == EditingCommands.Delete || item.Command == ApplicationCommands.Delete))
        {
            var paste = items.LastOrDefault(item => item.Command == ApplicationCommands.Paste);
            int index = paste is not null ? menu.Items.IndexOf(paste) + 1
                : selectAll is not null ? menu.Items.IndexOf(selectAll) : menu.Items.Count;
            menu.Items.Insert(index, new TextActionMenuItem(EditingCommands.Delete));
        }

        if (select is null)
        {
            int index = selectAll is not null ? menu.Items.IndexOf(selectAll) : menu.Items.Count;
            if (index > 0 && menu.Items[index - 1] is not Separator)
                menu.Items.Insert(index++, new Separator());
            menu.Items.Insert(index, new TextActionMenuItem(SelectWord));
        }

        if (selectAll is null)
            menu.Items.Add(new TextActionMenuItem(ApplicationCommands.SelectAll));

        foreach (var action in menu.Items.OfType<TextActionMenuItem>())
        {
            // Snapshot the target: WPF invokes the command after the popup closes.
            action.CommandTarget = editor;
            action.IsEnabled = action.Command != EditingCommands.Delete || !editor.IsReadOnly;
        }
    }

    private sealed class TextActionMenuItem : MenuItem
    {
        internal TextActionMenuItem(RoutedCommand command)
        {
            Command = command;
            Header = LocalizationService.Get(LabelFor(command)!);
        }
    }

    private static void CanSelectWord(object sender, CanExecuteRoutedEventArgs args)
    {
        args.CanExecute = sender switch
        {
            TextBox { IsEnabled: true } text => FindWord(text.Text, text.CaretIndex) is not null,
            RichTextBox { IsEnabled: true } rich => FindRichWord(rich.CaretPosition) is not null,
            _ => false
        };
        args.Handled = true;
    }

    private static void ExecuteSelectWord(object sender, ExecutedRoutedEventArgs args)
    {
        if (sender is TextBox { IsEnabled: true } text &&
            FindWord(text.Text, text.CaretIndex) is { } word)
        {
            text.Select(word.Start, word.Length);
        }
        else if (sender is RichTextBox { IsEnabled: true } rich &&
            FindRichWord(rich.CaretPosition) is { } range)
        {
            rich.Selection.Select(range.Start, range.End);
        }

        args.Handled = true;
    }

    private static (TextPointer Start, TextPointer End)? FindRichWord(TextPointer caret)
    {
        // Use contiguous text, never cross an embedded block in the rename editor.
        string before = caret.GetTextInRun(LogicalDirection.Backward);
        string after = caret.GetTextInRun(LogicalDirection.Forward);
        if (FindWord(before + after, before.Length) is not { } word)
            return null;

        int offset = word.Start - before.Length;
        var start = caret.GetPositionAtOffset(offset, LogicalDirection.Forward);
        var end = caret.GetPositionAtOffset(offset + word.Length, LogicalDirection.Backward);
        return start is not null && end is not null ? (start, end) : null;
    }

    private static (int Start, int Length)? FindWord(string text, int caret)
    {
        int searchStart = caret;
        while (searchStart > 0 && !char.IsWhiteSpace(text[searchStart - 1]))
            searchStart--;

        foreach (var match in WordPattern.EnumerateMatches(text.AsSpan(searchStart)))
        {
            int start = searchStart + match.Index;
            if (start > caret)
                break;
            if (caret <= start + match.Length)
                return (start, match.Length);
        }

        return null;
    }

    private static void UseFuseStyle(FrameworkElement element, string key)
    {
        if (element.TryFindResource(key) is Style expected && !ReferenceEquals(element.Style, expected))
            element.SetResourceReference(FrameworkElement.StyleProperty, key);
    }

    private static string? LabelFor(ICommand? command) =>
        command == ApplicationCommands.Cut ? "Couper" :
        command == ApplicationCommands.Copy ? "Copier" :
        command == ApplicationCommands.Paste ? "Coller" :
        command == EditingCommands.Delete || command == ApplicationCommands.Delete ? "Supprimer" :
        command == SelectWord ? "Sélectionner" :
        command == ApplicationCommands.SelectAll ? "Tout sélectionner" :
        command == ApplicationCommands.Undo ? "TextMenuUndo" :
        command == ApplicationCommands.Redo ? "TextMenuRedo" : null;
}
