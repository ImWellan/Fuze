using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FusePlayer.Services;
using FusePlayer.Dialogs;
using FusePlayer.Models;

namespace FusePlayer;

public partial class MainWindow
{
    private sealed record TypedSkipperSnapshot(TypedSkipperStamp Stamp, Dictionary<SkipperMarkKind, TypedSkipperMark> Marks,
        Dictionary<SkipperMarkKind, TypedSkipperReference> References);

    private SkipperTypedMarks? _typedSkipperStore;
    private TypedSkipperFile? _typedSkipperFile;
    private TypedSkipperStamp? _typedSkipperStamp;
    private CancellationTokenSource? _typedSkipperLifetime;
    private Dictionary<SkipperMarkKind, TypedSkipperMark> _typedSkipperMarks = [];
    private readonly Dictionary<SkipperMarkKind, long> _typedSkipperDrafts = [];
    private readonly Dictionary<SkipperMarkKind, SkipperRange> _typedSkipperMatches = [];
    private bool _typedSkipperBusy, _typedSkipperLoading;

    private static string MarkText(string fr, string en) => LocalizationService.CurrentLanguage == "fr" ? fr : en;
    private static string MarkLabel(SkipperMarkKind kind) => kind switch
    {
        SkipperMarkKind.Intro => MarkText("Intro", "Intro"),
        SkipperMarkKind.Recap => MarkText("Récapitulatif", "Recap"),
        SkipperMarkKind.Credits => MarkText("Générique de fin", "End credits"),
        SkipperMarkKind.SecondCredits => MarkText("Deuxième générique", "Second credits"),
        _ => MarkText("Scène bonus à protéger", "Protect a bonus scene")
    };

#if FUZE_LITE_PLAYER
    private static string TypedSkipperDirectory => SessionStore.ProfileDirectory;
    private void InvalidateTypedSkipperPlan() => _liteRangesDirty = true;
    private bool MarkAudioEnabled => _liteSkipper.DetectAudio;
    private void EnsureTypedSkipperForCurrent()
    {
        if (_typedSkipperFile is not null || _isClosing || !_playbackRestartedForCurrentMedia ||
            _mediaPlayer.Length <= 0 || _mediaPlayer.VideoTrackCount <= 0 ||
            _currentMedia?.Location is not { } path || !Path.IsPathFullyQualified(path)) return;
        _ = BeginTypedSkipperAsync(new(path, path, LiteAudioIntro.ReferenceSeason(path)), _mediaPlayer.Length);
    }
#else
    private static string TypedSkipperDirectory => StorageRootService.ConfigRoot;
    private void InvalidateTypedSkipperPlan() => InvalidateChapterSkipPlan();
    private bool MarkAudioEnabled => _chapterSkip.DetectByAudio == true;
    private void EnsureTypedSkipperForCurrent()
    {
        if (_typedSkipperFile is not null || CurrentSkipperBinding() is not { } binding) return;
        _ = BeginTypedSkipperAsync(new(binding.File.Key, binding.File.Path, binding.File.Season), binding.Length);
    }
#endif

    private void ResetTypedSkipper()
    {
        var lifetime = _typedSkipperLifetime;
        _typedSkipperLifetime = null;
        lifetime?.Cancel();
        lifetime?.Dispose();
        _typedSkipperFile = null;
        _typedSkipperStamp = null;
        _typedSkipperDrafts.Clear();
        _typedSkipperMarks = [];
        _typedSkipperMatches.Clear();
        _typedSkipperLoading = _typedSkipperBusy = false;
    }

    private async Task BeginTypedSkipperAsync(TypedSkipperFile file, long length)
    {
        _typedSkipperFile = file;
        _typedSkipperLoading = true;
        var lifetime = _typedSkipperLifetime = new CancellationTokenSource();
        var token = lifetime.Token;
        var store = _typedSkipperStore ??= new(TypedSkipperDirectory);
        try
        {
            var loaded = await Task.Run(() =>
            {
                if (file.ReadStamp() is not { } stamp) return null;
                var (marks, references) = store.Read(file, stamp);
                return new TypedSkipperSnapshot(stamp, marks, references);
            }, token);
            if (!TypedSkipperIsCurrent(file) || loaded is null) return;
            _typedSkipperStamp = loaded.Stamp;
            _typedSkipperMarks = loaded.Marks;
            _typedSkipperLoading = false;
            InvalidateTypedSkipperPlan();
            foreach (var (kind, reference) in loaded.References.OrderBy(pair => pair.Key != SkipperMarkKind.ProtectedScene))
            {
                if (!MarkAudioEnabled || _typedSkipperMarks.ContainsKey(kind)) continue;
                SkipperRange? match;
                try
                {
                    match = await Task.Run(async () =>
                    {
                        var range = await SkipperAudio.MatchTypedMarkAsync(file.Path, length, kind, reference, token).ConfigureAwait(false);
                        return file.ReadStamp() == loaded.Stamp ? range : null;
                    }, token);
                }
                catch (Exception error) when (TypedSkipperIoError(error)) { continue; }
                if (!TypedSkipperIsCurrent(file)) return;
                if (!_typedSkipperMarks.ContainsKey(kind) && match is not null && SkipperTypedMarks.IsValid(kind, match, length))
                {
                    _typedSkipperMatches[kind] = match;
                    InvalidateTypedSkipperPlan();
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (TypedSkipperIoError(error))
        {
            if (TypedSkipperIsCurrent(file))
                ShowToast(MarkText("Les repères Skipper n’ont pas pu être lus.", "Skipper markers could not be read."));
        }
        finally
        {
            if (TypedSkipperIsCurrent(file))
            {
                _typedSkipperLoading = false;
                InvalidateTypedSkipperPlan();
            }
        }
    }

    private bool TypedSkipperIsCurrent(TypedSkipperFile file) => !_isClosing && ReferenceEquals(_typedSkipperFile, file);
    private SkipperRange? GetTypedSkipperRange(SkipperMarkKind kind, long length)
    {
        var range = _typedSkipperMarks.TryGetValue(kind, out var mark) ? mark.Range :
            MarkAudioEnabled ? _typedSkipperMatches.GetValueOrDefault(kind) : null;
        return range is not null && SkipperTypedMarks.IsValid(kind, range, length) ? range : null;
    }

    private bool TypedSkipperProtects(long start, long end, long length) =>
        GetTypedSkipperRange(SkipperMarkKind.ProtectedScene, length) is { } protection &&
        start < protection.End && protection.Start < end;

    private (SkipperRange? Recap, SkipperRange[] Credits) PlanTypedSkipperMarks(long length, bool skipRecap, bool skipCredits,
        bool chapterMapReady, IReadOnlyDictionary<string, ChapterSkipName> aliases)
    {
        if (!chapterMapReady) return (null, []);
        var recap = skipRecap ? Accept(SkipperMarkKind.Recap, ChapterSkipKind.Recap) : null;
        var credits = skipCredits
            ? new[] { Accept(SkipperMarkKind.Credits, ChapterSkipKind.Credits),
                      Accept(SkipperMarkKind.SecondCredits, ChapterSkipKind.Credits) }.OfType<SkipperRange>().Distinct().ToArray()
            : [];
        return (recap, credits);

        SkipperRange? Accept(SkipperMarkKind kind, ChapterSkipKind chapterKind)
        {
            if (EndBeforeNaturalEof(GetTypedSkipperRange(kind, length), length) is not { } range ||
                TypedSkipperProtects(range.Start, range.End, length)) return null;
            for (var i = 0; i < _chapterMarkers.Count; ++i)
            {
                var marker = _chapterMarkers[i];
                if (marker.TimeOffset >= range.End) break;
                var end = i + 1 < _chapterMarkers.Count ? _chapterMarkers[i + 1].TimeOffset : length;
                if (end <= range.Start) continue;
                var name = ChapterSkipProfile.NormalizeName(marker.Name);
                if (ChapterSkipVocabulary.IsDefaultProtectedName(name) ||
                    aliases.TryGetValue(name, out var rule) &&
                    (!rule.Enabled || rule.Kind != chapterKind))
                    return null;
            }
            return range;
        }
    }

    private static SkipperRange? EndBeforeNaturalEof(SkipperRange? range, long length)
    {
        if (range is null) return null;
        var end = Math.Min(range.End, length - SkipperAudio.CreditsEofMarginMs);
        return end - range.Start >= 500 ? range with { End = end } : null;
    }

    private MenuItem AddTypedSkipperGroup(ContextMenu menu, Action? settings = null)
    {
        EnsureTypedSkipperForCurrent();
        var group = new MenuItem { Header = MarkText("Marquage Skipper", "Skipper markers") };
        group.SetResourceReference(ItemsControl.ItemContainerStyleProperty, "FuzeContextMenuItemStyle");
        menu.Items.Add(group);
        var file = _typedSkipperFile;
#if !FUZE_LITE_PLAYER
        if (CurrentSkipperBinding() is { } binding) AddLegacyIntroMarking(group, binding);
#endif
        if (file is not null)
        {
            foreach (var kind in Enum.GetValues<SkipperMarkKind>())
            {
#if !FUZE_LITE_PLAYER
                if (kind == SkipperMarkKind.Intro) continue;
#endif
                AddTypedSkipperCategory(group, file, kind);
            }
        }
        if (settings is not null)
        {
            if (group.Items.Count > 0) group.Items.Add(CreateFuzeContextMenuSeparator());
            AddMarkItem(group, MarkText("Réglages…", "Settings…"), true, settings);
        }
        return group;
    }

    private void AddTypedSkipperCategory(MenuItem group, TypedSkipperFile file, SkipperMarkKind kind)
    {
        var category = new MenuItem { Header = MarkLabel(kind) };
        category.SetResourceReference(ItemsControl.ItemContainerStyleProperty, "FuzeContextMenuItemStyle");
        group.Items.Add(category);
        var length = _mediaPlayer.Length;
        var marked = _typedSkipperMarks.GetValueOrDefault(kind)?.Range;
        var range = GetTypedSkipperRange(kind, length);
#if FUZE_LITE_PLAYER
        if (kind == SkipperMarkKind.Intro && !_typedSkipperMarks.ContainsKey(kind))
        {
            marked = _liteManualIntro;
            range ??= marked ?? (_liteSkipper.DetectAudio ? _liteAudioIntro : null);
        }
#endif
        var ready = !_typedSkipperLoading && !_typedSkipperBusy && _typedSkipperStamp is not null;
        var hasDraft = _typedSkipperDrafts.TryGetValue(kind, out var draft);
        if (hasDraft)
            AddMarkItem(category, MarkText("Début : ", "Start: ") + TypedSkipperMarkDialog.Format(draft), false);
        else if (range is not null)
            AddMarkItem(category, (marked == range ? MarkText("Repère : ", "Marker: ") : MarkText("Détecté : ", "Detected: ")) +
                TypedSkipperMarkDialog.Format(range.Start) + " – " + TypedSkipperMarkDialog.Format(range.End), false);
        else if (_typedSkipperLoading)
            AddMarkItem(category, MarkText("Chargement des repères…", "Loading markers…"), false);
        AddMarkItem(category, MarkText("Marquer le début", "Mark start"), ready, () => StartTypedSkipperMark(file, kind));
        AddMarkItem(category, MarkText("Marquer la fin", "Mark end"), ready && hasDraft, () =>
        {
            if (!TryTypedSkipperPosition(file, out var position) || !_typedSkipperDrafts.TryGetValue(kind, out var start)) return;
            _ = SaveTypedSkipperMarkAsync(file, kind, new(start, position));
        });
        if (hasDraft)
            AddMarkItem(category, MarkText("Annuler le marquage", "Cancel marking"), ready, () =>
            {
                if (TypedSkipperIsCurrent(file)) _typedSkipperDrafts.Remove(kind);
                InvalidateTypedSkipperPlan();
            });
        AddMarkItem(category, MarkText("Modifier le repère…", "Edit marker…"), ready && range is not null, () =>
        {
            if (range is null || !TypedSkipperIsCurrent(file)) return;
            var dialog = new TypedSkipperMarkDialog(MarkLabel(kind), kind, range, length);
#if FUZE_LITE_PLAYER
            dialog.Owner = DialogOwnerWindow;
            var saved = ShowModalDialog(dialog.ShowDialog);
#else
            var saved = ShowModalDialog(() => SecondaryWindowService.ShowDialog(dialog, DialogOwnerWindow));
#endif
            if (saved == true) _ = SaveTypedSkipperMarkAsync(file, kind, dialog.Range);
        });
        AddMarkItem(category, MarkText("Effacer le repère", "Clear marker"), ready && (marked is not null || range is not null),
            () => _ = SaveTypedSkipperMarkAsync(file, kind, null));
        var reference = AddMarkItem(category, MarkText("Utiliser comme référence", "Use as reference"),
            ready && marked is not null && file.Season is not null,
            () => { if (marked is not null) _ = TeachTypedSkipperMarkAsync(file, kind, marked); });
        reference.ToolTip = file.Season is null
            ? MarkText("Disponible pour les épisodes d’une même saison.", "Available for episodes in the same season.")
            : MarkText("Utilise le son de ce repère pour le retrouver dans les autres épisodes de la saison.",
                "Uses audio from this marker to find it in other episodes of the season.");
        ToolTipService.SetShowOnDisabled(reference, true);
        if (kind == SkipperMarkKind.Credits)
            AddMarkItem(category, MarkText("Marquer un deuxième repère", "Start a second marker"), ready,
                () => StartTypedSkipperMark(file, SkipperMarkKind.SecondCredits));
        if (kind != SkipperMarkKind.ProtectedScene && range is not null)
            AddMarkItem(category, MarkText("Passer ce repère", "Skip this marker"),
                _mediaPlayer.Time >= range.Start && _mediaPlayer.Time < range.End, () =>
                {
                    if (TryTypedSkipperPosition(file, out var position) && position >= range.Start && position < range.End &&
                        EndBeforeNaturalEof(range, _mediaPlayer.Length) is { } target && target.End > position)
                        QueueSeek(target.End, immediate: true);
                });
    }

    private MenuItem AddMarkItem(MenuItem parent, string header, bool enabled, Action? action = null)
    {
        var item = new MenuItem { Header = header, IsEnabled = enabled };
        if (action is not null)
            item.Click += (_, e) =>
            {
                e.Handled = true;
                Dispatcher.BeginInvoke(action, DispatcherPriority.Background);
            };
        parent.Items.Add(item);
        return item;
    }

    private bool TryTypedSkipperPosition(TypedSkipperFile file, out long position)
    {
        position = _mediaPlayer.Time;
        return TypedSkipperIsCurrent(file) && !_isSeeking && !_pendingSeekTarget.HasValue &&
#if FUZE_LITE_PLAYER
            !_liteInFlightSeek.HasValue &&
#else
            _inFlightSeek is null &&
#endif
            position >= 0 && position < _mediaPlayer.Length;
    }

    private void StartTypedSkipperMark(TypedSkipperFile file, SkipperMarkKind kind)
    {
        if (_typedSkipperBusy || !TryTypedSkipperPosition(file, out var position)) return;
        _typedSkipperDrafts[kind] = position;
        InvalidateTypedSkipperPlan();
        ShowToast(MarkText("Début marqué : ", "Start marked: ") + MarkLabel(kind));
    }

    private async Task SaveTypedSkipperMarkAsync(TypedSkipperFile file, SkipperMarkKind kind, SkipperRange? range)
    {
        if (!TypedSkipperIsCurrent(file) || _typedSkipperBusy || _typedSkipperStamp is not { } stamp) return;
        if (range is not null && !SkipperTypedMarks.IsValid(kind, range, _mediaPlayer.Length))
        {
            var hint = kind == SkipperMarkKind.ProtectedScene
                ? MarkText("Choisissez une plage d’au moins une demi-seconde dans la vidéo.",
                    "Choose a range of at least half a second within the video.")
                : SkipperTypedMarks.IsEnding(kind)
                    ? MarkText("Choisissez une plage de 0,5 seconde à 10 minutes dans la vidéo.",
                        "Choose a range of 0.5 seconds to 10 minutes within the video.")
                    : MarkText("Choisissez une plage de 0,5 seconde à 5 minutes dans la vidéo.",
                        "Choose a range of 0.5 seconds to 5 minutes within the video.");
            ShowToast(hint);
            return;
        }
        _typedSkipperBusy = true;
        try
        {
            await Task.Run(() =>
            {
                if (file.ReadStamp() != stamp) throw new IOException("Media file changed.");
                _typedSkipperStore!.Write(file, stamp, kind, range);
            });
            if (!TypedSkipperIsCurrent(file)) return;
            _typedSkipperMarks[kind] = new(stamp, range);
            _typedSkipperMatches.Remove(kind);
            _typedSkipperDrafts.Remove(kind);
            InvalidateTypedSkipperPlan();
            ShowToast(range is null ? MarkText("Repère effacé", "Marker cleared") : MarkText("Repère enregistré", "Marker saved"));
        }
        catch (Exception error) when (TypedSkipperIoError(error))
        {
            if (TypedSkipperIsCurrent(file)) ShowToast(MarkText("Impossible d’enregistrer le repère.", "Could not save the marker."));
        }
        finally { if (TypedSkipperIsCurrent(file)) _typedSkipperBusy = false; }
    }

    private async Task TeachTypedSkipperMarkAsync(TypedSkipperFile file, SkipperMarkKind kind, SkipperRange range)
    {
        if (!TypedSkipperIsCurrent(file) || _typedSkipperBusy || _typedSkipperStamp is not { } stamp ||
            _typedSkipperLifetime is not { } lifetime) return;
        var duration = range.End - range.Start;
        if (duration is < 13_000 or > 300_000)
        {
            ShowToast(MarkText("Une référence audio doit durer de 13 secondes à 5 minutes.",
                "An audio reference must last between 13 seconds and 5 minutes."));
            return;
        }
        _typedSkipperBusy = true;
        var token = lifetime.Token;
        ShowToast(MarkText("Analyse audio du repère…", "Analyzing marker audio…"));
        try
        {
            var saved = await Task.Run(async () =>
            {
                if (file.ReadStamp() != stamp) return false;
                var audio = await SkipperAudio.DecodeAsync(file.Path, range.Start, duration, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (!SkipperAudio.CanUseReference(audio) || file.ReadStamp() != stamp) return false;
#if FUZE_LITE_PLAYER
                // A saved intro from an earlier Lite release can also be taught.
                if (kind == SkipperMarkKind.Intro)
                    _typedSkipperStore!.Write(file, stamp, kind, range);
#endif
                return _typedSkipperStore!.Teach(file, stamp, kind, range, audio);
            }, token);
            if (!TypedSkipperIsCurrent(file)) return;
            if (saved) _typedSkipperMarks[kind] = new(stamp, range);
            ShowToast(saved ? MarkText("Référence audio enregistrée pour cette saison.", "Audio reference saved for this season.") :
                MarkText("Son insuffisant pour une référence. Le repère reste sur cette vidéo.",
                    "Not enough audio for a reference. The marker stays with this video."));
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (TypedSkipperIoError(error))
        {
            if (TypedSkipperIsCurrent(file))
                ShowToast(MarkText("Impossible de créer la référence audio.", "Could not create the audio reference."));
        }
        finally { if (TypedSkipperIsCurrent(file)) _typedSkipperBusy = false; }
    }

    private static bool TypedSkipperIoError(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or System.ComponentModel.Win32Exception;
}
