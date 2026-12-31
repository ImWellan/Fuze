using System.ComponentModel;
using System.Windows.Input;

namespace FusePlayer.Services;

/// <summary>
/// Input modality for visual focus cues only. Observes input in all Fuse windows
/// and popups without handling it, moving focus or changing keyboard navigation.
/// </summary>
public sealed class InputFocusService : INotifyPropertyChanged
{
    public static InputFocusService Current { get; } = new();
    private bool _initialized;
    private bool _isKeyboardNavigation;
    public bool IsKeyboardNavigation => _isKeyboardNavigation;
    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action? Changed;

    private InputFocusService() { }

    internal static void Initialize()
    {
        if (Current._initialized) return;
        InputManager.Current.PreProcessInput += Current.ObserveInput;
        Current._initialized = true;
    }

    internal static void Shutdown()
    {
        if (!Current._initialized) return;
        InputManager.Current.PreProcessInput -= Current.ObserveInput;
        Current._initialized = false;
    }

    private void ObserveInput(object sender, PreProcessInputEventArgs args)
    {
        var input = args.StagingItem.Input;
        bool? keyboard = input switch
        {
            KeyEventArgs key when key.RoutedEvent == Keyboard.PreviewKeyDownEvent => true,
            MouseButtonEventArgs mouse when mouse.ButtonState == MouseButtonState.Pressed => false,
            MouseWheelEventArgs => false,
            StylusEventArgs stylus when stylus.RoutedEvent == Stylus.PreviewStylusDownEvent => false,
            TouchEventArgs touch when touch.RoutedEvent == System.Windows.UIElement.PreviewTouchDownEvent => false,
            _ => null
        };
        // Mere mouse movement and programmatic focus/layout changes are not
        // navigation. A click removes an old keyboard cue even if focus stays put.
        if (keyboard is not bool value || value == _isKeyboardNavigation) return;
        _isKeyboardNavigation = value;
        PropertyChanged?.Invoke(this, new(nameof(IsKeyboardNavigation)));
        Changed?.Invoke();
    }
}
