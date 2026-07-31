using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using XeniaManager.Core.Logging;
using XeniaManager.Core.Models.InputListener;
using XeniaManager.Core.Settings.Sections;
using Silk.NET.SDL;

namespace XeniaManager.Core.Services;

/// <summary>
/// Provides gamepad navigation support for the application using SDL2.
/// Maps gamepad buttons and axes to navigation actions similar to keyboard navigation.
/// </summary>
public unsafe sealed class GamepadNavigationService : IDisposable
{
    private readonly TopLevel _topLevel;
    private readonly KeyboardNavigationService _keyboardNavigation;
    private readonly UiSettings.NavigationSettings _navigationSettings;
    private Sdl? _sdl;
    private GameController*[] _controllers = new GameController*[4];
    private bool _disposed;
    private bool _isSendingKey;
    private System.Threading.Timer? _pollingTimer;
    private readonly object _lockObject = new();
    private readonly Avalonia.Threading.Dispatcher _dispatcher;

    // Deadzone threshold for analog sticks (0.15 = 15% deflection)
    private const short StickDeadzone = 4890; // SDL_STANDARD_GAMEPAD_LEFT_STICK_DEADZONE

    // Trigger threshold (0.5 = 50% pressed)
    private const short TriggerThreshold = 16384; // Half of short.MaxValue (32767)

    // Debounce timing (milliseconds)
    private const int DebounceMs = 200;
    private const int NavigationDebounceMs = 150;

    // Last button press tracking for debouncing
    private DateTime _lastButtonPressTime = DateTime.MinValue;
    private DateTime _lastNavigationTime = DateTime.MinValue;
    private GameControllerButton _lastPressedButton;
    private NavAction _lastNavigationAction;

    /// <summary>
    /// Gets or sets whether gamepad navigation is enabled.
    /// </summary>
    public bool EnableGamepad
    {
        get => _navigationSettings.EnableGamepad;
        set => _navigationSettings.EnableGamepad = value;
    }

    /// <summary>
    /// Gets or sets whether analog stick navigation is enabled.
    /// </summary>
    public bool EnableStickNavigation
    {
        get => _navigationSettings.EnableStickNavigation;
        set => _navigationSettings.EnableStickNavigation = value;
    }

    /// <summary>
    /// Gets or sets whether D-pad navigation is enabled.
    /// </summary>
    public bool EnableDPadNavigation
    {
        get => _navigationSettings.EnableDPadNavigation;
        set => _navigationSettings.EnableDPadNavigation = value;
    }

    /// <summary>
    /// Gets or sets whether trigger buttons can be used for navigation.
    /// </summary>
    public bool EnableTriggers
    {
        get => _navigationSettings.EnableTriggers;
        set => _navigationSettings.EnableTriggers = value;
    }

    /// <summary>
    /// Gets whether a gamepad is currently connected.
    /// </summary>
    public bool IsGamepadConnected
    {
        get
        {
            if (_sdl == null)
                return false;

            for (int i = 0; i < _controllers.Length; i++)
            {
                if (_controllers[i] != null && _sdl.GameControllerGetAttached(_controllers[i]) == SdlBool.True)
                    return true;
            }
            return false;
        }
    }

    /// <summary>
    /// Event raised when gamepad connection status changes.
    /// </summary>
    public event EventHandler<bool>? GamepadConnectionChanged;

    /// <summary>
    /// Opens the context flyout on the currently focused control.
    /// </summary>
    public void OpenContextFlyout()
    {
        var focused = _topLevel.FocusManager?.GetFocusedElement() as Control;
        if (focused == null)
        {
            Logger.Debug<GamepadNavigationService>("No focused control for context flyout");
            return;
        }

        try
        {
            // Simulate right mouse button press using the existing mouse handling in KeyboardNavigationService
            // This will trigger the context flyout through the normal Avalonia pipeline
            var properties = new Avalonia.Input.PointerPointProperties();
            
            var rightClick = new Avalonia.Input.PointerPressedEventArgs(
                focused,
                null!,
                focused,
                new Avalonia.Point(0, 0),
                0,
                properties,
                Avalonia.Input.KeyModifiers.None,
                (int)Avalonia.Input.MouseButton.Right
            );
            focused.RaiseEvent(rightClick);
            
            Logger.Debug<GamepadNavigationService>($"Raised right-click on: {focused.GetType().Name}");
        }
        catch (Exception ex)
        {
            Logger.Error<GamepadNavigationService>($"Error opening context flyout: {ex.Message}");
            // Fallback: Try sending Shift+F10 as keyboard shortcut for context menu
            SendKey(Avalonia.Input.Key.F10);
            Logger.Debug<GamepadNavigationService>("Sent F10 as fallback for context menu");
        }
    }

    /// <summary>
    /// Activates the currently focused control (clicks button or executes command).
    /// </summary>
    public void ActivateFocusedControl()
    {
        var focused = _topLevel.FocusManager?.GetFocusedElement() as Control;
        if (focused == null)
        {
            Logger.Debug<GamepadNavigationService>("No focused control to activate");
            return;
        }

        Logger.Debug<GamepadNavigationService>($"Activating focused control: {focused.GetType().Name} - {focused.Name ?? "unnamed"}");

        // Try to find a Button in the visual tree
        Button? buttonToClick = null;

        // Check if focused element is a Button
        if (focused is Button button)
        {
            buttonToClick = button;
        }
        else
        {
            // Check if focused element is within a Button
            buttonToClick = focused.FindAncestorOfType<Button>();
        }

        if (buttonToClick != null)
        {
            try
            {
                // Check if the button has a command (like LaunchCommand for game buttons)
                if (buttonToClick.Command != null && buttonToClick.Command.CanExecute(buttonToClick.CommandParameter))
                {
                    buttonToClick.Command.Execute(buttonToClick.CommandParameter);
                    Logger.Debug<GamepadNavigationService>($"Executed Command on Button: {buttonToClick.Name ?? "unnamed"}");
                }
                else
                {
                    // Fall back to raising Tapped event
                    var tappedArgs = new Avalonia.Input.TappedEventArgs(
                        Avalonia.Controls.Control.TappedEvent,
                        null!
                    );
                    buttonToClick.RaiseEvent(tappedArgs);
                    Logger.Debug<GamepadNavigationService>($"Raised Tapped event on Button: {buttonToClick.Name ?? "unnamed"}");
                }
            }
            catch (Exception ex)
            {
                Logger.Error<GamepadNavigationService>($"Error activating button: {ex.Message}");
                Logger.LogExceptionDetails<GamepadNavigationService>(ex);
            }
            return;
        }

        // Fall back to sending Enter key for other controls
        SendKey(Avalonia.Input.Key.Enter);
        Logger.Debug<GamepadNavigationService>("Sent Enter key as fallback activation");
    }

    public GamepadNavigationService(TopLevel topLevel, KeyboardNavigationService keyboardNavigation)
    {
        _topLevel = topLevel ?? throw new ArgumentNullException(nameof(topLevel));
        _keyboardNavigation = keyboardNavigation ?? throw new ArgumentNullException(nameof(keyboardNavigation));
        _dispatcher = Avalonia.Threading.Dispatcher.UIThread;
        _navigationSettings = new UiSettings().Navigation;
        InitializeSdl();
        Logger.Debug<GamepadNavigationService>("Gamepad navigation service initialized");
    }

    private unsafe void InitializeSdl()
    {
        try
        {
            _sdl = Sdl.GetApi();

            if (_sdl == null)
            {
                Logger.Warning<GamepadNavigationService>("Failed to initialize SDL2");
                return;
            }

            // Initialize gamecontroller subsystem
            if (_sdl.Init(Sdl.InitGamecontroller) < 0)
            {
                byte* errorPtr = _sdl.GetError();
                string errorMessage = errorPtr != null 
                    ? System.Runtime.InteropServices.Marshal.PtrToStringAnsi((nint)errorPtr) ?? "Unknown error"
                    : "Unknown error";
                Logger.Warning<GamepadNavigationService>($"SDL2 gamepad subsystem initialization failed: {errorMessage}");
                return;
            }

            Logger.Info<GamepadNavigationService>("SDL2 initialized successfully");

            // Try to open available gamepads
            RefreshGamepads();

            // Start polling timer
            StartPolling();

            Logger.Info<GamepadNavigationService>("Gamepad navigation service started");
        }
        catch (Exception ex)
        {
            Logger.Error<GamepadNavigationService>($"Failed to initialize SDL2: {ex.Message}");
            Logger.LogExceptionDetails<GamepadNavigationService>(ex);
        }
    }

    private unsafe void RefreshGamepads()
    {
        if (_sdl == null)
            return;

        try
        {
            // Close disconnected controllers
            for (int i = 0; i < _controllers.Length; i++)
            {
                if (_controllers[i] != null)
                {
                    if (_sdl.GameControllerGetAttached(_controllers[i]) == SdlBool.False)
                    {
                        _sdl.GameControllerClose(_controllers[i]);
                        _controllers[i] = null;
                        Logger.Debug<GamepadNavigationService>("Gamepad disconnected");
                        GamepadConnectionChanged?.Invoke(this, IsGamepadConnected);
                    }
                }
            }

            // Open new controllers
            int numJoysticks = _sdl.NumJoysticks();
            for (int deviceIndex = 0; deviceIndex < numJoysticks; deviceIndex++)
            {
                if (_sdl.IsGameController(deviceIndex) == SdlBool.True)
                {
                    // Check if already open
                    int instanceId = _sdl.JoystickGetDeviceInstanceID(deviceIndex);
                    bool isOpen = false;

                    for (int i = 0; i < _controllers.Length; i++)
                    {
                        if (_controllers[i] != null)
                        {
                            var joystick = _sdl.GameControllerGetJoystick(_controllers[i]);
                            if (_sdl.JoystickInstanceID(joystick) == instanceId)
                            {
                                isOpen = true;
                                break;
                            }
                        }
                    }

                    if (!isOpen)
                    {
                        // Find empty slot
                        for (int i = 0; i < _controllers.Length; i++)
                        {
                            if (_controllers[i] == null)
                            {
                                _controllers[i] = _sdl.GameControllerOpen(deviceIndex);
                                if (_controllers[i] != null)
                                {
                                    byte* namePtr = _sdl.GameControllerName(_controllers[i]);
                                    string name = "Unknown";
                                    if (namePtr != null)
                                    {
                                        name = System.Runtime.InteropServices.Marshal.PtrToStringAnsi((nint)namePtr) ?? "Unknown";
                                    }
                                    Logger.Info<GamepadNavigationService>($"Gamepad connected: {name}");
                                    GamepadConnectionChanged?.Invoke(this, true);
                                }
                                break;
                            }
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Error<GamepadNavigationService>($"Failed to refresh gamepads: {ex.Message}");
        }
    }

    private void StartPolling()
    {
        // Poll gamepad state every 33ms (~30Hz)
        _pollingTimer = new System.Threading.Timer(PollGamepad, null, TimeSpan.Zero, TimeSpan.FromMilliseconds(33));
        Logger.Trace<GamepadNavigationService>("Gamepad polling started at 30Hz");
    }

    private void PollGamepad(object? state)
    {
        if (_disposed || !EnableGamepad || _sdl == null)
            return;

        try
        {
            // Marshal SDL calls to the UI thread
            _dispatcher.Post(() =>
            {
                try
                {
                    // Pump SDL events
                    _sdl.PumpEvents();

                    // Refresh gamepad connections
                    RefreshGamepads();

                    // Process input if any controller is connected
                    if (IsGamepadConnected)
                    {
                        ProcessGamepadInput();
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error<GamepadNavigationService>($"Error processing gamepad input: {ex.Message}");
                }
            }, Avalonia.Threading.DispatcherPriority.Background);
        }
        catch (Exception ex)
        {
            Logger.Error<GamepadNavigationService>($"Error polling gamepad: {ex.Message}");
        }
    }

    private unsafe void ProcessGamepadInput()
    {
        if (_sdl == null)
        {
            Logger.Debug<GamepadNavigationService>("SDL is null in ProcessGamepadInput");
            return;
        }

        try
        {
            // Process buttons
            ProcessButtons();

            // Process axes if enabled
            if (EnableStickNavigation)
            {
                ProcessAxes();
            }

            // Process triggers if enabled
            if (EnableTriggers)
            {
                ProcessTriggers();
            }
        }
        catch (Exception ex)
        {
            Logger.Error<GamepadNavigationService>($"Error in ProcessGamepadInput: {ex.Message}");
            Logger.LogExceptionDetails<GamepadNavigationService>(ex);
        }
    }

    private unsafe void ProcessButtons()
    {
        if (_sdl == null)
            return;

        var currentTime = DateTime.Now;

        try
        {
            // Check each controller
            for (int i = 0; i < _controllers.Length; i++)
            {
                if (_controllers[i] == null)
                    continue;

                // D-pad navigation
                if (EnableDPadNavigation)
                {
                    if (_sdl.GameControllerGetButton(_controllers[i], GameControllerButton.DpadLeft) == 1)
                    {
                        if (CanNavigate(NavAction.Left, currentTime))
                        {
                            SendNavigationAction(NavAction.Left);
                            _lastNavigationTime = currentTime;
                            _lastNavigationAction = NavAction.Left;
                        }
                        return;
                    }
                    else if (_sdl.GameControllerGetButton(_controllers[i], GameControllerButton.DpadRight) == 1)
                    {
                        if (CanNavigate(NavAction.Right, currentTime))
                        {
                            SendNavigationAction(NavAction.Right);
                            _lastNavigationTime = currentTime;
                            _lastNavigationAction = NavAction.Right;
                        }
                        return;
                    }
                    else if (_sdl.GameControllerGetButton(_controllers[i], GameControllerButton.DpadUp) == 1)
                    {
                        if (CanNavigate(NavAction.Up, currentTime))
                        {
                            SendNavigationAction(NavAction.Up);
                            _lastNavigationTime = currentTime;
                            _lastNavigationAction = NavAction.Up;
                        }
                        return;
                    }
                    else if (_sdl.GameControllerGetButton(_controllers[i], GameControllerButton.DpadDown) == 1)
                    {
                        if (CanNavigate(NavAction.Down, currentTime))
                        {
                            SendNavigationAction(NavAction.Down);
                            _lastNavigationTime = currentTime;
                            _lastNavigationAction = NavAction.Down;
                        }
                        return;
                    }
                }

                // Face buttons (A/B on Xbox, Cross/Circle on PlayStation)
                if (_sdl.GameControllerGetButton(_controllers[i], GameControllerButton.A) == 1)
                {
                    if (CanPressButton(GameControllerButton.A, currentTime))
                    {
                        SendNavigationAction(NavAction.Accept);
                        _lastButtonPressTime = currentTime;
                        _lastPressedButton = GameControllerButton.A;
                    }
                    return;
                }
                else if (_sdl.GameControllerGetButton(_controllers[i], GameControllerButton.B) == 1)
                {
                    if (CanPressButton(GameControllerButton.B, currentTime))
                    {
                        SendNavigationAction(NavAction.Back);
                        _lastButtonPressTime = currentTime;
                        _lastPressedButton = GameControllerButton.B;
                    }
                    return;
                }
                else if (_sdl.GameControllerGetButton(_controllers[i], GameControllerButton.X) == 1)
                {
                    // X button - Activate/click the focused button (for launching games in library)
                    if (CanPressButton(GameControllerButton.X, currentTime))
                    {
                        ActivateFocusedControl();
                        _lastButtonPressTime = currentTime;
                        _lastPressedButton = GameControllerButton.X;
                    }
                    return;
                }
                else if (_sdl.GameControllerGetButton(_controllers[i], GameControllerButton.Y) == 1)
                {
                    // Y/Triangle button - Open context menu/flyout
                    if (CanPressButton(GameControllerButton.Y, currentTime))
                    {
                        OpenContextFlyout();
                        _lastButtonPressTime = currentTime;
                        _lastPressedButton = GameControllerButton.Y;
                    }
                    return;
                }

                // Start/Back
                if (_sdl.GameControllerGetButton(_controllers[i], GameControllerButton.Start) == 1)
                {
                    if (CanPressButton(GameControllerButton.Start, currentTime))
                    {
                        ActivateFocusedControl();
                        _lastButtonPressTime = currentTime;
                        _lastPressedButton = GameControllerButton.Start;
                    }
                    return;
                }
                else if (_sdl.GameControllerGetButton(_controllers[i], GameControllerButton.Back) == 1)
                {
                    if (CanPressButton(GameControllerButton.Back, currentTime))
                    {
                        SendNavigationAction(NavAction.Back);
                        _lastButtonPressTime = currentTime;
                        _lastPressedButton = GameControllerButton.Back;
                    }
                    return;
                }
                else if (_sdl.GameControllerGetButton(_controllers[i], GameControllerButton.Guide) == 1)
                {
                    // Guide/Xbox button - Open context menu/flyout
                    if (CanPressButton(GameControllerButton.Guide, currentTime))
                    {
                        OpenContextFlyout();
                        _lastButtonPressTime = currentTime;
                        _lastPressedButton = GameControllerButton.Guide;
                    }
                    return;
                }

                // Bumpers (shoulders)
                if (_sdl.GameControllerGetButton(_controllers[i], GameControllerButton.Leftshoulder) == 1)
                {
                    if (CanPressButton(GameControllerButton.Leftshoulder, currentTime))
                    {
                        SendNavigationAction(NavAction.ScrollUp);
                        _lastButtonPressTime = currentTime;
                        _lastPressedButton = GameControllerButton.Leftshoulder;
                    }
                    return;
                }
                else if (_sdl.GameControllerGetButton(_controllers[i], GameControllerButton.Rightshoulder) == 1)
                {
                    if (CanPressButton(GameControllerButton.Rightshoulder, currentTime))
                    {
                        SendNavigationAction(NavAction.ScrollDown);
                        _lastButtonPressTime = currentTime;
                        _lastPressedButton = GameControllerButton.Rightshoulder;
                    }
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Error<GamepadNavigationService>($"Error in ProcessButtons: {ex.Message}");
            Logger.LogExceptionDetails<GamepadNavigationService>(ex);
        }
    }

    /// <summary>
    /// Checks if a button press should be registered (debouncing).
    /// </summary>
    private bool CanPressButton(GameControllerButton button, DateTime currentTime)
    {
        if (button != _lastPressedButton)
        {
            _lastButtonPressTime = DateTime.MinValue;
            return true;
        }

        return (currentTime - _lastButtonPressTime).TotalMilliseconds >= DebounceMs;
    }

    /// <summary>
    /// Checks if a navigation action should be registered (debouncing).
    /// </summary>
    private bool CanNavigate(NavAction action, DateTime currentTime)
    {
        if (action != _lastNavigationAction)
        {
            _lastNavigationTime = DateTime.MinValue;
            return true;
        }

        return (currentTime - _lastNavigationTime).TotalMilliseconds >= NavigationDebounceMs;
    }

    private unsafe void ProcessAxes()
    {
        if (_sdl == null)
            return;

        var currentTime = DateTime.Now;

        try
        {
            // Check each controller
            for (int i = 0; i < _controllers.Length; i++)
            {
                if (_controllers[i] == null)
                    continue;

                // Left stick for navigation
                short leftX = _sdl.GameControllerGetAxis(_controllers[i], GameControllerAxis.Leftx);
                short leftY = _sdl.GameControllerGetAxis(_controllers[i], GameControllerAxis.Lefty);

                if (leftX < -StickDeadzone)
                {
                    if (CanNavigate(NavAction.Left, currentTime))
                    {
                        SendNavigationAction(NavAction.Left);
                        _lastNavigationTime = currentTime;
                        _lastNavigationAction = NavAction.Left;
                    }
                    return;
                }
                else if (leftX > StickDeadzone)
                {
                    if (CanNavigate(NavAction.Right, currentTime))
                    {
                        SendNavigationAction(NavAction.Right);
                        _lastNavigationTime = currentTime;
                        _lastNavigationAction = NavAction.Right;
                    }
                    return;
                }

                if (leftY < -StickDeadzone)
                {
                    if (CanNavigate(NavAction.Up, currentTime))
                    {
                        SendNavigationAction(NavAction.Up);
                        _lastNavigationTime = currentTime;
                        _lastNavigationAction = NavAction.Up;
                    }
                    return;
                }
                else if (leftY > StickDeadzone)
                {
                    if (CanNavigate(NavAction.Down, currentTime))
                    {
                        SendNavigationAction(NavAction.Down);
                        _lastNavigationTime = currentTime;
                        _lastNavigationAction = NavAction.Down;
                    }
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Error<GamepadNavigationService>($"Error in ProcessAxes: {ex.Message}");
            Logger.LogExceptionDetails<GamepadNavigationService>(ex);
        }
    }

    private unsafe void ProcessTriggers()
    {
        if (_sdl == null)
            return;

        var currentTime = DateTime.Now;

        try
        {
            // Check each controller
            for (int i = 0; i < _controllers.Length; i++)
            {
                if (_controllers[i] == null)
                    continue;

                // Left trigger for scroll up
                short leftTrigger = _sdl.GameControllerGetAxis(_controllers[i], GameControllerAxis.Triggerleft);
                if (leftTrigger > TriggerThreshold)
                {
                    if (CanPressButton(GameControllerButton.Invalid, currentTime))
                    {
                        SendNavigationAction(NavAction.ScrollUp);
                        _lastButtonPressTime = currentTime;
                        _lastPressedButton = GameControllerButton.Invalid;
                    }
                    return;
                }

                // Right trigger for scroll down
                short rightTrigger = _sdl.GameControllerGetAxis(_controllers[i], GameControllerAxis.Triggerright);
                if (rightTrigger > TriggerThreshold)
                {
                    if (CanPressButton(GameControllerButton.Invalid, currentTime))
                    {
                        SendNavigationAction(NavAction.ScrollDown);
                        _lastButtonPressTime = currentTime;
                        _lastPressedButton = GameControllerButton.Invalid;
                    }
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Error<GamepadNavigationService>($"Error in ProcessTriggers: {ex.Message}");
            Logger.LogExceptionDetails<GamepadNavigationService>(ex);
        }
    }

    private void SendNavigationAction(NavAction action)
    {
        if (_isSendingKey)
            return;

        lock (_lockObject)
        {
            if (_isSendingKey)
                return;

            try
            {
                _isSendingKey = true;

                // Use the keyboard navigation service to handle the action
                // This ensures consistent behavior between keyboard and gamepad
                var focused = _topLevel.FocusManager?.GetFocusedElement() as Control;
                var dialog = FindOpenDialog();

                if (dialog != null)
                {
                    NavigateInDialog(action, focused, dialog);
                }
                else
                {
                    Navigate(action);
                }

                Logger.Trace<GamepadNavigationService>($"Gamepad action: {action}");
            }
            finally
            {
                _isSendingKey = false;
            }
        }
    }

    private void Navigate(NavAction action)
    {
        Logger.Trace<GamepadNavigationService>($"Navigate: {action}");

        switch (action)
        {
            case NavAction.Up:
            case NavAction.Down:
            case NavAction.Left:
            case NavAction.Right:
                MoveFocus(ToNavigationDirection(action));
                break;
            case NavAction.Accept:
                SendKey(Avalonia.Input.Key.Enter);
                Logger.Debug<GamepadNavigationService>("Sent Enter key (Accept)");
                break;
            case NavAction.Back:
                SendKey(Avalonia.Input.Key.Escape);
                Logger.Debug<GamepadNavigationService>("Sent Escape key (Back)");
                break;
            case NavAction.ScrollUp:
                Scroll(-1);
                break;
            case NavAction.ScrollDown:
                Scroll(1);
                break;
        }
    }

    private void NavigateInDialog(NavAction action, Control? focused, Control dialog)
    {
        Logger.Trace<GamepadNavigationService>($"Navigate in dialog ({dialog.GetType().Name}): {action}");

        switch (action)
        {
            case NavAction.Up:
            case NavAction.Down:
            case NavAction.Left:
            case NavAction.Right:
                MoveFocusInDialog(ToNavigationDirection(action), focused, dialog);
                break;
            case NavAction.Accept:
                SendKey(Avalonia.Input.Key.Enter);
                Logger.Debug<GamepadNavigationService>("Sent Enter key (Accept) in dialog");
                break;
            case NavAction.Back:
                SendKey(Avalonia.Input.Key.Escape);
                Logger.Debug<GamepadNavigationService>("Sent Escape key (Back) in dialog");
                break;
        }
    }

    private static Avalonia.Input.NavigationDirection ToNavigationDirection(NavAction action)
    {
        return action switch
        {
            NavAction.Up => Avalonia.Input.NavigationDirection.Up,
            NavAction.Down => Avalonia.Input.NavigationDirection.Down,
            NavAction.Left => Avalonia.Input.NavigationDirection.Left,
            NavAction.Right => Avalonia.Input.NavigationDirection.Right,
            _ => Avalonia.Input.NavigationDirection.Down
        };
    }

    private void MoveFocus(Avalonia.Input.NavigationDirection direction)
    {
        var focused = _topLevel.FocusManager?.GetFocusedElement() as Avalonia.Input.InputElement;

        Logger.Trace<GamepadNavigationService>($"Move focus {direction}");

        if (focused == null)
        {
            if (_topLevel is Control control)
            {
                var first = GetFocusableElements(control).FirstOrDefault();
                first?.Focus(Avalonia.Input.NavigationMethod.Directional);
                Logger.Debug<GamepadNavigationService>($"Focused first element: {first?.GetType().Name ?? "null"}");
            }
            return;
        }

        var next = GetNextElement(focused, direction);

        if (next == null)
        {
            Logger.Trace<GamepadNavigationService>("No next element, wrapping focus");
            WrapFocus(direction);
        }
        else
        {
            next.Focus(Avalonia.Input.NavigationMethod.Directional);
            Logger.Debug<GamepadNavigationService>($"Focused next element: {next.GetType().Name}");
        }
    }

    private Avalonia.Input.IInputElement? GetNextElement(Avalonia.Input.InputElement focused, Avalonia.Input.NavigationDirection direction)
    {
        if (_topLevel is not Control control)
            return null;

        var elements = GetFocusableElements(control).ToList();
        if (elements.Count == 0)
            return null;

        int currentIndex = elements.IndexOf(focused);
        if (currentIndex < 0)
            return null;

        bool forward = direction is Avalonia.Input.NavigationDirection.Down or Avalonia.Input.NavigationDirection.Right;
        int nextIndex = forward ? currentIndex + 1 : currentIndex - 1;

        return nextIndex >= 0 && nextIndex < elements.Count ? elements[nextIndex] : null;
    }

    private void MoveFocusInDialog(Avalonia.Input.NavigationDirection direction, Control? focused, Control dialog)
    {
        var focusable = GetFocusableElements(dialog).ToList();
        if (focusable.Count == 0)
        {
            Logger.Trace<GamepadNavigationService>("No focusable elements in dialog");
            return;
        }

        if (focused == null || !focusable.Contains(focused))
        {
            Logger.Trace<GamepadNavigationService>("Focused element not in list, focusing first");
            var first = focusable.FirstOrDefault();
            first?.Focus(Avalonia.Input.NavigationMethod.Directional);
            Logger.Debug<GamepadNavigationService>($"Focused first element in dialog: {first?.GetType().Name ?? "null"}");
            return;
        }

        int currentIndex = focusable.IndexOf((Avalonia.Input.InputElement)focused);
        if (currentIndex < 0)
        {
            var first = focusable.FirstOrDefault();
            first?.Focus(Avalonia.Input.NavigationMethod.Directional);
            return;
        }

        int nextIndex = direction switch
        {
            Avalonia.Input.NavigationDirection.Up or Avalonia.Input.NavigationDirection.Left => currentIndex - 1,
            Avalonia.Input.NavigationDirection.Down or Avalonia.Input.NavigationDirection.Right => currentIndex + 1,
            _ => currentIndex
        };

        if (nextIndex < 0)
        {
            nextIndex = focusable.Count - 1;
            Logger.Trace<GamepadNavigationService>("Wrapping to last element in dialog");
        }
        else if (nextIndex >= focusable.Count)
        {
            nextIndex = 0;
            Logger.Trace<GamepadNavigationService>("Wrapping to first element in dialog");
        }

        focusable[nextIndex].Focus(Avalonia.Input.NavigationMethod.Directional);
        Logger.Debug<GamepadNavigationService>($"Focused element in dialog: {focusable[nextIndex].GetType().Name} (index {nextIndex})");
    }

    private static IEnumerable<Avalonia.Input.InputElement> GetFocusableElements(Control control)
    {
        var yielded = new HashSet<Avalonia.Input.InputElement>();

        foreach (var child in control.GetVisualDescendants())
        {
            if (child is Avalonia.Input.InputElement inputElement && 
                inputElement.Focusable && 
                inputElement.IsVisible && 
                inputElement.IsHitTestVisible)
            {
                if (!yielded.Contains(inputElement))
                {
                    yielded.Add(inputElement);
                    yield return inputElement;
                }
            }
        }
    }

    private void WrapFocus(Avalonia.Input.NavigationDirection direction)
    {
        if (_topLevel is not Control control)
            return;

        var elements = GetFocusableElements(control).ToList();
        if (elements.Count == 0)
        {
            Logger.Trace<GamepadNavigationService>("No focusable elements to wrap to");
            return;
        }

        var element = direction switch
        {
            Avalonia.Input.NavigationDirection.Up or Avalonia.Input.NavigationDirection.Left => elements.LastOrDefault(),
            Avalonia.Input.NavigationDirection.Down or Avalonia.Input.NavigationDirection.Right => elements.FirstOrDefault(),
            _ => elements.FirstOrDefault()
        };

        element?.Focus(Avalonia.Input.NavigationMethod.Directional);
        Logger.Debug<GamepadNavigationService>($"Wrapped focus to: {element?.GetType().Name ?? "null"}");
    }

    private void Scroll(int delta)
    {
        var focused = _topLevel.FocusManager?.GetFocusedElement() as Control;
        if (focused == null)
            return;

        var scrollViewer = focused as ScrollViewer ?? focused.FindAncestorOfType<ScrollViewer>();
        if (scrollViewer != null)
        {
            var currentOffset = scrollViewer.Offset;
            var scrollAmount = scrollViewer.Viewport.Height * 0.1;
            scrollViewer.Offset = currentOffset.WithY(currentOffset.Y + (delta * scrollAmount));
            Logger.Trace<GamepadNavigationService>($"Scrolled by {delta * scrollAmount}");
        }
    }

    private void SendKey(Avalonia.Input.Key key)
    {
        var focused = _topLevel.FocusManager?.GetFocusedElement() as Avalonia.Input.InputElement;
        if (focused == null)
        {
            Logger.Trace<GamepadNavigationService>($"SendKey({key}) - no focused element");
            return;
        }

        Logger.Trace<GamepadNavigationService>($"SendKey({key}) to {focused.GetType().Name}");

        try
        {
            _isSendingKey = true;
            focused.RaiseEvent(new Avalonia.Input.KeyEventArgs
            {
                RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent,
                Key = key,
                Source = focused,
                Route = Avalonia.Interactivity.RoutingStrategies.Bubble
            });
        }
        finally
        {
            _isSendingKey = false;
        }
    }

    private Control? FindOpenDialog()
    {
        if (_topLevel is not Control topLevelControl)
            return null;

        foreach (var descendant in topLevelControl.GetVisualDescendants())
        {
            var typeName = descendant.GetType().Name;

            if (typeName == "DialogHost")
            {
                Logger.Trace<GamepadNavigationService>("Found DialogHost");
                if (descendant is Control dialogHost)
                {
                    var contentDialog = FindContentDialogInside(dialogHost);
                    if (contentDialog != null)
                    {
                        Logger.Debug<GamepadNavigationService>($"Found ContentDialog inside DialogHost: {contentDialog.GetType().Name}");
                        return contentDialog;
                    }
                }
            }

            if (typeName == "ContentDialog")
            {
                Logger.Debug<GamepadNavigationService>($"Found ContentDialog directly: {descendant.GetType().Name}");
                return descendant as Control;
            }
        }

        Logger.Trace<GamepadNavigationService>("No open dialog found");
        return null;
    }

    private static Control? FindContentDialogInside(Control parent)
    {
        if (parent.GetType().Name == "ContentDialog")
            return parent;

        foreach (var descendant in parent.GetVisualDescendants())
        {
            if (descendant.GetType().Name == "ContentDialog")
            {
                return descendant as Control;
            }
        }

        return null;
    }

    /// <summary>
    /// Refreshes the gamepad connections. Call this when a gamepad is plugged in.
    /// </summary>
    public void RefreshGamepadConnections()
    {
        RefreshGamepads();
        Logger.Info<GamepadNavigationService>("Gamepad refresh requested");
    }

    public unsafe void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Logger.Debug<GamepadNavigationService>("Disposing gamepad navigation service");

        _pollingTimer?.Dispose();

        if (_sdl != null)
        {
            try
            {
                // Close all controllers
                for (int i = 0; i < _controllers.Length; i++)
                {
                    if (_controllers[i] != null)
                    {
                        _sdl.GameControllerClose(_controllers[i]);
                        _controllers[i] = null;
                    }
                }

                _sdl.Quit();
                _sdl.Dispose();
                Logger.Info<GamepadNavigationService>("SDL2 gamepad subsystem closed");
            }
            catch (Exception ex)
            {
                Logger.Error<GamepadNavigationService>($"Error disposing SDL2: {ex.Message}");
            }
        }
    }
}
