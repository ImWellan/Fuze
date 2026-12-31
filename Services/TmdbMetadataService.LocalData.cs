using System.IO;
using FusePlayer.Models;

namespace FusePlayer.Services;

public sealed partial class TmdbMetadataService
{
    // Unlike EnrichMedia/LoadPerson, this path changes one requested field.
    // GetAsync and CacheImageAsync already use bounded, keyed scheduler work.
    internal async Task<string> SynchronizeLocalDataFieldAsync(LocalAvailabilityTarget target, CancellationToken ct)
    {
        TmdbMediaMetadata? original = null;
        try
        {
            original = target.PersonId > 0 || target.SeasonNumber.HasValue ? null :
                await BackgroundTaskScheduler.Shared.Schedule("local-data.read-before-repair", BackgroundWorkPriority.UserSynchronization,
                    BackgroundResource.Sql, _ => _repository.FindPath(target.Identity) is { } path
                        ? _repository.LoadForFiles([path]).GetValueOrDefault(path)?.CreateSynchronizationSnapshot() : null,
                    cancellationToken: ct).ConfigureAwait(false);
            var edited = target.Field switch
            {
                "Title" => TmdbMediaEditedFields.DisplayTitle,
                "Synopsis" => TmdbMediaEditedFields.Overview,
                "Poster" or "PosterOriginal" => TmdbMediaEditedFields.Poster,
                "Backdrop" or "BackdropOriginal" => TmdbMediaEditedFields.Backdrop,
                _ => TmdbMediaEditedFields.None
            };
            if (edited != TmdbMediaEditedFields.None && original?.UserEditedFields.HasFlag(edited) == true)
                return "Choix manuel conservé";
            var before = await LocalAvailabilityService.Shared.VerifyTargetAsync(target, BackgroundTaskScheduler.Shared, ct).ConfigureAwait(false);
            if (before?.Ready == true) return before.IsUnavailableAtSource ? "Non disponible à la source" : "Déjà présent localement";
            if (target.PersonId > 0 && target.Field is "Portrait" or "PortraitReference" or "PortraitOriginal" or "PortraitThumbnails")
                return await RepairPersonPortraitAsync(target, ct).ConfigureAwait(false);
            await SynchronizeOtherLocalDataFieldAsync(target, ct).ConfigureAwait(false);
            var after = await LocalAvailabilityService.Shared.VerifyTargetAsync(target, BackgroundTaskScheduler.Shared, ct).ConfigureAwait(false);
            if (after?.IsUnavailableAtSource == true) return after.RequiredAtSource
                ? "Non disponible à la source — donnée obligatoire" : "Non disponible à la source";
            if (after is not { Ready: true })
                throw new LocalDataRepairVerificationException($"Donnée non validée après écriture : {target.Field} — " +
                    (after?.Detail ?? "Le champ n’a pas pu être retrouvé dans la validation locale."), after);
            return "Données vérifiées / actualisées";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            await PersistLocalDataFailureAsync(target, original, error, ct).ConfigureAwait(false);
            throw;
        }
    }

    private async Task SynchronizeOtherLocalDataFieldAsync(LocalAvailabilityTarget target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (target.PersonId > 0) { await SynchronizePersonFieldAsync(target, ct).ConfigureAwait(false); return; }
        if (target.SeasonNumber.HasValue) { await SynchronizeSeasonFieldAsync(target, ct).ConfigureAwait(false); return; }
        var path = _repository.FindPath(target.Identity) ?? throw new IOException("Le média n’existe plus dans le catalogue.");
        var original = _repository.LoadForFiles([path]).GetValueOrDefault(path) ?? throw new IOException("Fiche média indisponible.");
        var metadata = original.CreateSynchronizationSnapshot();
        metadata.SourceData = new(original.SourceData ?? []);
        var field = target.Field;
        var key = FieldSourceKey(field);
        if (SourceData.IsUnavailable(metadata.SourceData, key) ||
            metadata.MediaType == "episode" && key is "Synopsis" or "Episode" or "EpisodeTitle" or "EpisodeStill" && SourceData.IsUnavailable(metadata.SourceData, "Episode")) return;
        var association = (metadata.TmdbId, metadata.SeriesTmdbId, metadata.MediaType, metadata.SeasonNumber, metadata.EpisodeNumber);
        if (field.EndsWith("Thumbnails", StringComparison.Ordinal))
        {
            var image = field switch { "PosterThumbnails" => metadata.PosterLocalPath, "BackdropThumbnails" => metadata.BackdropLocalPath, _ => metadata.EpisodeStillLocalPath };
            await PrepareLocalVariantsAsync(image, field == "BackdropThumbnails" ? "backdrop" : "poster", ct).ConfigureAwait(false);
            return;
        }
        var token = RequireLocalDataToken();
        var language = target.Language;
        string? title = null, overview = null, imagePath = null;
        int imageId = metadata.SeriesTmdbId ?? metadata.TmdbId;
        var kind = key == "Backdrop" ? "backdrop-tv" : "tv";
        var episodeField = field is "EpisodeTitle" or "EpisodeStill" or "EpisodeStillOriginal" || field == "Synopsis" && metadata.MediaType == "episode";
        if (episodeField && metadata.SeasonNumber is >= 0 && metadata.EpisodeNumber is >= 0)
        {
            // In a completion wave, one season response serves all requested
            // titles. No full-media enrichment, artwork or cast downloads.
            var season = field == "EpisodeTitle" && _targetedResponses.Value is not null
                ? await GetAsync<TmdbTvSeasonDetail>($"tv/{imageId}/season/{metadata.SeasonNumber}?language={Uri.EscapeDataString(language)}",
                    token, ct, allowMissingSource: true).ConfigureAwait(false) : null;
            if (season is not null && (season.Id <= 0 || season.Episodes is null))
                throw new System.Text.Json.JsonException("La réponse de saison est invalide ; aucune absence n’a été déduite.");
            var entry = season?.Episodes.FirstOrDefault(item => item.EpisodeNumber == metadata.EpisodeNumber);
            // A missing entry in a bulk response is not proof of absence.
            // Confirm it with the exact endpoint (including a genuine 404).
            var detail = entry is not null
                ? new TmdbEpisodeDetail { Id = entry.Id, Name = entry.Name, Overview = entry.Overview, StillPath = entry.StillPath }
                : await GetAsync<TmdbEpisodeDetail>(
                    $"tv/{imageId}/season/{metadata.SeasonNumber}/episode/{metadata.EpisodeNumber}?language={Uri.EscapeDataString(language)}",
                    token, ct, allowMissingSource: true).ConfigureAwait(false);
            if (detail is { Id: <= 0 }) throw new System.Text.Json.JsonException("La réponse d’épisode est invalide.");
            metadata.SourceData["Episode"] = SourceData.Verified(detail is not null);
            if (detail is null)
            {
                metadata.SourceData[key] = SourceData.Verified(false);
                if (field is "EpisodeStill" or "EpisodeStillOriginal") metadata.EpisodeStillResolved = true;
            }
            else
            {
                title = detail.Name; overview = detail.Overview; imagePath = detail.StillPath;
                imageId = detail.Id > 0 ? detail.Id : metadata.TmdbId;
                kind = "episode-still";
            }
        }
        else if (metadata.MediaType == "movie")
        {
            var append = field == "Cast" ? "&append_to_response=credits" : "";
            var detail = await GetAsync<TmdbMovieDetail>($"movie/{metadata.TmdbId}?language={Uri.EscapeDataString(language)}{append}", token, ct).ConfigureAwait(false);
            title = detail.Title; overview = detail.Overview;
            imagePath = key == "Backdrop" ? detail.BackdropPath : detail.PosterPath;
            imageId = metadata.TmdbId; kind = key == "Backdrop" ? "backdrop-movie" : "movie";
            if (field == "Metadata")
            {
                metadata.OriginalTitle = detail.OriginalTitle ?? metadata.OriginalTitle;
                metadata.Genres = BuildGenres(detail.Genres);
                metadata.RuntimeMinutes = detail.Runtime > 0 ? detail.Runtime : metadata.RuntimeMinutes;
            }
            if (field == "Cast")
            {
                if (detail.Credits is null)
                    throw new System.Text.Json.JsonException("La réponse des crédits du film est incomplète ; aucune absence n’a été déduite.");
                metadata.Cast = CastWithoutDownloads(detail.Credits, null, metadata.Cast);
                metadata.CastDataVersion = 1;
            }
        }
        else
        {
            var append = field == "Cast" ? "&append_to_response=credits,aggregate_credits" : "";
            var detail = await GetAsync<TmdbTvDetail>($"tv/{imageId}?language={Uri.EscapeDataString(language)}{append}", token, ct).ConfigureAwait(false);
            title = detail.Name; overview = detail.Overview;
            imagePath = key == "Backdrop" ? detail.BackdropPath : detail.PosterPath;
            if (field == "Metadata")
            {
                metadata.OriginalTitle = detail.OriginalName ?? metadata.OriginalTitle;
                metadata.Genres = BuildGenres(detail.Genres);
                metadata.SeriesStatus = detail.Status ?? "";
                metadata.SeriesStatusLoaded = true;
            }
            if (field == "Cast")
            {
                if (detail.Credits is null && detail.AggregateCredits is null)
                    throw new System.Text.Json.JsonException("La réponse des crédits de la série est incomplète ; aucune absence n’a été déduite.");
                metadata.Cast = CastWithoutDownloads(detail.Credits, detail.AggregateCredits, metadata.Cast);
                metadata.CastDataVersion = 2;
            }
        }
        if (!SourceData.IsUnavailable(metadata.SourceData, "Episode") || !episodeField)
        {
            if (field == "Synopsis")
            {
                // A failed fallback is a failure, never proof of absence.
                if (string.IsNullOrWhiteSpace(overview))
                {
                    var fallback = SameLanguage(language, "fr-FR") ? "en-US" : "fr-FR";
                    if (episodeField)
                        overview = (await GetAsync<TmdbEpisodeDetail>($"tv/{metadata.SeriesTmdbId ?? metadata.TmdbId}/season/{metadata.SeasonNumber}/episode/{metadata.EpisodeNumber}?language={fallback}", token, ct).ConfigureAwait(false)).Overview;
                    else if (metadata.MediaType == "movie")
                        overview = (await GetAsync<TmdbMovieDetail>($"movie/{metadata.TmdbId}?language={fallback}", token, ct).ConfigureAwait(false)).Overview;
                    else overview = (await GetAsync<TmdbTvDetail>($"tv/{metadata.SeriesTmdbId ?? metadata.TmdbId}?language={fallback}", token, ct).ConfigureAwait(false)).Overview;
                }
                metadata.Overview = overview ?? "";
                metadata.SourceData[key] = SourceData.Verified(!string.IsNullOrWhiteSpace(overview));
            }
            else if (field == "Title") metadata.DisplayTitle = !string.IsNullOrWhiteSpace(title) ? title : throw new System.Text.Json.JsonException("Le titre retourné est vide.");
            else if (field == "EpisodeTitle")
            {
                metadata.SourceData[key] = SourceData.Verified(
                    SourceData.HasDescriptiveEpisodeTitle(title, metadata.EpisodeNumber)) with
                { Language = language };
                // Keep the existing display fallback when TMDB has no real name.
                if (SourceData.IsAvailable(metadata.SourceData, key)) metadata.SecondaryText = title!;
            }
            else if (field is "Poster" or "PosterOriginal" or "Backdrop" or "BackdropOriginal" or "EpisodeStill" or "EpisodeStillOriginal")
            {
                var image = await CacheImageAsync(imagePath, kind, imageId, token, ct, verifyExisting: true).ConfigureAwait(false);
                metadata.SourceData[key] = SourceData.Verified(!string.IsNullOrWhiteSpace(imagePath)) with
                {
                    SynchronizationFailed = !string.IsNullOrWhiteSpace(imagePath) && (string.IsNullOrWhiteSpace(image) ||
                        field.EndsWith("Original", StringComparison.Ordinal) && !IsPreferredArtworkVariantReady(image))
                };
                if (field is "EpisodeStill" or "EpisodeStillOriginal") { metadata.EpisodeStillLocalPath = image; metadata.EpisodeStillResolved = string.IsNullOrWhiteSpace(imagePath) || image is not null; }
                else if (key == "Poster" && image is not null) metadata.PosterLocalPath = image;
                else if (key == "Backdrop" && image is not null) metadata.BackdropLocalPath = image;
            }
            else if (field == "Cast") metadata.SourceData["Cast"] = SourceData.Verified(metadata.Cast.Count > 0);
            if (field == "Metadata") metadata.MetadataSchemaVersion = CurrentMetadataSchemaVersion;
        }
        ct.ThrowIfCancellationRequested();
        await BackgroundTaskScheduler.Shared.Schedule("local-data.commit", BackgroundWorkPriority.UserSynchronization, BackgroundResource.Sql, _ =>
        {
            var currentPath = _repository.FindPath(target.Identity) ?? throw new IOException("Le média a été retiré pendant la synchronisation.");
            var current = _repository.LoadForFiles([currentPath]).GetValueOrDefault(currentPath) ?? throw new IOException("Fiche média indisponible.");
            if ((current.TmdbId, current.SeriesTmdbId, current.MediaType, current.SeasonNumber, current.EpisodeNumber) != association)
                throw new LocalDataRepairVerificationException("L’association a changé; les données reçues n’ont pas été appliquées.", null);
            var merged = current.CreateSynchronizationSnapshot();
            merged.SourceData = new(current.SourceData ?? []);
            if (metadata.SourceData.TryGetValue(key, out var evidence)) merged.SourceData[key] = evidence;
            if (episodeField && metadata.SourceData.TryGetValue("Episode", out var episodeEvidence)) merged.SourceData["Episode"] = episodeEvidence;
            if (field == "Title" && !current.UserEditedFields.HasFlag(TmdbMediaEditedFields.DisplayTitle)) merged.DisplayTitle = metadata.DisplayTitle;
            if (field == "EpisodeTitle") merged.SecondaryText = metadata.SecondaryText;
            if (field == "Synopsis" && !current.UserEditedFields.HasFlag(TmdbMediaEditedFields.Overview)) merged.Overview = metadata.Overview;
            if (key == "Poster" && !current.UserEditedFields.HasFlag(TmdbMediaEditedFields.Poster)) merged.PosterLocalPath = metadata.PosterLocalPath;
            if (key == "Backdrop" && !current.UserEditedFields.HasFlag(TmdbMediaEditedFields.Backdrop)) merged.BackdropLocalPath = metadata.BackdropLocalPath;
            if (field is "EpisodeStill" or "EpisodeStillOriginal") { merged.EpisodeStillLocalPath = metadata.EpisodeStillLocalPath; merged.EpisodeStillResolved = metadata.EpisodeStillResolved; }
            if (field == "Cast") { merged.Cast = metadata.Cast; merged.CastDataVersion = metadata.CastDataVersion; }
            if (field == "Metadata")
            {
                merged.MetadataSchemaVersion = metadata.MetadataSchemaVersion;
                merged.OriginalTitle = metadata.OriginalTitle;
                merged.Genres = metadata.Genres;
                merged.RuntimeMinutes = metadata.RuntimeMinutes;
                merged.SeriesStatus = metadata.SeriesStatus;
                merged.SeriesStatusLoaded = metadata.SeriesStatusLoaded;
            }
            merged.FilePath = currentPath;
            if (!_repository.Merge([merged], expectedMediaId: target.Identity)) throw new LocalDataRepairVerificationException("La fiche média n’a pas pu être enregistrée.", null);
        }, cancellationToken: ct, awaitCancellationCompletion: true).ConfigureAwait(false);
        if (metadata.SourceData.GetValueOrDefault(key)?.SynchronizationFailed == true) throw new IOException("Le téléchargement de l’illustration a échoué.");
    }

    private async Task<string> RepairPersonPortraitAsync(LocalAvailabilityTarget target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var personId = target.PersonId;
        var language = TmdbPersonStore.NormalizeLanguage(target.Language);
        var policy = CacheProfileService.Current;
        var availability = LocalAvailabilityService.Shared;
        var resolution = _repository.ResolvePersonPortrait(personId, language,
            isValid: path => availability.ImageValid(path) && LibraryThumbnailStore.IsImageReadable(path));
        var image = resolution.Path;
        var evidence = _repository.LoadPersonSourceEvidenceSet(personId, language);
        var downloaded = false;
        var reconciled = false;
        var thumbnails = false;
        BackgroundSchedulerTrace.Event("PERSON_PORTRAIT_REPAIR_STARTED",
            $"person={personId} language={language} field={target.Field} source={resolution.Source} path={image ?? "none"} {resolution.Diagnostics}");
        // Local presence wins even if the remote source has since removed its
        // photo. Text freshness never short-circuits this field repair.
        var requiresSource = image is null || resolution.IsThumbnail && (policy.KeepOriginalImages || policy.PrepareMultipleThumbnailSizes);
        var requiresOriginal = image is not null && policy.KeepOriginalImages && !IsPreferredArtworkVariantReady(image);
        if (requiresSource || requiresOriginal)
        {
            if ((SourceData.IsUnavailable(evidence, "Profile") && !SourceData.IsRevalidationDue(evidence.GetValueOrDefault("Profile"))) ||
                (SourceData.IsUnavailable(evidence, "Portrait") && !SourceData.IsRevalidationDue(evidence.GetValueOrDefault("Portrait"))))
            {
                if (image is null) return Verify("Non disponible à la source");
                // Keep any valid local photo; unavailable optional originals do
                // not require a request which would return the same absence.
            }
            else
            {
                var token = RequireLocalDataToken();
                var detail = await GetAsync<TmdbPersonDetail>($"person/{personId}?language={Uri.EscapeDataString(language)}",
                    token, ct, allowMissingSource: true).ConfigureAwait(false);
                if (detail is null)
                {
                    _repository.SavePersonSourceEvidence(personId, "Profile", language, SourceData.Verified(false));
                    _repository.SavePersonSourceEvidence(personId, "Portrait", language, SourceData.Verified(false));
                    if (image is null) return Verify("Non disponible à la source");
                }
                else
                {
                    if (detail.Id != personId || string.IsNullOrWhiteSpace(detail.Name))
                        throw new System.Text.Json.JsonException("La personne retournée ne correspond pas à l’identité demandée.");
                    _repository.SavePersonSourceEvidence(personId, "Profile", language, SourceData.Verified(true));
                    if (string.IsNullOrWhiteSpace(detail.ProfilePath))
                    {
                        _repository.SavePersonSourceEvidence(personId, "Portrait", language, SourceData.Verified(false));
                        if (image is null) return Verify("Non disponible à la source");
                    }
                    else
                    {
                        var cachedBefore = Directory.Exists(_repository.ImagesDirectory)
                            ? Directory.EnumerateFiles(_repository.ImagesDirectory, $"person-{personId}-*.*")
                                .Where(path => availability.ImageValid(path)).ToHashSet(StringComparer.OrdinalIgnoreCase)
                            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        var received = await CacheImageAsync(detail.ProfilePath, "person", personId, token, ct, verifyExisting: true).ConfigureAwait(false);
                        var valid = received is not null && availability.ImageValid(received) &&
                            LibraryThumbnailStore.IsImageReadable(received) && (!policy.KeepOriginalImages || IsPreferredArtworkVariantReady(received));
                        _repository.SavePersonSourceEvidence(personId, "Portrait", language,
                            SourceData.Verified(true) with { SynchronizationFailed = !valid });
                        if (!valid) throw new IOException("Le portrait TMDB est disponible, mais son téléchargement ou sa validation a échoué.");
                        image = received!;
                        downloaded = !cachedBefore.Contains(image);
                        reconciled = !downloaded;
                    }
                }
            }
        }
        if (image is null) throw new IOException("Aucun portrait exploitable n’a été trouvé après la synchronisation.");
        ct.ThrowIfCancellationRequested();
        reconciled |= await BackgroundTaskScheduler.Shared.Schedule("local-data.portrait-reference", BackgroundWorkPriority.UserSynchronization,
            BackgroundResource.Sql, _ => _repository.SavePersonProfileImagePath(personId, language, image),
            cancellationToken: ct, awaitCancellationCompletion: true).ConfigureAwait(false);
        // Reference writes and required derivatives are performed even when no
        // network request is necessary. A recent sheet is not a completeness test.
        if (policy.PrepareMultipleThumbnailSizes && !TmdbPersonStore.IsThumbnailPath(image))
        {
            var before = LibraryThumbnailStore.CountPreparedVariants(image, "person", true, path => availability.ImageValid(path));
            thumbnails = before.Ready != before.Total || before.Total == 0;
            await PrepareLocalVariantsAsync(image, "person", ct).ConfigureAwait(false);
        }
        var oldEvidence = _repository.LoadPersonSourceEvidenceSet(personId, language).GetValueOrDefault("Portrait");
        if (oldEvidence?.Availability == SourceDataAvailability.Available && oldEvidence.SynchronizationFailed)
            _repository.SavePersonSourceEvidence(personId, "Portrait", language, oldEvidence with { SynchronizationFailed = false });
        return Verify(downloaded ? "Téléchargé" : reconciled ? "Réconcilié" : thumbnails ? "Miniatures régénérées" : "Déjà disponible");

        string Verify(string outcome)
        {
            availability.Invalidate();
            var state = availability.EvaluatePerson(personId, _repository.LoadPerson(personId, language)?.Person,
                refresh: true, language: language);
            var field = state.Items.FirstOrDefault(i => i.Target?.Field == target.Field);
            // PortraitReference disappears once its durable reference is fixed.
            if (field is { Ready: false })
                throw new IOException($"Le portrait reste incomplet après réparation : {field.Name} — {field.Detail} ({field.StatusLabel}).");
            if (outcome != "Non disponible à la source" && state.Items.Any(i => !i.Ready && i.Target?.Field.StartsWith("Portrait", StringComparison.Ordinal) == true))
                throw new IOException("Une ressource du portrait exigée par le profil reste indisponible après réparation.");
            BackgroundSchedulerTrace.Event("PERSON_PORTRAIT_REPAIR_COMPLETED",
                $"person={personId} language={language} field={target.Field} action={outcome} thumbnailsRegenerated={thumbnails} after={field?.StatusLabel ?? "Référence réconciliée"} path={image}");
            return thumbnails && (outcome is "Téléchargé" or "Réconcilié") ? outcome + " · Miniatures régénérées" : outcome;
        }
    }

    private async Task SynchronizePersonFieldAsync(LocalAvailabilityTarget target, CancellationToken ct)
    {
        var personId = target.PersonId;
        var language = TmdbPersonStore.NormalizeLanguage(target.Language);
        var person = _repository.LoadPerson(personId, language)?.Person;
        var evidence = _repository.LoadPersonSourceEvidenceSet(personId, language, person);
        var key = FieldSourceKey(target.Field);
        if (target.Field == "Biography" && !string.IsNullOrWhiteSpace(person?.Biography))
        {
            await BackgroundTaskScheduler.Shared.Schedule("local-data.reconcile-biography", BackgroundWorkPriority.UserSynchronization,
                BackgroundResource.Sql, _ =>
                {
                    var current = _repository.LoadPerson(personId, language)?.Person;
                    if (current is null || string.IsNullOrWhiteSpace(current.Biography)) return;
                    current.CachedDetailFlags |= 1;
                    current.HasCachedBiography = null; // Full authoritative sheet, not a presence projection.
                    _repository.SavePerson(current, language);
                    _repository.SavePersonSourceEvidence(personId, "Biography", language,
                        SourceData.Verified(true) with { Language = current.BiographyLanguage ?? language });
                }, cancellationToken: ct, awaitCancellationCompletion: true).ConfigureAwait(false);
            return;
        }
        if ((SourceData.IsUnavailable(evidence, "Profile") && !SourceData.IsRevalidationDue(evidence.GetValueOrDefault("Profile"))) ||
            (SourceData.IsUnavailable(evidence, key) && !SourceData.IsRevalidationDue(evidence.GetValueOrDefault(key)))) return;
        var token = RequireLocalDataToken();
        var append = target.Field == "Filmography" ? "&append_to_response=combined_credits" : "";
        var detail = await GetAsync<TmdbPersonDetail>($"person/{personId}?language={Uri.EscapeDataString(language)}{append}", token, ct, allowMissingSource: true).ConfigureAwait(false);
        if (detail is null)
        { _repository.SavePersonSourceEvidence(personId, "Profile", language, SourceData.Verified(false)); return; }
        if (detail.Id != personId || string.IsNullOrWhiteSpace(detail.Name)) throw new System.Text.Json.JsonException("La personne retournée ne correspond pas à l’identité demandée.");
        _repository.SavePersonSourceEvidence(personId, "Profile", language, SourceData.Verified(true));
        // The response also establishes portrait availability without downloading
        // it. Record absence now, even when this request only concerns biography.
        _repository.SavePersonSourceEvidence(personId, "Portrait", language,
            SourceData.Verified(!string.IsNullOrWhiteSpace(detail.ProfilePath)) with
            { SynchronizationFailed = !string.IsNullOrWhiteSpace(detail.ProfilePath) && evidence.GetValueOrDefault("Portrait")?.SynchronizationFailed == true });
        // Reload after the network wait; never overwrite fields filled by another view.
        person = _repository.LoadPerson(personId, language)?.Person ?? new TmdbPersonMetadata { TmdbId = personId, CachedDetailFlags = 0 };
        person.SourceData = _repository.LoadPersonSourceEvidenceSet(personId, language, person);
        SourceDataEvidence fieldEvidence;
        if (target.Field == "Biography")
        {
            var biography = detail.Biography;
            var biographyLanguage = language;
            if (string.IsNullOrWhiteSpace(biography))
            {
                var fallback = SameLanguage(language, "fr-FR") ? "en-US" : "fr-FR";
                var localized = await GetAsync<TmdbPersonDetail>($"person/{personId}?language={fallback}", token, ct).ConfigureAwait(false);
                biography = localized.Biography;
                biographyLanguage = fallback;
            }
            person.Biography = biography ?? "";
            person.BiographyLanguage = biographyLanguage;
            person.CachedDetailFlags |= 1;
            fieldEvidence = SourceData.Verified(!string.IsNullOrWhiteSpace(biography)) with { Language = biographyLanguage };
        }
        else if (target.Field == "Filmography")
        {
            if (detail.CombinedCredits is null) throw new System.Text.Json.JsonException("La réponse des crédits de l’acteur est incomplète.");
            person.Credits = BuildPersonCredits(detail.CombinedCredits);
            var knownFor = await LoadPersonKnownForAsync(personId, detail.Name!, detail.KnownForDepartment, language, token, ct).ConfigureAwait(false);
            if (!knownFor.Item2) throw new IOException("La filmographie n’a pas pu être récupérée complètement.");
            person.KnownFor = knownFor.Item1;
            person.CachedDetailFlags |= 2;
            person.DataVersion = CurrentPersonDataVersion;
            fieldEvidence = SourceData.Verified(person.Credits.Count > 0);
        }
        else
        {
            person.Name = detail.Name!;
            person.StageName = detail.StageName?.Trim() ?? "";
            person.AlsoKnownAs = detail.AlsoKnownAs ?? [];
            person.KnownForDepartment = detail.KnownForDepartment ?? "";
            person.PlaceOfBirth = detail.PlaceOfBirth ?? "";
            person.Birthday = DateTime.TryParse(detail.Birthday, out var birthday) ? birthday : null;
            // Profile refresh is not a request to fetch every optional field.
            person.DataVersion = CurrentPersonDataVersion;
            fieldEvidence = SourceData.Verified(true);
        }
        if (string.IsNullOrWhiteSpace(person.Name)) person.Name = detail.Name!;
        person.SourceData[key] = fieldEvidence;
        ct.ThrowIfCancellationRequested();
        await BackgroundTaskScheduler.Shared.Schedule("local-data.commit", BackgroundWorkPriority.UserSynchronization, BackgroundResource.Sql, _ =>
        {
            var current = _repository.LoadPerson(personId, language)?.Person ?? new TmdbPersonMetadata { TmdbId = personId, CachedDetailFlags = 0 };
            current.SourceData = _repository.LoadPersonSourceEvidenceSet(personId, language, current);
            current.SourceData[key] = fieldEvidence;
            if (string.IsNullOrWhiteSpace(current.Name)) current.Name = person.Name;
            switch (target.Field)
            {
                case "Biography": current.Biography = person.Biography; current.BiographyLanguage = person.BiographyLanguage; current.CachedDetailFlags |= 1; break;
                case "Filmography":
                    current.Credits = person.Credits; current.KnownFor = person.KnownFor; current.CachedDetailFlags |= 2;
                    current.DataVersion = CurrentPersonDataVersion; break;
                case "Profile":
                    current.Name = person.Name; current.StageName = person.StageName; current.AlsoKnownAs = person.AlsoKnownAs;
                    current.KnownForDepartment = person.KnownForDepartment; current.PlaceOfBirth = person.PlaceOfBirth; current.Birthday = person.Birthday;
                    // Old KnownFor data is not upgraded by an unrelated profile request.
                    if ((current.CachedDetailFlags & 2) == 0) current.DataVersion = CurrentPersonDataVersion;
                    break;
            }
            _repository.SavePerson(current, language);
            _repository.SavePersonSourceEvidence(personId, key, language, fieldEvidence);
        }, cancellationToken: ct, awaitCancellationCompletion: true).ConfigureAwait(false);
    }

    private async Task SynchronizeSeasonFieldAsync(LocalAvailabilityTarget target, CancellationToken ct)
    {
        var seasons = _repository.LoadSeriesSeasons(target.SeriesId, target.Language).ToList();
        var season = seasons.FirstOrDefault(item => item.SeasonNumber == target.SeasonNumber && !item.IsLocalCustomSeason);
        // Explicit completion must revalidate a previously absent source too.
        if (target.Field == "SeasonThumbnails") { await PrepareLocalVariantsAsync(season?.PosterLocalPath, "poster", ct).ConfigureAwait(false); return; }
        var token = RequireLocalDataToken();
        var detail = await GetAsync<TmdbTvSeasonDetail>($"tv/{target.SeriesId}/season/{target.SeasonNumber}?language={Uri.EscapeDataString(target.Language)}", token, ct, allowMissingSource: true).ConfigureAwait(false);
        var image = detail is null ? null : await CacheImageAsync(detail.PosterPath, "season", detail.Id > 0 ? detail.Id : target.SeriesId * 1000 + target.SeasonNumber!.Value, token, ct, verifyExisting: true).ConfigureAwait(false);
        var evidence = SourceData.Verified(!string.IsNullOrWhiteSpace(detail?.PosterPath)) with
        {
            SynchronizationFailed = !string.IsNullOrWhiteSpace(detail?.PosterPath) && (image is null ||
                target.Field == "SeasonPosterOriginal" && !IsPreferredArtworkVariantReady(image))
        };
        // Preserve current season edits and all other seasons.
        await BackgroundTaskScheduler.Shared.Schedule("local-data.commit", BackgroundWorkPriority.UserSynchronization, BackgroundResource.Sql, _ =>
        {
            seasons = _repository.LoadSeriesSeasons(target.SeriesId, target.Language).ToList();
            season = seasons.FirstOrDefault(item => item.SeasonNumber == target.SeasonNumber && !item.IsLocalCustomSeason);
            if (season is null)
            {
                season = new TmdbSeriesSeasonMetadata
                {
                    SeasonNumber = target.SeasonNumber!.Value,
                    SeriesTmdbId = target.SeriesId,
                    Name = GeneratedSeasonName(target.SeasonNumber.Value, target.Language),
                    HasGeneratedName = true,
                    Overview = detail?.Overview ?? ""
                };
                seasons.Add(season);
            }
            season.SourceData = new(season.SourceData ?? []) { ["Poster"] = evidence };
            season.PosterRemotePath = detail?.PosterPath;
            season.SynchronizedPosterLocalPath = image;
            if (!season.HasManualPoster)
            {
                season.PosterLocalPath = image;
                season.PosterSource = SeasonPosterSource.SeasonMetadata;
                season.IsPosterUserEdited = false;
            }
            _repository.SaveSeriesSeasons(target.SeriesId, target.Language, [season]);
        }, cancellationToken: ct, awaitCancellationCompletion: true).ConfigureAwait(false);
        if (evidence.SynchronizationFailed) throw new IOException("Le téléchargement de l’image de saison a échoué.");
    }

    private static string FieldSourceKey(string field) => field switch
    {
        "PortraitOriginal" or "PortraitThumbnails" or "PortraitReference" => "Portrait",
        "PosterOriginal" or "PosterThumbnails" or "SeasonPoster" or "SeasonPosterOriginal" or "SeasonThumbnails" => "Poster",
        "BackdropOriginal" or "BackdropThumbnails" => "Backdrop",
        "EpisodeTitle" => "EpisodeTitle",
        "EpisodeThumbnails" or "EpisodeStillOriginal" => "EpisodeStill",
        _ => field
    };
    private string RequireLocalDataToken() => _credentials.LoadToken() is { Length: > 0 } token
        ? token : throw new TmdbNotConfiguredException();
    private static Task PrepareLocalVariantsAsync(string? image, string kind, CancellationToken ct) =>
        BackgroundTaskScheduler.Shared.Schedule("local-data.thumbnails", BackgroundWorkPriority.UserSynchronization, BackgroundResource.Image,
            token =>
            {
                bool Valid(string path) => LibraryThumbnailStore.IsImageReadable(path) && LocalAvailabilityService.Shared.ImageValid(path);
                var existing = LibraryThumbnailStore.CountPreparedVariants(image, kind, true, Valid);
                if (existing.Ready == existing.Total && existing.Total > 0) return;
                LibraryThumbnailStore.PrepareImageVariants(image ?? throw new IOException("L’image source locale est indisponible."), kind, token, Valid);
                var variants = LibraryThumbnailStore.CountPreparedVariants(image, kind, true, Valid);
                if (variants.Total == 0 || variants.Ready != variants.Total) throw new IOException("Certaines miniatures n’ont pas pu être préparées (source, espace ou quota du cache).");
            },
            key: $"local-data-thumbnails:{image}:{kind}", cancellationToken: ct, awaitCancellationCompletion: true);

    private List<TmdbCastMemberMetadata> CastWithoutDownloads(TmdbCredits? credits, TmdbAggregateCredits? aggregate, List<TmdbCastMemberMetadata>? previous)
    {
        var old = (previous ?? []).DistinctBy(item => item.TmdbId).ToDictionary(item => item.TmdbId);
        var cast = aggregate?.Cast is { Count: > 0 } members
            ? members.Select(member => new TmdbCastEntry
            {
                Id = member.Id,
                Name = member.Name,
                ProfilePath = member.ProfilePath,
                Character = string.Join(" / ", (member.Roles ?? []).Select(role => role.Character).Where(role => !string.IsNullOrWhiteSpace(role)).Distinct())
            })
            : credits?.Cast ?? [];
        var membersToCache = cast.Where(member => member.Id > 0).DistinctBy(member => member.Id).ToArray();
        foreach (var member in membersToCache)
            _repository.SavePersonSourceEvidence(member.Id, "Portrait", "*", SourceData.Verified(!string.IsNullOrWhiteSpace(member.ProfilePath)));
        return membersToCache.Select(member => new TmdbCastMemberMetadata
        { TmdbId = member.Id, Name = member.Name ?? "", Character = member.Character ?? "", ProfileLocalPath = old.GetValueOrDefault(member.Id)?.ProfileLocalPath }).ToList();
    }
}
