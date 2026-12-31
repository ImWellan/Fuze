// Original Fuze contributions: Copyright © 2026 ImWeLLaN.
// GPL-3.0-or-later. See LICENSE.txt and ATTRIBUTION.txt for section 7 terms.
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Navigation;
using FusePlayer.Services;

namespace FusePlayer.Controls;

public partial class AboutFuzeView
{
    private readonly Version _installedVersion = FuzeApplicationVersion.Current;
    private WindowsUpdateRelease? _availableUpdate;
    private string? _downloadedSetup;
    private CancellationTokenSource? _updateOperation;
    private bool _updateViewClosed;

    private void CheckUpdates_OnClick(object sender, RoutedEventArgs e) => BeginUpdateCheck();

    internal async void BeginUpdateCheck()
    {
        if (_updateOperation is not null || _updateViewClosed) return;
        _availableUpdate = null;
        _downloadedSetup = null;
        var session = BeginUpdateOperation("Recherche des mises à jour…");
        try
        {
            var release = await WindowsUpdateService.CheckAsync(session.Token);
            if (_updateViewClosed) return;
            if (release is null)
                SetUpdateStatus("Aucune version stable n’est disponible sur imwellan.com.");
            else if (!release.IsNewerThan(_installedVersion))
                UpdateStatus.Text = LocalizationService.FormatKey("About.NoNewerUpdate", release.DisplayVersion);
            else
                DisplayAvailableUpdate(release);
        }
        catch (OperationCanceledException) when (session.IsCancellationRequested)
        {
            SetUpdateStatus("Vérification annulée.");
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or
            JsonException or CryptographicException or FormatException or OperationCanceledException)
        {
            UiPerformanceTrace.Event("WINDOWS_UPDATE_CHECK_FAILED", error.GetType().Name);
            SetUpdateStatus("Impossible de vérifier la mise à jour. Aucun fichier n’a été téléchargé.");
        }
        finally { FinishUpdateOperation(session); }
    }

    private void DownloadUpdate_OnClick(object sender, RoutedEventArgs e)
    {
        if (_availableUpdate is { } release) BeginSetupDownload(release);
    }

    private void DisplayAvailableUpdate(WindowsUpdateRelease release)
    {
        _availableUpdate = release;
        UpdateStatus.Text = LocalizationService.Format("Fuze {0} est disponible.", release.DisplayVersion);
    }

    internal async void BeginSetupDownload(WindowsUpdateRelease release)
    {
        if (_updateOperation is not null || _updateViewClosed || !release.IsNewerThan(_installedVersion)) return;
        if (release.IsExpired)
        {
            SetUpdateStatus("La fiche de mise à jour a expiré. Vérifiez à nouveau les mises à jour.");
            RefreshUpdateActions();
            return;
        }
        _downloadedSetup = null;
        DisplayAvailableUpdate(release);
        try
        {
            var directory = Path.Combine(Path.GetTempPath(), "FuzeUpdates", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            await DownloadUpdateAsync(release, Path.Combine(directory, release.FileName));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            SetUpdateStatus("Impossible de préparer le téléchargement. Réessayez ou consultez imwellan.com.");
            RefreshUpdateActions();
        }
    }

    private async Task DownloadUpdateAsync(WindowsUpdateRelease release, string destination)
    {
        var session = BeginUpdateOperation("Téléchargement de la mise à jour…");
        var progress = new Progress<int>(percent =>
        {
            if (!_updateViewClosed && ReferenceEquals(session, _updateOperation))
                UpdateStatus.Text = LocalizationService.Format("Téléchargement : {0} %", percent);
        });
        try
        {
            await WindowsUpdateService.DownloadAsync(release, destination, progress, session.Token);
            if (!_updateViewClosed)
            {
                _downloadedSetup = destination;
                SetUpdateStatus("Téléchargement vérifié. Ouvrez le programme d’installation pour choisir quoi conserver.");
            }
        }
        catch (OperationCanceledException) when (session.IsCancellationRequested)
        {
            SetUpdateStatus("Téléchargement annulé.");
        }
        catch (Exception error) when (error is HttpRequestException or IOException or UnauthorizedAccessException or
            InvalidDataException or NotSupportedException or OperationCanceledException)
        {
            SetUpdateStatus("Téléchargement interrompu ou fichier non vérifié. Réessayez ou consultez imwellan.com.");
        }
        finally { FinishUpdateOperation(session); }
    }

    private async void OpenSetup_OnClick(object sender, RoutedEventArgs e)
    {
        if (_updateOperation is not null || _updateViewClosed || _downloadedSetup is not { } path ||
            _availableUpdate is not { } release || !release.IsNewerThan(_installedVersion)) return;
        var session = BeginUpdateOperation("Vérification du programme d’installation de Fuze…");
        try
        {
            // Deny write/delete while checking the exact released bytes and handing the file to Windows.
            using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var valid = await Task.Run(() => WindowsSetupTrust.Verify(source, release), session.Token);
            if (_updateViewClosed || session.IsCancellationRequested) return;
            if (!valid || release.IsExpired)
            {
                _downloadedSetup = null;
                SetUpdateStatus("Le programme d’installation ne correspond pas à la mise à jour vérifiée. Il n’a pas été ouvert.");
                return;
            }
            using var setup = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            SetUpdateStatus("Programme d’installation ouvert. Fermez Fuze quand l’assistant vous le demande.");
        }
        catch (OperationCanceledException) when (session.IsCancellationRequested) { SetUpdateStatus("Ouverture annulée."); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            SetUpdateStatus("Impossible d’ouvrir le programme d’installation. Rien n’a été installé.");
        }
        finally { FinishUpdateOperation(session); }
    }

    private CancellationTokenSource BeginUpdateOperation(string status)
    {
        var operation = new CancellationTokenSource();
        _updateOperation = operation;
        SetUpdateStatus(status);
        RefreshUpdateActions();
        return operation;
    }

    private void FinishUpdateOperation(CancellationTokenSource operation)
    {
        if (ReferenceEquals(_updateOperation, operation)) _updateOperation = null;
        operation.Dispose();
        if (!_updateViewClosed) RefreshUpdateActions();
    }

    private void SetUpdateStatus(string status)
    {
        if (!_updateViewClosed) UpdateStatus.Text = LocalizationService.Get(status);
    }

    private void RefreshUpdateActions()
    {
        bool working = _updateOperation is not null;
        CheckUpdateButton.IsEnabled = !working;
        DownloadUpdateButton.IsEnabled = !working;
        DownloadUpdateButton.Visibility = _availableUpdate is { IsExpired: false } && _downloadedSetup is null
            ? Visibility.Visible : Visibility.Collapsed;
        OpenSetupButton.IsEnabled = !working;
        OpenSetupButton.Visibility = _downloadedSetup is not null && _availableUpdate is { IsExpired: false }
            ? Visibility.Visible : Visibility.Collapsed;
        CancelUpdateButton.Visibility = working ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CancelUpdate_OnClick(object sender, RoutedEventArgs e) => _updateOperation?.Cancel();

    private void UpdateLink_OnRequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        e.Handled = true;
        try { Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception)
        {
            SetUpdateStatus("Impossible d’ouvrir ce lien. L’adresse est affichée ci-dessus.");
        }
    }

    internal void CloseUpdateView()
    {
        _updateViewClosed = true;
        _updateOperation?.Cancel();
    }
}
