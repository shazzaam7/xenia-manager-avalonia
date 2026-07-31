using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using KeyEventArgs = Avalonia.Input.KeyEventArgs;
using XeniaManager.Core.Logging;
using XeniaManager.Core.Models.InputListener;
using XeniaManager.Core.Settings;
using XeniaManager.Core.Settings.Sections;

namespace XeniaManager.Core.Services;

/// <summary>
/// Provides keyboard navigation for the application using arrow keys, WASD, Enter, Escape, and mouse buttons.
/// Traps focus within ContentDialogs when they are open.
/// </summary>
public sealed class KeyboardNavigationService : IDisposable
{
    private readonly TopLevel _topLevel;
    private readonly UiSettings.NavigationSettings _navigationSettings;
    private bool _disposed;
    private bool _isSendingKey;
    private Control? _editModeControl;
    private Control? _currentDialog;

    /// <summary>
    /// Gets or sets whether WASD keys should be used for navigation.
    /// </summary>
    public bool EnableWASD
    {
        get => _navigationSettings.EnableWASD;
        set => _navigationSettings.EnableWASD = value;
    }

    /// <summary>
    /// Gets or sets whether scroll wheel navigation is enabled.
    /// </summary>
    public bool EnableScrollWheel
    {
        get => _navigationSettings.EnableScrollWheel;
        set => _navigationSettings.EnableScrollWheel = value;
    }

    /// <summary>
    /// Gets or sets whether mouse button navigation is enabled.
    /// </summary>
    public bool EnableMouseButtons
    {
        get => _navigationSettings.EnableMouseButtons;
        set => _navigationSettings.EnableMouseButtons = value;
    }

    /// <summary>
    /// Gets or sets whether Ctrl+Arrow keys should scroll instead of navigate.
    /// </summary>
    public bool EnableScrollShortcut
    {
        get => _navigationSettings.EnableScrollShortcut;
        set => _navigationSettings.EnableScrollShortcut = value;
    }

    public KeyboardNavigationService(TopLevel topLevel)
    {
        _topLevel = topLevel ?? throw new ArgumentNullException(nameof(topLevel));
        _navigationSettings = new UiSettings().Navigation;
        AttachHandlers();
        Logger.Debug<KeyboardNavigationService>("Keyboard navigation service initialized");
    }

    private void AttachHandlers()
    {
        _topLevel.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        _topLevel.PointerPressed += OnPointerPressed;
        _topLevel.PointerWheelChanged += OnPointerWheelChanged;
        Logger.Trace<KeyboardNavigationService>("Event handlers attached");
    }

    private void DetachHandlers()
    {
        _topLevel.RemoveHandler(InputElement.KeyDownEvent, OnKeyDown);
        _topLevel.PointerPressed -= OnPointerPressed;
        _topLevel.PointerWheelChanged -= OnPointerWheelChanged;
        Logger.Trace<KeyboardNavigationService>("Event handlers detached");
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (_disposed || _isSendingKey)
            return;

        var focused = _topLevel.FocusManager?.GetFocusedElement() as Control;
        bool hasCtrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);

        Logger.Trace<KeyboardNavigationService>($"Key down: {e.Key}, Focused: {focused?.GetType().Name ?? "null"}");

        // Check if we're inside a ContentDialog or DialogHost
        var dialog = FindOpenDialog();

        if (dialog != null)
        {
            Logger.Trace<KeyboardNavigationService>($"Dialog detected: {dialog.GetType().Name}");
            _currentDialog = dialog;
        }
        else
        {
            // Dialog closed - clear the reference
            if (_currentDialog != null)
            {
                Logger.Debug<KeyboardNavigationService>("Dialog closed, clearing dialog reference");
                _currentDialog = null;
            }
        }

        // Check if any ComboBox dropdown is open
        bool isComboBoxOpen = IsAnyComboBoxOpen();

        if (isComboBoxOpen)
        {
            Logger.Trace<KeyboardNavigationService>("ComboBox dropdown is open - letting it handle keys");
            return;
        }

        // Handle edit mode for text input controls
        if (_editModeControl is TextBox editTextBox)
        {
            Logger.Trace<KeyboardNavigationService>("TextBox edit mode active");
            if (e.Key == Key.Escape)
            {
                ExitEditMode();
                Logger.Debug<KeyboardNavigationService>("Exited TextBox edit mode via Escape (staying on control)");
                e.Handled = true;
                // Don't navigate away - just exit edit mode
                return;
            }
            return;
        }

        // Handle edit mode for Slider
        if (_editModeControl is Slider editSlider)
        {
            Logger.Trace<KeyboardNavigationService>("Slider edit mode active");
            if (e.Key is Key.Escape or Key.Back)
            {
                ExitEditMode();
                Logger.Debug<KeyboardNavigationService>("Exited Slider edit mode via Escape/Back (staying on control)");
                e.Handled = true;
                // Don't navigate away - just exit edit mode
                return;
            }
            if (e.Key is Key.Enter or Key.Space)
            {
                ExitEditMode();
                Logger.Debug<KeyboardNavigationService>("Exited Slider edit mode via Enter/Space (staying on control)");
                e.Handled = true;
                // Don't navigate away - just exit edit mode
                return;
            }
            // Arrow keys - manually adjust value based on TickFrequency
            if (e.Key is Key.Up or Key.Down or Key.Left or Key.Right)
            {
                double tickFrequency = editSlider.TickFrequency;
                if (tickFrequency <= 0)
                    tickFrequency = 1;
                
                // Up/Right increases, Down/Left decreases
                double change = e.Key switch
                {
                    Key.Up or Key.Right => tickFrequency,
                    Key.Down or Key.Left => -tickFrequency,
                    _ => 0
                };
                
                if (change != 0)
                {
                    double newValue = editSlider.Value + change;
                    newValue = Math.Max(editSlider.Minimum, Math.Min(editSlider.Maximum, newValue));
                    editSlider.Value = newValue;
                    Logger.Debug<KeyboardNavigationService>($"Slider value changed: {editSlider.Value - change:F4} -> {editSlider.Value:F4} (TickFrequency: {tickFrequency})");
                }
                
                e.Handled = true;
                return;
            }
            return;
        }

        // Slider: Not in edit mode - Enter/Space enters edit mode
        Slider? targetSlider = null;
        if (focused is Slider slider)
        {
            targetSlider = slider;
        }
        else if (focused is Control focusedCtrl && focusedCtrl.Parent is Slider parentSlider)
        {
            targetSlider = parentSlider;
        }
        
        if (targetSlider != null)
        {
            if (e.Key is Key.Enter or Key.Space)
            {
                EnterEditMode(targetSlider);
                Logger.Debug<KeyboardNavigationService>($"Entered Slider edit mode: {targetSlider.Name ?? "unnamed"}");
                e.Handled = true;
                return;
            }
            // Arrow keys navigate past the slider when not in edit mode
        }

        // TextBox: Enter/Space enters edit mode (check parent too for internal parts)
        TextBox? targetTextBox = null;
        if (focused is TextBox textBox)
        {
            targetTextBox = textBox;
        }
        else if (focused is Control focusedTb && focusedTb.Parent is TextBox parentTb)
        {
            targetTextBox = parentTb;
        }
        
        if (targetTextBox != null && (e.Key is Key.Enter or Key.Space))
        {
            EnterEditMode(targetTextBox);
            Logger.Debug<KeyboardNavigationService>($"Entered TextBox edit mode: {targetTextBox.Name ?? "unnamed"}");
            e.Handled = true;
            return;
        }

        // ComboBox: Enter/Space opens dropdown
        if (focused is ComboBox comboBox && e.Key is Key.Enter or Key.Space)
        {
            // Let ComboBox handle opening the dropdown
            Logger.Debug<KeyboardNavigationService>($"ComboBox Enter/Space - letting control handle");
            return;
        }

        // Check if focused control should handle the key itself (ComboBox, ListBox, NavigationViewItem, etc.)
        if (ShouldControlHandleKey(focused, e.Key))
        {
            Logger.Trace<KeyboardNavigationService>($"Letting {focused?.GetType().Name} handle {e.Key}");
            return;
        }

        // Handle scroll shortcuts (Ctrl+Arrow or Ctrl+W/S)
        if (EnableScrollShortcut && hasCtrl && focused is not TextBox and not Slider)
        {
            if ((e.Key == Key.Up || (e.Key == Key.W && EnableWASD)))
            {
                Scroll(-1);
                Logger.Debug<KeyboardNavigationService>("Scroll up via Ctrl+Arrow/W");
                e.Handled = true;
                return;
            }
            if ((e.Key == Key.Down || (e.Key == Key.S && EnableWASD)))
            {
                Scroll(1);
                Logger.Debug<KeyboardNavigationService>("Scroll down via Ctrl+Arrow/S");
                e.Handled = true;
                return;
            }
        }

        // Check if focused control should handle the key itself (ComboBox, ListBox, etc.)
        if (ShouldControlHandleKey(focused, e.Key))
        {
            Logger.Trace<KeyboardNavigationService>($"Letting {focused?.GetType().Name} handle {e.Key}");
            return;
        }

        // Handle navigation keys
        NavAction? action = e.Key switch
        {
            Key.Up => NavAction.Up,
            Key.Down => NavAction.Down,
            Key.Left => NavAction.Left,
            Key.Right => NavAction.Right,
            Key.W when EnableWASD => NavAction.Up,
            Key.S when EnableWASD => NavAction.Down,
            Key.A when EnableWASD => NavAction.Left,
            Key.D when EnableWASD => NavAction.Right,
            Key.Enter or Key.Space => NavAction.Accept,
            Key.Escape or Key.Back => NavAction.Back,
            _ => null
        };

        if (action.HasValue)
        {
            Logger.Trace<KeyboardNavigationService>($"Navigation action: {action.Value}");
            
            if (dialog != null)
            {
                _currentDialog = dialog;
                
                // For Back action in dialog, let Escape pass through to close the dialog
                if (action == NavAction.Back)
                {
                    Logger.Debug<KeyboardNavigationService>("Back in dialog - passing through to close dialog");
                    SendKey(Key.Escape);
                }
                else
                {
                    NavigateInDialog(action.Value, focused, dialog);
                }
                Logger.Trace<KeyboardNavigationService>("Navigated within dialog");
            }
            else
            {
                _currentDialog = null;
                Navigate(action.Value);
                Logger.Trace<KeyboardNavigationService>("Navigated normally");
            }

            e.Handled = true;
        }
    }

    /// <summary>
    /// Determines if a control should handle a key itself instead of navigation intercepting it.
    /// </summary>
    private static bool ShouldControlHandleKey(Control? control, Key key)
    {
        if (control == null)
            return false;

        // ComboBox: Only let it handle arrow keys when dropdown is open
        // When closed, navigation handles moving focus, Enter/Space opens dropdown
        if (control is ComboBox comboBox)
        {
            return comboBox.IsDropDownOpen;
        }

        // ListBox: Let it handle arrow keys for item selection (always active)
        if (control is ListBox listBox)
        {
            if (key is Key.Up or Key.Down or Key.Left or Key.Right)
                return true;
        }

        // TreeView: Let it handle arrow keys for navigation (always active)
        if (control is TreeView treeView)
        {
            if (key is Key.Up or Key.Down or Key.Left or Key.Right)
                return true;
        }

        // TabControl: Let it handle arrow keys for tab switching (always active)
        if (control is TabControl tabControl)
        {
            if (key is Key.Up or Key.Down or Key.Left or Key.Right)
                return true;
        }

        // NumericUpDown: Let it handle arrow keys for value adjustment (always active)
        if (control is NumericUpDown numericUpDown)
        {
            if (key is Key.Up or Key.Down)
                return true;
        }

        // MenuBase: Let it handle arrow keys for menu navigation (always active)
        if (control is MenuBase menuBase)
        {
            if (key is Key.Up or Key.Down or Key.Left or Key.Right)
                return true;
        }

        return false;
    }

    private void Navigate(NavAction action)
    {
        ExitEditMode();

        Logger.Trace<KeyboardNavigationService>($"Navigate: {action}");

        switch (action)
        {
            case NavAction.Up:
            case NavAction.Down:
            case NavAction.Left:
            case NavAction.Right:
                MoveFocus(ToNavigationDirection(action));
                break;
            case NavAction.Accept:
                SendKey(Key.Enter);
                Logger.Debug<KeyboardNavigationService>("Sent Enter key (Accept)");
                break;
            case NavAction.Back:
                SendKey(Key.Escape);
                Logger.Debug<KeyboardNavigationService>("Sent Escape key (Back)");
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
        ExitEditMode();

        Logger.Trace<KeyboardNavigationService>($"Navigate in dialog ({dialog.GetType().Name}): {action}, Focused: {focused?.GetType().Name ?? "null"}");

        switch (action)
        {
            case NavAction.Up:
            case NavAction.Down:
            case NavAction.Left:
            case NavAction.Right:
                MoveFocusInDialog(ToNavigationDirection(action), focused, dialog);
                break;
            case NavAction.Accept:
                SendKey(Key.Enter);
                Logger.Debug<KeyboardNavigationService>("Sent Enter key (Accept) in dialog");
                break;
            case NavAction.Back:
                SendKey(Key.Escape);
                Logger.Debug<KeyboardNavigationService>("Sent Escape key (Back) in dialog");
                break;
        }
    }

    private static NavigationDirection ToNavigationDirection(NavAction action)
    {
        return action switch
        {
            NavAction.Up => NavigationDirection.Up,
            NavAction.Down => NavigationDirection.Down,
            NavAction.Left => NavigationDirection.Left,
            NavAction.Right => NavigationDirection.Right,
            _ => NavigationDirection.Down
        };
    }

    private void MoveFocus(NavigationDirection direction)
    {
        var focused = _topLevel.FocusManager?.GetFocusedElement() as InputElement;

        Logger.Trace<KeyboardNavigationService>($"Move focus {direction}, Current: {focused?.GetType().Name ?? "null"}");

        if (focused == null)
        {
            if (_topLevel is Control control)
            {
                var first = GetFocusableElements(control).FirstOrDefault();
                first?.Focus(NavigationMethod.Directional);
                Logger.Debug<KeyboardNavigationService>($"Focused first element: {first?.GetType().Name ?? "null"}");
            }
            return;
        }

        var next = GetNextElement(focused, direction);

        if (next == null)
        {
            Logger.Trace<KeyboardNavigationService>("No next element, wrapping focus");
            WrapFocus(direction);
        }
        else
        {
            next.Focus(NavigationMethod.Directional);
            Logger.Debug<KeyboardNavigationService>($"Focused next element: {next.GetType().Name}");
        }
    }

    private IInputElement? GetNextElement(InputElement focused, NavigationDirection direction)
    {
        if (_topLevel is not Control control)
            return null;

        var elements = GetFocusableElements(control).ToList();
        if (elements.Count == 0)
            return null;

        int currentIndex = elements.IndexOf(focused);
        if (currentIndex < 0)
            return null;

        bool forward = direction is NavigationDirection.Down or NavigationDirection.Right;
        int nextIndex = forward ? currentIndex + 1 : currentIndex - 1;

        return nextIndex >= 0 && nextIndex < elements.Count ? elements[nextIndex] : null;
    }

    private static IEnumerable<InputElement> GetFocusableElements(Control control)
    {
        var yielded = new HashSet<InputElement>();
        var skippedCollapsed = 0;
        var skippedInternal = 0;
        var skippedInHeader = 0;

        foreach (var child in control.GetVisualDescendants())
        {
            if (child is InputElement inputElement && inputElement.Focusable && inputElement.IsVisible && inputElement.IsHitTestVisible)
            {
                // Skip elements inside collapsed Expanders
                if (IsInsideCollapsedExpander(child))
                {
                    skippedCollapsed++;
                    continue;
                }

                // Skip elements inside Expander headers (the ToggleButton is the focusable element)
                if (IsInsideExpanderHeader(child))
                {
                    skippedInHeader++;
                    continue;
                }

                // Check if this is an internal part of a composite control
                var parentControl = GetCompositeControlParent(child);
                if (parentControl != null)
                {
                    // Yield the parent composite control instead of the internal part
                    if (!yielded.Contains(parentControl))
                    {
                        yielded.Add(parentControl);
                        yield return parentControl;
                    }
                    else
                    {
                        skippedInternal++;
                    }
                }
                else
                {
                    // Not an internal part, yield as-is
                    if (!yielded.Contains(inputElement))
                    {
                        yielded.Add(inputElement);
                        yield return inputElement;
                    }
                    else
                    {
                        skippedInternal++;
                    }
                }
            }
        }
        
        Logger.Trace<KeyboardNavigationService>($"GetFocusableElements: yielded {yielded.Count}, skipped collapsed: {skippedCollapsed}, skipped in header: {skippedInHeader}, skipped duplicates: {skippedInternal}");
    }

    /// <summary>
    /// Checks if an element is inside an Expander's header content (not the ToggleButton itself).
    /// </summary>
    private static bool IsInsideExpanderHeader(Visual element)
    {
        // Don't filter out the ToggleButton itself - that's the Expander's header control
        if (element is ToggleButton)
            return false;

        Avalonia.StyledElement? current = element.Parent;
        while (current != null)
        {
            if (current is Expander expander && expander.Header is Visual headerVisual)
            {
                // Check if element is inside the Header content (not the ToggleButton)
                if (IsDescendantOf(element, headerVisual) || element == headerVisual)
                {
                    return true;
                }
            }
            current = current.Parent;
        }

        return false;
    }

    /// <summary>
    /// Checks if an element is inside a collapsed Expander.
    /// </summary>
    private static bool IsInsideCollapsedExpander(Visual element)
    {
        Avalonia.StyledElement? current = element.Parent;
        while (current != null)
        {
            if (current is Expander expander && !expander.IsExpanded)
            {
                // Check if this element is in the Expander's content (not the header)
                if (expander.Content is Visual contentVisual && IsDescendantOf(element, contentVisual))
                {
                    return true;
                }
            }
            current = current.Parent;
        }

        return false;
    }

    /// <summary>
    /// Checks if an element is a descendant of another element.
    /// </summary>
    private static bool IsDescendantOf(Visual element, Visual parent)
    {
        if (element == parent)
            return false;

        Avalonia.StyledElement? current = element.Parent;
        while (current != null)
        {
            if (current == parent)
                return true;
            current = current.Parent;
        }

        return false;
    }

    /// <summary>
    /// Gets the parent composite control if the element is an internal part.
    /// Returns null if the element is not an internal part.
    /// </summary>
    private static Control? GetCompositeControlParent(Visual element)
    {
        // Walk up the visual tree to find if any ancestor is a composite control
        Avalonia.StyledElement? current = element.Parent;
        while (current != null)
        {
            if (current is Control control)
            {
                var typeName = control.GetType().Name;

                // These are composite controls whose internal parts should be skipped
                if (typeName is "Slider" or "NumericUpDown" or "ComboBox" or "TextBox" or "AutoCompleteBox")
                {
                    // But don't return the control if the element IS the control itself
                    if (element != current)
                    {
                        return control;
                    }
                    return null;
                }
            }
            current = current.Parent;
        }

        return null;
    }

    private void WrapFocus(NavigationDirection direction)
    {
        if (_topLevel is not Control control)
            return;

        var elements = GetFocusableElements(control).ToList();
        if (elements.Count == 0)
        {
            Logger.Trace<KeyboardNavigationService>("No focusable elements to wrap to");
            return;
        }

        var element = direction switch
        {
            NavigationDirection.Up or NavigationDirection.Left => elements.LastOrDefault(),
            NavigationDirection.Down or NavigationDirection.Right => elements.FirstOrDefault(),
            _ => elements.FirstOrDefault()
        };

        element?.Focus(NavigationMethod.Directional);
        Logger.Debug<KeyboardNavigationService>($"Wrapped focus to: {element?.GetType().Name ?? "null"}");
    }

    private void MoveFocusInDialog(NavigationDirection direction, Control? focused, Control dialog)
    {
        var focusable = GetFocusableElements(dialog).ToList();
        if (focusable.Count == 0)
        {
            Logger.Trace<KeyboardNavigationService>("No focusable elements in dialog");
            return;
        }

        Logger.Trace<KeyboardNavigationService>($"Dialog has {focusable.Count} focusable elements");
        Logger.Trace<KeyboardNavigationService>($"Focusable elements: {string.Join(", ", focusable.Select(f => $"{f.GetType().Name} ({(f as Control)?.Name ?? "unnamed"})"))}");
        Logger.Trace<KeyboardNavigationService>($"Currently focused: {focused?.GetType().Name ?? "null"} ({focused?.Name ?? "unnamed"})");

        if (focused == null || !focusable.Contains(focused))
        {
            Logger.Trace<KeyboardNavigationService>($"Focused element not in list, focusing first");
            var first = focusable.FirstOrDefault();
            first?.Focus(NavigationMethod.Directional);
            Logger.Debug<KeyboardNavigationService>($"Focused first element in dialog: {first?.GetType().Name ?? "null"}");
            return;
        }

        int currentIndex = focusable.IndexOf((InputElement)focused);
        Logger.Trace<KeyboardNavigationService>($"Current index: {currentIndex}");

        if (currentIndex < 0)
        {
            // Fallback to first element
            Logger.Trace<KeyboardNavigationService>("Current index < 0, focusing first");
            var first = focusable.FirstOrDefault();
            first?.Focus(NavigationMethod.Directional);
            return;
        }

        int nextIndex = direction switch
        {
            NavigationDirection.Up or NavigationDirection.Left => currentIndex - 1,
            NavigationDirection.Down or NavigationDirection.Right => currentIndex + 1,
            _ => currentIndex
        };

        Logger.Trace<KeyboardNavigationService>($"Next index: {nextIndex} (direction: {direction})");

        if (nextIndex < 0)
        {
            nextIndex = focusable.Count - 1;
            Logger.Trace<KeyboardNavigationService>("Wrapping to last element in dialog");
        }
        else if (nextIndex >= focusable.Count)
        {
            nextIndex = 0;
            Logger.Trace<KeyboardNavigationService>("Wrapping to first element in dialog");
        }

        focusable[nextIndex].Focus(NavigationMethod.Directional);
        Logger.Debug<KeyboardNavigationService>($"Focused element in dialog: {focusable[nextIndex].GetType().Name} (index {nextIndex})");
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_disposed || !EnableMouseButtons)
            return;

        var properties = e.GetCurrentPoint(_topLevel).Properties;

        if (properties.IsLeftButtonPressed)
        {
            SendKey(Key.Enter);
            Logger.Debug<KeyboardNavigationService>("Mouse left click - sent Enter");
            e.Handled = true;
        }
        else if (properties.IsRightButtonPressed)
        {
            SendKey(Key.Escape);
            Logger.Debug<KeyboardNavigationService>("Mouse right click - sent Escape");
            e.Handled = true;
        }
    }

    private void OnPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (_disposed || !EnableScrollWheel)
            return;

        if (e.Delta.Y > 0)
        {
            MoveFocus(NavigationDirection.Up);
            Logger.Debug<KeyboardNavigationService>("Scroll wheel up");
        }
        else if (e.Delta.Y < 0)
        {
            MoveFocus(NavigationDirection.Down);
            Logger.Debug<KeyboardNavigationService>("Scroll wheel down");
        }

        e.Handled = true;
    }

    private Control? FindOpenDialog()
    {
        if (_topLevel is not Control topLevelControl)
            return null;

        // Search for DialogHost in OverlayLayer (used by FluentAvalonia ContentDialog)
        foreach (var descendant in topLevelControl.GetVisualDescendants())
        {
            var typeName = descendant.GetType().Name;

            // Check for DialogHost (FluentAvalonia wrapper)
            if (typeName == "DialogHost")
            {
                Logger.Trace<KeyboardNavigationService>("Found DialogHost");
                // Found DialogHost, now find the ContentDialog inside it
                if (descendant is Control dialogHost)
                {
                    var contentDialog = FindContentDialogInside(dialogHost);
                    if (contentDialog != null)
                    {
                        Logger.Debug<KeyboardNavigationService>($"Found ContentDialog inside DialogHost: {contentDialog.GetType().Name}");
                        return contentDialog;
                    }
                }
            }

            // Also check for ContentDialog directly
            if (typeName == "ContentDialog")
            {
                Logger.Debug<KeyboardNavigationService>($"Found ContentDialog directly: {descendant.GetType().Name}");
                return descendant as Control;
            }
        }

        Logger.Trace<KeyboardNavigationService>("No open dialog found");
        return null;
    }

    private bool IsAnyComboBoxOpen()
    {
        if (_topLevel is not Control topLevelControl)
            return false;

        foreach (var comboBox in topLevelControl.GetVisualDescendants().OfType<ComboBox>())
        {
            if (comboBox.IsDropDownOpen)
            {
                Logger.Trace<KeyboardNavigationService>($"ComboBox '{comboBox.Name ?? "unnamed"}' dropdown is open");
                return true;
            }
        }

        return false;
    }

    private Control? FindContentDialogInside(Control parent)
    {
        // Check if parent itself is ContentDialog
        if (parent.GetType().Name == "ContentDialog")
            return parent;

        // Check children
        foreach (var descendant in parent.GetVisualDescendants())
        {
            if (descendant.GetType().Name == "ContentDialog")
            {
                return descendant as Control;
            }
        }

        return null;
    }

    private void EnterEditMode(Control control)
    {
        _editModeControl = control;
        if (control is TextBox textBox)
        {
            textBox.SelectAll();
        }
        Logger.Trace<KeyboardNavigationService>($"Entered edit mode for: {control.GetType().Name}");
    }

    private void ExitEditMode()
    {
        if (_editModeControl != null)
        {
            Logger.Trace<KeyboardNavigationService>($"Exited edit mode for: {_editModeControl.GetType().Name}");
            _editModeControl = null;
        }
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
            Logger.Trace<KeyboardNavigationService>($"Scrolled by {delta * scrollAmount}");
        }
    }

    private void SendKey(Key key)
    {
        var focused = _topLevel.FocusManager?.GetFocusedElement() as InputElement;
        if (focused == null)
        {
            Logger.Trace<KeyboardNavigationService>($"SendKey({key}) - no focused element");
            return;
        }

        Logger.Trace<KeyboardNavigationService>($"SendKey({key}) to {focused.GetType().Name}");

        try
        {
            _isSendingKey = true;
            focused.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = key,
                Source = focused,
                Route = RoutingStrategies.Bubble
            });
        }
        finally
        {
            _isSendingKey = false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Logger.Debug<KeyboardNavigationService>("Disposing keyboard navigation service");
        DetachHandlers();
    }
}
