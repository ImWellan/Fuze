using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Resources;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using FusePlayer.Services;

namespace FusePlayer;

internal sealed class OnlineSubtitleDialog : Window
{
    private sealed record SubtitleRow(OnlineSubtitle Subtitle, string Label);
    private static readonly ResourceManager Resources = new("FusePlayer.Resources.Strings", typeof(OnlineSubtitleDialog).Assembly);
    internal static string Text(string key) =>
        Resources.GetString("OnlineSubtitles." + key, LocalizationService.CurrentCulture) ?? key;

    private readonly TextBox _query = new() { MaxLength = 160, MinWidth = 160, Padding = new Thickness(7) };
    private readonly ComboBox _language = new() { MinWidth = 120, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly ListBox _results = new() { DisplayMemberPath = nameof(SubtitleRow.Label) };
    private readonly TextBox _user = new() { Width = 155, MaxLength = 120, Padding = new Thickness(6) };
    private readonly PasswordBox _password = new() { Width = 155, MaxLength = 256, Padding = new Thickness(6) };
    private readonly WrapPanel _credentials = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 4, 0, 4) };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _quota = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 0) };
    private readonly Button _search, _try, _restore, _save, _connection, _login;
    private readonly Func<bool> _valid;
    private readonly Func<SubtitleProviderSession?> _account;
    private readonly Action<SubtitleProviderSession?> _setAccount;
    private readonly Func<int, bool> _cached;
    private readonly Func<OnlineSubtitle, byte[]?, CancellationToken, Task<bool>> _preview;
    private readonly Func<bool> _revert;
    private readonly Func<string?> _keep;
    private readonly Func<bool> _hasTrial;
    private readonly SubtitleLookup _lookup;
    private readonly string _mediaPath;
    private readonly string _languagePath;
    private CancellationTokenSource? _operation;
    private bool _closed;
    private int? _remaining;

    internal OnlineSubtitleDialog(SubtitleLookup lookup, string mediaPath, string profileDirectory,
        Func<bool> valid, Func<SubtitleProviderSession?> account, Action<SubtitleProviderSession?> setAccount,
        Func<int, bool> cached, Func<OnlineSubtitle, byte[]?, CancellationToken, Task<bool>> preview,
        Func<bool> revert, Func<string?> keep, Func<bool> hasTrial)
    {
        _valid = valid; _account = account; _setAccount = setAccount;
        _cached = cached; _preview = preview; _revert = revert; _keep = keep; _hasTrial = hasTrial;
        _lookup = lookup; _mediaPath = mediaPath;
        _languagePath = Path.Combine(profileDirectory, "online-subtitle-language.txt");

        Width = 660; Height = 485; MinWidth = 380; MinHeight = 340;
        Title = Text("Title"); ShowInTaskbar = false; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
        FontFamily = new FontFamily("Segoe UI");
        SetResourceReference(ForegroundProperty, "InkBrush");
#if !FUZE_LITE_PLAYER
        SecondaryWindowService.SetManaged(this, true);
        SecondaryWindowService.SetAdaptiveContent(this, true);
#endif
        var frame = new Border { CornerRadius = new(12), BorderThickness = new(1), ClipToBounds = true };
        frame.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        frame.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        Content = frame;
        var grid = new Grid();
        foreach (var height in new[] { GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto })
            grid.RowDefinitions.Add(new RowDefinition { Height = height });
        frame.Child = grid;

        var header = new DockPanel { Background = Brushes.Transparent, Margin = new Thickness(14, 7, 8, 0) };
        var close = ButtonFor("Close", (_, _) => Close());
        DockPanel.SetDock(close, Dock.Right); header.Children.Add(close);
        header.Children.Add(new TextBlock { Text = Title, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, FontSize = 16 });
        header.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed && !close.IsMouseOver) DragMove(); };
        grid.Children.Add(header);

        var filters = new StackPanel { Margin = new Thickness(14, 7, 14, 8) };
        Grid.SetRow(filters, 1); grid.Children.Add(filters);
        filters.Children.Add(new TextBlock { Text = Text("SearchFor") });
        var searchRow = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 4, 0, 0) };
        _search = ButtonFor("Search", async (_, _) => await SearchAsync());
        DockPanel.SetDock(_search, Dock.Right); searchRow.Children.Add(_search);
        foreach (var key in new[] { "French", "English", "Both" }) _language.Items.Add(Text(key));
        _language.SelectedIndex = ReadLanguage();
        _language.Margin = new Thickness(7, 0, 0, 0);
        AutomationProperties.SetName(_language, Text("Language"));
        DockPanel.SetDock(_language, Dock.Right); searchRow.Children.Add(_language);
        _query.Text = lookup.Title.Length <= _query.MaxLength ? lookup.Title : lookup.Title[.._query.MaxLength];
        AutomationProperties.SetName(_query, Text("SearchFor"));
        searchRow.Children.Add(_query);
        filters.Children.Add(searchRow);
        _query.KeyDown += async (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; await SearchAsync(); } };
        _language.SelectionChanged += (_, _) =>
        {
            SaveLanguage();
            _results.ItemsSource = null;
            RefreshActions();
        };

        _connection = ButtonFor("Connect", (_, _) => ToggleCredentials());
        var accountRow = new WrapPanel { Margin = new Thickness(0, 5, 0, 0) };
        accountRow.Children.Add(new TextBlock { Text = "OpenSubtitles.com", VerticalAlignment = VerticalAlignment.Center });
        accountRow.Children.Add(_connection);
        filters.Children.Add(accountRow);
        _credentials.Children.Add(new TextBlock { Text = Text("User"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0,0,4,0) });
        _credentials.Children.Add(_user);
        _credentials.Children.Add(new TextBlock { Text = Text("Password"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8,0,4,0) });
        _credentials.Children.Add(_password);
        _login = ButtonFor("Login", async (_, _) => await LoginAsync());
        _credentials.Children.Add(_login);
        filters.Children.Add(_credentials);
        _password.KeyDown += async (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; await LoginAsync(); } };

        _results.Margin = new Thickness(14, 0, 14, 0);
        _results.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        _results.SetResourceReference(ForegroundProperty, "InkBrush");
        _results.SetResourceReference(BorderBrushProperty, "BorderBrush");
        _results.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
        _results.SelectionChanged += (_, _) => RefreshActions();
        _results.MouseDoubleClick += async (_, _) => { if (_try.IsEnabled) await TrySelectedAsync(); };
        Grid.SetRow(_results, 2); grid.Children.Add(_results);

        var footer = new StackPanel { Margin = new Thickness(14, 7, 14, 12) };
        footer.Children.Add(_status);
        footer.Children.Add(_quota);
        _try = ButtonFor("Try", async (_, _) => await TrySelectedAsync());
        _restore = ButtonFor("Restore", (_, _) => { if (_valid() && _revert()) Status("Restored"); RefreshActions(); });
        _save = ButtonFor("Keep", (_, _) =>
        {
            if (!_valid()) return;
            var saved = _keep();
            if (saved is null) Status("SaveFailed");
            else _status.Text = string.Format(LocalizationService.CurrentCulture, Text("Saved"), saved);
        });
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        actions.Children.Add(_restore); actions.Children.Add(_save); actions.Children.Add(_try);
        footer.Children.Add(actions);
        Grid.SetRow(footer, 3); grid.Children.Add(footer);
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };
        Closed += (_, _) => { _closed = true; _operation?.Cancel(); _password.Clear(); };
        Status(OpenSubtitlesClient.IsConfigured ? "Ready" : "KeyMissing");
        RefreshActions();
    }

    private static Button ButtonFor(string key, RoutedEventHandler click)
    {
        var button = new Button { Content = Text(key), Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(9, 4, 9, 4) };
        button.SetResourceReference(StyleProperty, "TextButton");
        button.Click += click;
        return button;
    }

    private void RefreshActions()
    {
        var idle = _operation is null;
        var configured = OpenSubtitlesClient.IsConfigured;
        _search.IsEnabled = configured && idle;
        _query.IsEnabled = idle;
        _language.IsEnabled = idle;
        _connection.IsEnabled = configured && idle;
        _connection.Content = Text(_account() is null ? "Connect" : "Disconnect");
        _login.IsEnabled = configured && idle;
        _try.IsEnabled = idle && _results.SelectedItem is SubtitleRow;
        var trial = idle && _hasTrial();
        _restore.IsEnabled = trial;
        _save.IsEnabled = trial;
        _quota.Text = _remaining is int remaining
            ? string.Format(LocalizationService.CurrentCulture, Text("Remaining"), remaining)
            : Text(_account() is null ? "Anonymous" : "Connected");
    }

    private async Task SearchAsync()
    {
        var title = _query.Text.Trim();
        if (title.Length == 0 || title.Contains('/') || title.Contains('\\') || title.Any(char.IsControl))
        { Status("CheckTitle"); return; }
        await RunAsync("Searching", async ct =>
        {
            _results.ItemsSource = null;
            var langs = _language.SelectedIndex switch { 1 => "en", 2 => "en,fr", _ => "fr" };
            var edited = !string.Equals(title, _lookup.Title, StringComparison.OrdinalIgnoreCase);
            var query = edited ? _lookup with { Title = title, TmdbId = null } : _lookup;
            var items = await OpenSubtitlesClient.SearchAsync(query, edited ? null : _mediaPath, langs, _account(), ct);
            if (!_valid() || _closed || ct.IsCancellationRequested) return;
            _results.ItemsSource = items.Select(item => new SubtitleRow(item,
                $"{Text(item.Language == "fr" ? "French" : "English")} · {Text(item.Exact ? "Exact" : "CheckVersion")}\n{item.Release}")).ToArray();
            if (items.Length > 0) _results.SelectedIndex = 0;
            Status(items.Length == 0 ? "NoResults" : "ChooseResult");
        });
    }

    private async Task TrySelectedAsync()
    {
        if (_results.SelectedItem is not SubtitleRow row) return;
        await RunAsync("Downloading", async ct =>
        {
            byte[]? bytes = null;
            if (!_cached(row.Subtitle.Id))
            {
                var download = await OpenSubtitlesClient.DownloadAsync(row.Subtitle.Id, _account(), ct);
                _remaining = download.Remaining;
                bytes = download.Content;
            }
            if (_closed || !_valid() || ct.IsCancellationRequested) return;
            Status(await _preview(row.Subtitle, bytes, ct) ? "Preview" : "LoadFailed");
        });
    }

    private void ToggleCredentials()
    {
        if (_account() is not null)
        {
            _setAccount(null); _remaining = null; Status("Ready"); RefreshActions();
        }
        else
        {
            _credentials.Visibility = _credentials.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            if (_credentials.Visibility == Visibility.Visible) _user.Focus();
            else _password.Clear();
        }
    }

    private async Task LoginAsync()
    {
        if (_operation is not null) return;
        var user = _user.Text.Trim();
        var password = _password.Password;
        _password.Clear();
        if (user.Length == 0 || password.Length == 0) { Status("EnterCredentials"); return; }
        await RunAsync("Connecting", async ct =>
        {
            var account = await OpenSubtitlesClient.LoginAsync(user, password, ct);
            if (_closed || !_valid() || ct.IsCancellationRequested) return;
            _setAccount(account); _remaining = null; _credentials.Visibility = Visibility.Collapsed; Status("Connected");
        });
    }

    private async Task RunAsync(string busy, Func<CancellationToken, Task> action)
    {
        if (_operation is not null || _closed || !_valid()) return;
        if (!OpenSubtitlesClient.IsConfigured) { Status("KeyMissing"); return; }
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        _operation = cancellation;
        Status(busy); RefreshActions();
        try { await action(cancellation.Token); }
        catch (SubtitleProviderException error)
        {
            if (error.Key == "Quota") _remaining = 0;
            if (error.Key == "LoginExpired") { _setAccount(null); _remaining = null; }
            if (!_closed) Status(error.Key);
        }
        catch (OperationCanceledException) { if (!_closed) Status("Unavailable"); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or HttpRequestException or
            JsonException or DecoderFallbackException or InvalidOperationException or FormatException)
        { if (!_closed) Status("Unavailable"); }
        finally
        {
            _operation = null;
            if (!_closed) RefreshActions();
        }
    }

    private void Status(string key) { if (!_closed) _status.Text = Text(key); }

    private int ReadLanguage()
    {
        try
        {
            return File.ReadAllText(_languagePath).Trim() switch { "en" => 1, "en,fr" => 2, "fr" => 0, _ => DefaultLanguage };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return DefaultLanguage; }
    }

    private static int DefaultLanguage => LocalizationService.CurrentLanguage == "fr" ? 0 : 1;

    private void SaveLanguage()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_languagePath)!);
            File.WriteAllText(_languagePath, _language.SelectedIndex switch { 1 => "en", 2 => "en,fr", _ => "fr" });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
