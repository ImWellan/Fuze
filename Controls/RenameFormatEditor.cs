using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using FusePlayer.Services;

namespace FusePlayer.Controls;

/// <summary>A native text editor with atomic variable blocks. The serialized
/// format remains the existing rename syntax; no independent name generator.</summary>
internal sealed class RenameFormatEditor : StackPanel
{
    private const string DragFormat = "Fuze.RenameFormatToken";
    private sealed record TokenDrag(RenameFormatEditor? Owner, InlineUIContainer? Inline, string Syntax);
    private readonly RichTextBox _editor = new();
    private readonly Regex _tokens;
    private readonly Func<string, string> _label;
    private readonly Button _left, _right, _remove;
    private InlineUIContainer? _selected;
    private TextPointer? _caret;
    private bool _updating;
    private string _format = "";
    internal event EventHandler? FormatChanged;
    internal event Action<string>? TokenInvoked;

    internal string Format
    {
        get => _format;
        set
        {
            if (_format == value) return;
            _format = value;
            Render();
        }
    }

    internal RenameFormatEditor(bool numbering, Func<string, string> label)
    {
        _label = label;
        _tokens = new Regex(numbering ? "%name%|%num%" : @"\{[A-Za-zÀ-ÿ]+(?::0+)?\}", RegexOptions.CultureInvariant);
        _editor.SetResourceReference(StyleProperty, "FuseRenameFormatInput");
        _editor.MinHeight = 82; _editor.MaxHeight = 142; _editor.IsDocumentEnabled = true;
        _editor.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        _editor.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        _editor.AllowDrop = true;
        _editor.Document = new FlowDocument(new Paragraph { Margin = new Thickness(0) })
        {
            PagePadding = new Thickness(0), FontFamily = new FontFamily("Segoe UI Variable Text"), FontSize = 13
        };
        foreach (var command in new[] { EditingCommands.ToggleBullets, EditingCommands.ToggleNumbering })
            _editor.CommandBindings.Add(new CommandBinding(command,
                (_, args) => args.Handled = true, (_, args) => { args.CanExecute = false; args.Handled = true; }));
        AutomationProperties.SetName(_editor, LocalizationService.Get("Composer le format avec des blocs et du texte"));
        var context = new ContextMenu(); context.SetResourceReference(StyleProperty, "FuzeContextMenuStyle");
        foreach (var (caption, command) in new (string, RoutedUICommand)[]
        {
            ("Annuler", ApplicationCommands.Undo), ("Rétablir", ApplicationCommands.Redo),
            ("Couper", ApplicationCommands.Cut), ("Copier", ApplicationCommands.Copy),
            ("Coller", ApplicationCommands.Paste), ("Tout sélectionner", ApplicationCommands.SelectAll)
        })
            context.Items.Add(new MenuItem { Header = LocalizationService.Get(caption), Command = command, CommandTarget = _editor });
        _editor.ContextMenu = context;
        _editor.TextChanged += (_, _) => Changed();
        _editor.SelectionChanged += (_, _) => _caret = _editor.CaretPosition;
        _editor.PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Enter)
            {
                // A filename cannot contain a newline. Wrapping is visual.
                args.Handled = true; InsertText(" ");
            }
        };
        DataObject.AddPastingHandler(_editor, (_, args) =>
        {
            if (args.SourceDataObject.GetData(DataFormats.UnicodeText) is string text)
                InsertText(SingleLine(text));
            args.CancelCommand(); // Never import clipboard XAML, RTF or embedded objects.
        });
        _editor.PreviewDragOver += (_, args) =>
        {
            args.Effects = args.Data.GetDataPresent(DragFormat) || args.Data.GetDataPresent(DataFormats.UnicodeText)
                ? DragDropEffects.Move : DragDropEffects.None;
            args.Handled = true;
        };
        _editor.PreviewDrop += (_, args) =>
        {
            args.Handled = true;
            var target = _editor.GetPositionFromPoint(args.GetPosition(_editor), snapToText: true)
                ?? EndPosition;
            if (args.Data.GetData(DragFormat) is TokenDrag token && IsToken(token.Syntax))
            {
                if (token.Owner == this && token.Inline is { } original &&
                    target.CompareTo(original.ElementStart) >= 0 && target.CompareTo(original.ElementEnd) <= 0) return;
                _updating = true;
                _editor.BeginChange();
                try
                {
                    if (token.Owner == this && token.Inline is { } inline) RemoveInline(inline);
                    AddToken(token.Syntax, target);
                }
                finally { _editor.EndChange(); _updating = false; }
                Changed(); _editor.Focus();
            }
            else if (args.Data.GetData(DataFormats.UnicodeText) is string text)
            {
                _editor.CaretPosition = target;
                InsertText(SingleLine(text));
            }
        };
        Children.Add(_editor);
        var tools = new WrapPanel { Margin = new Thickness(0, 5, 0, 0) };
        _left = Tool("←", "Déplacer le bloc sélectionné vers la gauche");
        _right = Tool("→", "Déplacer le bloc sélectionné vers la droite");
        _remove = Tool("Retirer le bloc", "Retirer le bloc sélectionné");
        _left.Click += (_, _) => MoveSelected(backwards: true);
        _right.Click += (_, _) => MoveSelected(backwards: false);
        _remove.Click += (_, _) =>
        {
            if (_selected is null) return;
            RemoveInline(_selected); _selected = null; Changed(); _editor.Focus();
        };
        tools.Children.Add(_left); tools.Children.Add(_right); tools.Children.Add(_remove);
        Children.Add(tools);
        UpdateTools();
    }

    private static string SingleLine(string text) => text.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
    private bool IsToken(string text) => _tokens.Match(text) is { Success: true } match && match.Value == text;

    internal void InsertToken(string syntax)
    {
        if (!IsToken(syntax) || !IsEnabled) return;
        var position = _caret ?? EndPosition;
        _updating = true; _editor.BeginChange();
        try { AddToken(syntax, position); }
        finally { _editor.EndChange(); _updating = false; }
        Changed(); _editor.Focus();
    }

    internal void InsertText(string text)
    {
        if (!IsEnabled) return;
        _editor.Selection.Text = SingleLine(text);
        _caret = _editor.CaretPosition; Changed(); _editor.Focus();
    }

    internal void EnableTokenDrag(Button button, string syntax)
    {
        AttachDrag(button, () => new TokenDrag(null, null, syntax));
    }

    private void AttachDrag(Button button, Func<TokenDrag> token)
    {
        Point? origin = null;
        button.PreviewMouseLeftButtonDown += (_, args) => origin = args.GetPosition(button);
        button.PreviewMouseMove += (_, args) =>
        {
            if (origin is not { } start || args.LeftButton != MouseButtonState.Pressed) return;
            var delta = args.GetPosition(button) - start;
            if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            origin = null;
            DragDrop.DoDragDrop(button, new DataObject(DragFormat, token()), DragDropEffects.Move);
        };
        button.PreviewMouseLeftButtonUp += (_, _) => origin = null;
    }

    private InlineUIContainer AddToken(string syntax, TextPointer position)
    {
        var text = new TextBlock { MaxWidth = 190, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
        text.SetResourceReference(TextBlock.ForegroundProperty, "IconAccentBrush");
        var button = Tool("", "Modifier ou consulter ce bloc");
        button.IsEnabledChanged += (_, _) => text.SetResourceReference(TextBlock.ForegroundProperty,
            button.IsEnabled ? "IconAccentBrush" : "TextDisabled");
        button.Content = text; button.Padding = new Thickness(7, 3, 7, 3);
        var inline = new InlineUIContainer(button, position.GetInsertionPosition(LogicalDirection.Forward))
        {
            BaselineAlignment = BaselineAlignment.Center, Tag = syntax
        };
        button.Click += (_, _) =>
        {
            _selected = inline; UpdateTools();
            TokenInvoked?.Invoke(syntax);
            _caret = inline.ElementEnd;
        };
        AttachDrag(button, () => new TokenDrag(this, inline, syntax));
        SetLabel(inline);
        _selected = inline; _caret = inline.ElementEnd; UpdateTools();
        return inline;
    }

    private void SetLabel(InlineUIContainer inline)
    {
        if (inline.Tag is not string syntax || inline.Child is not Button button || button.Content is not TextBlock text) return;
        var label = _label(syntax); text.Text = label;
        button.ToolTip = label + "\n" + LocalizationService.Get("Cliquer pour modifier ou consulter. Glisser pour déplacer.");
        AutomationProperties.SetName(button, label);
    }

    internal void RefreshTokenLabels()
    {
        foreach (var paragraph in _editor.Document.Blocks.OfType<Paragraph>())
            foreach (var inline in Tokens(paragraph.Inlines)) SetLabel(inline);
    }

    private static IEnumerable<InlineUIContainer> Tokens(InlineCollection inlines)
    {
        foreach (var inline in inlines)
        {
            if (inline is InlineUIContainer token) yield return token;
            else if (inline is Span span) foreach (var child in Tokens(span.Inlines)) yield return child;
        }
    }

    private TextPointer EndPosition => _editor.Document.Blocks.LastBlock is Paragraph paragraph
        ? paragraph.ContentEnd : _editor.Document.ContentEnd;

    private void Render()
    {
        _updating = true;
        try
        {
            _editor.Document.Blocks.Clear();
            var paragraph = new Paragraph { Margin = new Thickness(0) };
            _editor.Document.Blocks.Add(paragraph);
            var end = 0;
            foreach (Match token in _tokens.Matches(_format))
            {
                if (token.Index > end) paragraph.Inlines.Add(new Run(_format[end..token.Index]));
                AddToken(token.Value, paragraph.ContentEnd);
                end = token.Index + token.Length;
            }
            if (end < _format.Length) paragraph.Inlines.Add(new Run(_format[end..]));
            _selected = null; _caret = paragraph.ContentEnd; UpdateTools();
        }
        finally { _updating = false; }
    }

    private static void Serialize(InlineCollection inlines, StringBuilder text)
    {
        foreach (var inline in inlines)
            switch (inline)
            {
                case Run run: text.Append(run.Text); break;
                case InlineUIContainer { Tag: string syntax }: text.Append(syntax); break;
                case Span span: Serialize(span.Inlines, text); break;
                case LineBreak: text.Append(' '); break;
            }
    }

    private void Changed()
    {
        if (_updating) return;
        var text = new StringBuilder();
        foreach (var paragraph in _editor.Document.Blocks.OfType<Paragraph>()) Serialize(paragraph.Inlines, text);
        var next = text.ToString();
        if (next != _format) { _format = next; FormatChanged?.Invoke(this, EventArgs.Empty); }
        UpdateTools();
    }

    private void MoveSelected(bool backwards)
    {
        if (_selected is not { Parent: not null } token) return;
        var neighbor = backwards ? token.PreviousInline : token.NextInline;
        if (neighbor is null) return;
        var target = neighbor is Run
            ? backwards ? neighbor.ContentEnd.GetNextInsertionPosition(LogicalDirection.Backward)
                : neighbor.ContentStart.GetNextInsertionPosition(LogicalDirection.Forward)
            : backwards ? neighbor.ElementStart : neighbor.ElementEnd;
        if (target is null) return;
        _updating = true; _editor.BeginChange();
        try { RemoveInline(token); _selected = AddToken((string)token.Tag, target); }
        finally { _editor.EndChange(); _updating = false; }
        Changed(); _editor.Focus();
    }

    private static void RemoveInline(Inline inline)
    {
        if (inline.Parent is Paragraph paragraph) paragraph.Inlines.Remove(inline);
        else if (inline.Parent is Span span) span.Inlines.Remove(inline);
    }

    private void UpdateTools()
    {
        var present = _selected is { Parent: not null };
        _left.IsEnabled = present && _selected!.PreviousInline is not null;
        _right.IsEnabled = present && _selected!.NextInline is not null;
        _remove.IsEnabled = present;
    }

    private static Button Tool(string caption, string description)
    {
        var button = new Button { Content = LocalizationService.Get(caption), Margin = new Thickness(0, 0, 5, 0),
            MinHeight = 30, Padding = new Thickness(8, 3, 8, 3), ToolTip = LocalizationService.Get(description) };
        button.SetResourceReference(StyleProperty, "FuseButton");
        AutomationProperties.SetName(button, LocalizationService.Get(description)); return button;
    }
}
