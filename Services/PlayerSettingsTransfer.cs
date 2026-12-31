using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using FusePlayer.Models;

namespace FusePlayer.Services;

/// <summary>Symmetric, opt-in schema for settings that have a counterpart in both editions.</summary>
internal static class PlayerSettingsTransfer
{
    private const string Format = "Fuze.PlayerSettings";
    private const int FormatVersion = 1;
    private const int MaximumBytes = 32 * 1024 * 1024;

    // Explicit opt-in keeps a new or machine-specific setting out of transfers
    // until its counterpart and semantics in both editions have been verified.
    private static readonly string[] Fields =
    [
        nameof(PlayerSession.TopmostBehavior), nameof(PlayerSession.DisablePlayerToolTips), nameof(PlayerSession.ShowControlsOnJump),
        nameof(PlayerSession.UseNormalControlsDelayForSeek), nameof(PlayerSession.SeekControlsAutoHideDelayMilliseconds), nameof(PlayerSession.AlwaysPrioritizeForcedSubtitles),
        nameof(PlayerSession.SubtitleAutoAlignmentEnabled), nameof(PlayerSession.AudioAutoAlignmentEnabled), nameof(PlayerSession.PreferredForcedSubtitleProfile),
        nameof(PlayerSession.VideoZoom), nameof(PlayerSession.VideoAspectRatio), nameof(PlayerSession.Volume),
        nameof(PlayerSession.ResetVolumeOnStartup), nameof(PlayerSession.StartupVolume), nameof(PlayerSession.RewindSeconds),
        nameof(PlayerSession.ForwardSeconds), nameof(PlayerSession.PrioritizeChapters), nameof(PlayerSession.PlayNextMediaAutomatically),
        nameof(PlayerSession.EnhancedPlaybackEnabled), nameof(PlayerSession.EnhancedFolderAdvanceEnabled), nameof(PlayerSession.EnhancedFolderShowNameEnabled),
        nameof(PlayerSession.ShowEnhancedUpcomingInPlaylist), nameof(PlayerSession.ShowEnhancedNextFolderInPlaylist), nameof(PlayerSession.ResumePlayback),
        nameof(PlayerSession.ResumePromptStartSkipPercent), nameof(PlayerSession.ResumePromptEndSkipPercent), nameof(PlayerSession.AutoPlayOnOpen),
        nameof(PlayerSession.ConfirmClose), nameof(PlayerSession.PreventSleepDuringPlayback), nameof(PlayerSession.RememberMediaSettings),
        nameof(PlayerSession.RecentMediaRetentionDays), nameof(PlayerSession.RecentMediaFolderDepth), nameof(PlayerSession.PlaylistFolderDepth),
        nameof(PlayerSession.ShufflePlayback), nameof(PlayerSession.RepeatPlayback), nameof(PlayerSession.RepeatPlaylist),
        nameof(PlayerSession.HardwareDecoding), nameof(PlayerSession.Deinterlacing), nameof(PlayerSession.HdrMode),
        nameof(PlayerSession.BufferingEnabled), nameof(PlayerSession.KeepLibraryHardDrivesActive), nameof(PlayerSession.AudioNormalization),
        nameof(PlayerSession.AutoSwitchAudioDevice), nameof(PlayerSession.AdaptiveAudioModeEnabled), nameof(PlayerSession.PreferSdhSubtitles),
        nameof(PlayerSession.ShowScreenshotButton), nameof(PlayerSession.AdaptiveInterfaceScale), nameof(PlayerSession.AutoHideCursor),
        nameof(PlayerSession.CursorAutoHideDelayMilliseconds), nameof(PlayerSession.ShowOsd), nameof(PlayerSession.InterfaceLanguage),
        nameof(PlayerSession.DisableToolTips), nameof(PlayerSession.ShowChapterNameInSeekPreview), nameof(PlayerSession.TogglePlaybackOnSingleClick),
        nameof(PlayerSession.ToggleFullscreenOnDoubleClick), nameof(PlayerSession.DiscordActivityEnabled), nameof(PlayerSession.DiagnosticLoggingEnabled),
        nameof(PlayerSession.TopBarAutoHideDelayMilliseconds), nameof(PlayerSession.BottomBarAutoHideDelayMilliseconds), nameof(PlayerSession.PlaylistScrollSpeed),
        nameof(PlayerSession.AutoCompactMissingBottomBarItems), nameof(PlayerSession.VolumeControlStyle), nameof(PlayerSession.VolumePopupHideDelayMilliseconds),
        nameof(PlayerSession.VolumeIndicatorHideDelayMilliseconds), nameof(PlayerSession.HideInterfaceOnVideoStart), nameof(PlayerSession.ShowSynchronizationButton),
        nameof(PlayerSession.ShowShuffleButton), nameof(PlayerSession.ShowRepeatButton), nameof(PlayerSession.ShowSpeedButton),
        nameof(PlayerSession.ShowPlaylistButton), nameof(PlayerSession.ShowVideoPanButton), nameof(PlayerSession.ShowAdditionalMediaInformation),
        nameof(PlayerSession.StartVideoFullscreen), nameof(PlayerSession.VideoOutput), nameof(PlayerSession.CustomZoomPercent),
        nameof(PlayerSession.CustomAspectRatio), nameof(PlayerSession.ScreenshotFolderName), nameof(PlayerSession.ScreenshotFormat),
        nameof(PlayerSession.ScreenshotAffixMode), nameof(PlayerSession.ScreenshotAffixText), nameof(PlayerSession.ScreenshotSequentialNumbering),
        nameof(PlayerSession.CopyScreenshotsToClipboard), nameof(PlayerSession.MouseWheelTimelineEnabled), nameof(PlayerSession.MouseWheelVolumeEnabled),
        nameof(PlayerSession.CenterWheelVolumeEnabled), nameof(PlayerSession.CenterWheelTimelineEnabled), nameof(PlayerSession.MouseWheelAudioTracksEnabled),
        nameof(PlayerSession.MouseWheelSubtitleTracksEnabled), nameof(PlayerSession.IgnoreKeyboardVolumeButtons), nameof(PlayerSession.AudioOutputMode),
        nameof(PlayerSession.AudioTreatmentMode), nameof(PlayerSession.AudioPassthrough), nameof(PlayerSession.AudioExclusive),
        nameof(PlayerSession.DisableAudioByDefault), nameof(PlayerSession.AutoSelectPreferredAudio), nameof(PlayerSession.PreferredAudioProfile),
        nameof(PlayerSession.PreferredAudioTitlePriorities), nameof(PlayerSession.DefaultAudioDelayMilliseconds), nameof(PlayerSession.StartupTitleOverlayEnabled),
        nameof(PlayerSession.PreferOriginalTitleForStartup), nameof(PlayerSession.StartupTitlePosition), nameof(PlayerSession.StartupTitleDelayMilliseconds),
        nameof(PlayerSession.StartupTitleDurationMilliseconds), nameof(PlayerSession.StartupTitleFont), nameof(PlayerSession.StartupTitleFontSize),
        nameof(PlayerSession.StartupTitleTextColor), nameof(PlayerSession.StartupTitleBorderColor), nameof(PlayerSession.StartupTitleBorderSize),
        nameof(PlayerSession.StartupTitleShadow), nameof(PlayerSession.StartupTitleMarginX), nameof(PlayerSession.StartupTitleMarginY),
        nameof(PlayerSession.StartupTitleScaleWithWindow), nameof(PlayerSession.AutoSelectPreferredSubtitle), nameof(PlayerSession.AutoLoadExternalSubtitles),
        nameof(PlayerSession.PreferredSubtitleProfile), nameof(PlayerSession.PreferredSubtitleTitlePriorities), nameof(PlayerSession.DisableSubtitlesByDefault),
        nameof(PlayerSession.SubtitleEncoding), nameof(PlayerSession.SubtitleFont), nameof(PlayerSession.SubtitleFontSize),
        nameof(PlayerSession.SubtitleTextColor), nameof(PlayerSession.SubtitleBorderColor), nameof(PlayerSession.SubtitleBorderSize),
        nameof(PlayerSession.SubtitleShadow), nameof(PlayerSession.SubtitleForcePosition), nameof(PlayerSession.SubtitlePosition),
        nameof(PlayerSession.SubtitleMarginX), nameof(PlayerSession.SubtitleMarginY), nameof(PlayerSession.SubtitleScaleWithWindow),
    ];

    private static readonly PropertyInfo[] Properties = Fields.Select(name =>
        typeof(PlayerSession).GetProperty(name)!).ToArray();
    private static readonly HashSet<string> ShortcutIds = ShortcutCatalog.Definitions
        .Select(definition => definition.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private sealed record PortableSkipper(bool? DetectAudio, bool? DetectChapters,
        bool? SkipIntro, bool? SkipRecap, bool? SkipCredits, IReadOnlyList<ChapterSkipName>? Names,
        bool? DoubleCredits = null);

    internal static JsonObject CreateExport(PlayerSession session, JsonSerializerOptions options)
    {
        var settings = new JsonObject();
        foreach (var property in Properties)
            settings[property.Name] = JsonSerializer.SerializeToNode(property.GetValue(session),
                property.PropertyType, options);

        settings["KeyboardShortcuts"] = JsonSerializer.SerializeToNode(
            session.KeyboardShortcuts?.Where(entry => ShortcutIds.Contains(entry.Key))
                .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.OrdinalIgnoreCase),
            options);
        settings["BottomBarLayoutPresets"] = JsonSerializer.SerializeToNode(
            session.BottomBarLayoutPresets?.Where(preset => !preset.IsBuiltIn).ToArray(), options);
        settings["ActiveBottomBarLayoutPreset"] = session.ActiveBottomBarLayoutPreset;
#if FUZE_LITE_PLAYER
        settings["Accent"] = session.LiteAccent;
        var skipper = session.LiteSkipper ?? new();
        var portable = new PortableSkipper(skipper.DetectAudio, skipper.DetectChapters,
            skipper.SkipIntro, skipper.SkipRecap, skipper.SkipCredits,
            (skipper.Names ?? ChapterSkipVocabulary.Defaults.ToList()).Where(IsSharedChapterName).ToArray(),
            skipper.DoubleCredits);
#else
        settings["Accent"] = session.Theme?.Effective.Accent;
        var skipper = session.ChapterSkip ?? new();
        var portable = new PortableSkipper(skipper.DetectByAudio ?? false, skipper.DetectByChapters ?? true,
            skipper.Global?.SkipIntro ?? false, skipper.Global?.SkipRecap ?? false,
            skipper.Global?.SkipCredits ?? false,
            skipper.EffectiveNames(null).Values.Where(IsSharedChapterName).ToArray(), skipper.DoubleCredits ?? false);
#endif
        settings["Skipper"] = JsonSerializer.SerializeToNode(portable, options);
        return new JsonObject { ["Format"] = Format, ["Version"] = FormatVersion, ["Settings"] = settings };
    }

    internal static bool TryRead(string path, PlayerSession destination, JsonSerializerOptions options,
        out int importedCount)
    {
        importedCount = 0;
        try
        {
            using var input = File.OpenRead(path);
            if (input.Length is 0 or > MaximumBytes) return false;
            using var document = JsonDocument.Parse(input);
            var values = document.RootElement;
            if (values.ValueKind != JsonValueKind.Object) return false;
            if (values.TryGetProperty("Format", out var format))
            {
                if (format.ValueKind != JsonValueKind.String || format.GetString() != Format ||
                    !values.TryGetProperty("Version", out var version) || version.ValueKind != JsonValueKind.Number ||
                    !version.TryGetInt32(out var number) || number != FormatVersion ||
                    !values.TryGetProperty("Settings", out var envelope) || envelope.ValueKind != JsonValueKind.Object)
                    return false;
                values = envelope;
            }

            foreach (var property in Properties)
            {
                if (!values.TryGetProperty(property.Name, out var value) || value.ValueKind == JsonValueKind.Null)
                    continue;
                try
                {
                    var decoded = value.Deserialize(property.PropertyType, options);
                    if (!IsUsable(decoded) ||
                        property.Name == nameof(PlayerSession.InterfaceLanguage) && decoded is not ("fr" or "en") ||
                        property.Name == nameof(PlayerSession.TopmostBehavior) && decoded is not ("never" or "playback" or "selective" or "always"))
                        continue;
                    property.SetValue(destination, decoded);
                    importedCount++;
                }
                catch (JsonException) { } // A malformed setting must not discard good ones.
            }

            if (!TryString(values, "TopmostBehavior", out _) && ReadBoolean(values, "AlwaysOnTop") is { } topmost)
            {
                destination.TopmostBehavior = topmost ? "always" : "never";
                importedCount++;
            }
            if (ReadBoolean(values, "DisablePlayerToolTips") is null &&
                ReadBoolean(values, "DisableToolTips") is { } legacyTips)
            {
                destination.DisablePlayerToolTips = legacyTips;
                importedCount++;
            }
            importedCount += ApplyShortcuts(values, destination);
            importedCount += ApplyLayouts(values, destination, options);
            var accent = ReadAccent(values);
            if (accent is not null)
            {
#if FUZE_LITE_PLAYER
                destination.LiteAccent = accent;
#else
                destination.Theme = (destination.Theme ?? new()).WithAccent(accent);
#endif
                importedCount++;
            }
            if (ReadSkipper(values, options) is { } skipper)
            {
                ApplySkipper(destination, skipper);
                importedCount++;
            }
            return importedCount > 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                                      JsonException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static int ApplyShortcuts(JsonElement values, PlayerSession destination)
    {
        if (!values.TryGetProperty("KeyboardShortcuts", out var shortcuts) ||
            shortcuts.ValueKind != JsonValueKind.Object) return 0;
        var merged = new Dictionary<string, string>(destination.KeyboardShortcuts ?? [], StringComparer.OrdinalIgnoreCase);
        var count = 0;
        foreach (var shortcut in shortcuts.EnumerateObject())
        {
            if (!ShortcutIds.Contains(shortcut.Name) || shortcut.Value.ValueKind != JsonValueKind.String)
                continue;
            var binding = shortcut.Value.GetString()!;
            if (binding.Length > 128 || !string.IsNullOrWhiteSpace(binding) &&
                !ShortcutCatalog.TryDecode(binding, out _, out _)) continue;
            merged[shortcut.Name] = binding.Trim();
            count++;
        }
        if (count != 0) destination.KeyboardShortcuts = merged;
        return count;
    }

    private static int ApplyLayouts(JsonElement values, PlayerSession destination, JsonSerializerOptions options)
    {
        var layouts = (destination.BottomBarLayoutPresets ?? []).ToList();
        var count = 0;
        if (values.TryGetProperty("BottomBarLayoutPresets", out var presets) &&
            presets.ValueKind == JsonValueKind.Array && presets.GetArrayLength() <= 128)
        {
            foreach (var entry in presets.EnumerateArray())
            {
                try
                {
                    if (!TryString(entry, "Name", out var name) || string.IsNullOrWhiteSpace(name) || name.Length > 512 ||
                        ReadBoolean(entry, "IsBuiltIn") == true) continue;
                    var index = layouts.FindIndex(local =>
                        string.Equals(local.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (index >= 0 && layouts[index].IsBuiltIn) continue;
                    var merged = index < 0 ? new JsonObject() :
                        JsonSerializer.SerializeToNode(layouts[index], options)!.AsObject();
                    foreach (var field in entry.EnumerateObject())
                        if (field.Value.ValueKind != JsonValueKind.Null)
                            merged[field.Name] = JsonNode.Parse(field.Value.GetRawText());
                    var preset = merged.Deserialize<BottomBarLayoutPresetData>(options);
                    if (preset is not { IsBuiltIn: false, Name: { Length: > 0 and <= 512 },
                        LeftItems: not null, CenterItems: not null, RightItems: not null, HorizontalPositions: not null } ||
                        string.IsNullOrWhiteSpace(preset.Name) || !IsUsable(preset.LeftItems) ||
                        !IsUsable(preset.CenterItems) || !IsUsable(preset.RightItems) ||
                        preset.HorizontalPositions.Count > 64 || !preset.HorizontalPositions.Values.All(double.IsFinite))
                        continue;
                    if (index >= 0) layouts[index] = preset;
                    else if (layouts.Count < 128) layouts.Add(preset);
                    else continue;
                    count++;
                }
                catch (JsonException) { }
            }
        }
        if (count != 0) destination.BottomBarLayoutPresets = layouts;
        if (TryString(values, "ActiveBottomBarLayoutPreset", out var active) &&
            layouts.Any(layout => string.Equals(layout.Name, active, StringComparison.OrdinalIgnoreCase)))
        {
            destination.ActiveBottomBarLayoutPreset = active;
            count++;
        }
        return count;
    }

    internal static bool IsAccent(string? value) =>
        value is { Length: 7 } && value[0] == '#' && value.Skip(1).All(char.IsAsciiHexDigit);

    private static string? ReadAccent(JsonElement values)
    {
        if ((TryString(values, "Accent", out var accent) || TryString(values, "LiteAccent", out accent)) &&
            IsAccent(accent)) return accent;
        if (!TryObject(values, "Theme", out var theme)) return null;
        if (TryObject(theme, "Effective", out var effective) &&
            TryString(effective, "Accent", out accent) && IsAccent(accent)) return accent;
        if (!theme.TryGetProperty("Selected", out var selected) || selected.ValueKind != JsonValueKind.Number ||
            !selected.TryGetInt32(out var preset)) return null;
        var key = preset switch { 0 => "Dark", 1 => "Oled", 2 => "Light", 3 => "HighContrast", 4 => "Custom", _ => null };
        if (key is null) return null;
        if (preset == 4 && TryObject(theme, "Custom", out var custom) &&
            TryString(custom, "Accent", out accent) && IsAccent(accent)) return accent;
        if (TryObject(theme, "PresetAccentOverrides", out var overrides) &&
            TryString(overrides, key, out accent) && IsAccent(accent)) return accent;
        return preset switch { 2 => "#B93D0B", 3 => "#FFD34E", 0 or 1 => "#FF7A45", _ => null };
    }

    private static PortableSkipper? ReadSkipper(JsonElement values, JsonSerializerOptions options)
    {
        JsonElement root, global;
        bool isLegacyFull;
        if (TryObject(values, "Skipper", out root) || TryObject(values, "LiteSkipper", out root))
        {
            global = root;
            isLegacyFull = false;
        }
        else if (TryObject(values, "ChapterSkip", out root))
        {
            TryObject(root, "Global", out global);
            isLegacyFull = true;
        }
        else return null;

        var audio = ReadBoolean(root, isLegacyFull ? "DetectByAudio" : "DetectAudio");
        var chapters = ReadBoolean(root, isLegacyFull ? "DetectByChapters" : "DetectChapters");
        var intro = ReadBoolean(global, "SkipIntro");
        var recap = ReadBoolean(global, "SkipRecap");
        var credits = ReadBoolean(global, "SkipCredits");
        var doubleCredits = ReadBoolean(root, "DoubleCredits");
        var names = ReadArray<ChapterSkipName>(global, "Names", options);
        if (names is { Count: > 0 } && !names.Any(IsSharedChapterName)) names = null;
        var removed = isLegacyFull ? ReadArray<string>(global, "RemovedNames", options) : null;
        if (isLegacyFull && (names is not null || removed is not null))
        {
            var effective = ChapterSkipVocabulary.Defaults.Where(IsSharedChapterName)
                .ToDictionary(name => name.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var name in removed ?? [])
                effective.Remove(ChapterSkipProfile.NormalizeName(name));
            foreach (var rule in (names ?? []).Where(IsSharedChapterName))
                effective[ChapterSkipProfile.NormalizeName(rule.Name)] = rule;
            names = [.. effective.Values];
        }

        if (audio is null && chapters is null && intro is null && recap is null && credits is null &&
            names is null && doubleCredits is null)
            return null;
        return new(audio, chapters, intro, recap, credits,
            names?.Where(IsSharedChapterName)
                .Select(name => name with { Name = ChapterSkipProfile.NormalizeName(name.Name) })
                .GroupBy(name => name.Name, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.Last()).ToArray(), doubleCredits);
    }

    private static void ApplySkipper(PlayerSession target, PortableSkipper source)
    {
#if FUZE_LITE_PLAYER
        var local = target.LiteSkipper ?? new();
        var protectedRules = (local.Names ?? ChapterSkipVocabulary.Defaults.ToList())
            .Where(name => name.Kind == ChapterSkipKind.ProtectedScene).ToArray();
        target.LiteSkipper = new LiteSkipperSettings
        {
            DetectAudio = source.DetectAudio ?? local.DetectAudio,
            DetectChapters = source.DetectChapters ?? local.DetectChapters,
            DoubleCredits = source.DoubleCredits ?? local.DoubleCredits,
            SkipIntro = source.SkipIntro ?? local.SkipIntro,
            SkipRecap = source.SkipRecap ?? local.SkipRecap,
            SkipCredits = source.SkipCredits ?? local.SkipCredits,
            Names = source.Names is null ? local.Names :
                [.. source.Names.Where(rule => !protectedRules.Any(protectedRule =>
                    StringComparer.OrdinalIgnoreCase.Equals(rule.Name, protectedRule.Name))), .. protectedRules],
            Marks = local.Marks
        };
#else
        var local = target.ChapterSkip ?? new();
        var global = local.Global ?? new();
        var names = global.Names;
        var removed = global.RemovedNames;
        if (source.Names is not null)
        {
            var protectedRules = local.EffectiveNames(null).Values
                .Concat(ChapterSkipVocabulary.Defaults).Where(name => name.Kind == ChapterSkipKind.ProtectedScene)
                .Select(rule => rule.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var rules = source.Names.Where(rule => !protectedRules.Contains(rule.Name)).ToArray();
            var retained = rules.Select(rule => rule.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            names = [.. rules, .. (global.Names ?? []).Where(name => name.Kind == ChapterSkipKind.ProtectedScene)];
            removed = [.. (global.RemovedNames ?? []).Where(protectedRules.Contains),
                .. ChapterSkipVocabulary.Defaults.Where(rule => !protectedRules.Contains(rule.Name) &&
                    !retained.Contains(rule.Name)).Select(rule => rule.Name)];
        }
        target.ChapterSkip = local with
        {
            DetectByAudio = source.DetectAudio ?? local.DetectByAudio,
            DetectByChapters = source.DetectChapters ?? local.DetectByChapters,
            DoubleCredits = source.DoubleCredits ?? local.DoubleCredits,
            Global = global with
            {
                SkipIntro = source.SkipIntro ?? global.SkipIntro,
                SkipRecap = source.SkipRecap ?? global.SkipRecap,
                SkipCredits = source.SkipCredits ?? global.SkipCredits,
                Names = names,
                RemovedNames = removed
            }
        };
#endif
    }

    private static bool IsSharedChapterName(ChapterSkipName? name) =>
        name is not null && name.Kind is (ChapterSkipKind.Intro or ChapterSkipKind.Recap or ChapterSkipKind.Credits) &&
        ChapterSkipProfile.NormalizeName(name.Name).Length is > 0 and <= 120;

    private static List<T>? ReadArray<T>(JsonElement root, string key, JsonSerializerOptions options)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(key, out var array) ||
            array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > 256) return null;
        try { return array.Deserialize<List<T>>(options); }
        catch (JsonException) { return null; }
    }

    private static bool TryObject(JsonElement root, string key, out JsonElement value)
    {
        value = default;
        return root.ValueKind == JsonValueKind.Object && root.TryGetProperty(key, out value) &&
            value.ValueKind == JsonValueKind.Object;
    }

    private static bool TryString(JsonElement root, string key, out string text)
    {
        text = string.Empty;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(key, out var value) ||
            value.ValueKind != JsonValueKind.String) return false;
        text = value.GetString()!;
        return true;
    }

    private static bool? ReadBoolean(JsonElement root, string key) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(key, out var value) &&
        value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;

    private static bool IsUsable(object? value) => value switch
    {
        null => false,
        string text => text.Length <= 4096,
        List<string> list => list.Count <= 256 && list.All(text => text is { Length: <= 512 }),
        double number => double.IsFinite(number),
        _ => true
    };
}
