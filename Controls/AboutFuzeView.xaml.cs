// Original Fuze contributions: Copyright © 2026 ImWeLLaN.
// GPL-3.0-or-later. See LICENSE.txt and ATTRIBUTION.txt for section 7 terms.
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Navigation;
using FusePlayer.Services;

namespace FusePlayer.Controls;

public partial class AboutFuzeView : UserControl
{
    public AboutFuzeView()
    {
        InitializeComponent();
        LocalizationService.ApplyToElement(this);

        // Afficher la même version que celle comparée par la vérification
        // des mises à jour, sans le quatrième chiffre réservé à Windows.
        VersionText.Text = $" {FuzeApplicationVersion.Label}";
        OperatingSystemText.Text = $"{RuntimeInformation.OSDescription} · {RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()}";
        RuntimeText.Text = $"{RuntimeInformation.FrameworkDescription} / WPF · {RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}";
        var channel = WindowsUpdateService.DistributionMetadata("FuzeDistributionChannel");
        DistributionText.Text = channel switch
        {
            "site-stable" when WindowsUpdateService.IsInstalledStable => LocalizationService.GetKey("About.ChannelStable"),
            "site-stable" or "stable" => LocalizationService.GetKey("About.ChannelPortable"),
            "setup-preview" => LocalizationService.GetKey("About.ChannelPreview"),
            "development" => LocalizationService.GetKey("About.ChannelDevelopment"),
            _ => LocalizationService.GetKey("About.ChannelUnknown")
        };
    }

    private void ProjectLink_OnRequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        e.Handled = true;
        ContactLinkStatus.Visibility = Visibility.Collapsed;
        try
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
        {
            ContactLinkStatus.Visibility = Visibility.Visible;
        }
    }

    private void OpenLegalFile_OnClick(object sender, RoutedEventArgs e)
    {
        var relativePath = ((sender as Button)?.Tag as string) switch
        {
            "gpl" => Path.Combine("Licenses", "GPL-3.0.txt"),
            "attribution" => "ATTRIBUTION.txt",
            "third-party" => "THIRD-PARTY-NOTICES.txt",
            _ => null
        };
        if (relativePath is null) return;

        var path = Path.Combine(AppContext.BaseDirectory, relativePath);
        LegalFileStatus.Visibility = Visibility.Collapsed;
        try
        {
            if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                return;
            }
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception)
        {
            // Keep the failure local to the credits section.
        }
        LegalFileStatus.Visibility = Visibility.Visible;
    }
}
