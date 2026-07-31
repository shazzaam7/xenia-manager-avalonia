namespace XeniaManager.Core.Models.InputListener;

/// <summary>
/// Represents navigation actions for keyboard, mouse, and gamepad input.
/// </summary>
public enum NavAction
{
    /// <summary>
    /// Navigate up (Arrow Up, W, D-pad Up, Left Stick Up)
    /// </summary>
    Up,

    /// <summary>
    /// Navigate down (Arrow Down, S, D-pad Down, Left Stick Down)
    /// </summary>
    Down,

    /// <summary>
    /// Navigate left (Arrow Left, A, D-pad Left, Left Stick Left)
    /// </summary>
    Left,

    /// <summary>
    /// Navigate right (Arrow Right, D, D-pad Right, Left Stick Right)
    /// </summary>
    Right,

    /// <summary>
    /// Accept/Confirm action (Enter, Space, Left Click, A/Cross button, Start)
    /// </summary>
    Accept,

    /// <summary>
    /// Back/Cancel action (Escape, Backspace, Right Click, B/Circle button, Back/Select)
    /// </summary>
    Back,

    /// <summary>
    /// Scroll up (Ctrl+Arrow Up, Ctrl+W, Left Bumper, Left Trigger)
    /// </summary>
    ScrollUp,

    /// <summary>
    /// Scroll down (Ctrl+Arrow Down, Ctrl+S, Right Bumper, Right Trigger)
    /// </summary>
    ScrollDown
}
