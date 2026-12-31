using System.ComponentModel;

namespace FusePlayer.Services;

/// <summary>One live presentation preference shared by every media-information
/// window. Its durable key remains PlayerSession.ShowAdditionalMediaInformation.</summary>
internal sealed class MediaInformationPreference : INotifyPropertyChanged
{
    private bool _showAdditionalInformation;
    private Action<bool>? _save;

    public bool ShowAdditionalInformation
    {
        get => _showAdditionalInformation;
        set
        {
            if (_showAdditionalInformation == value) return;
            Restore(value);
            _save?.Invoke(value);
        }
    }

    internal void Initialize(bool savedValue, Action<bool> save)
    { Restore(savedValue); _save = save; }

    // Startup and failed-save recovery must not schedule a second write.
    internal void Restore(bool value)
    {
        if (_showAdditionalInformation == value) return;
        _showAdditionalInformation = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowAdditionalInformation)));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
