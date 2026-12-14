using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ClipForge.App.Services;
using ClipForge.Core.Hotkeys;

namespace ClipForge.App.Views;

/// <summary>
/// Turns a text box into a shortcut box (Settings, Profiles, Setup) with <c>views:HotkeyCapture.IsShortcutBox="True"</c>.
/// </summary>
/// <remarks>
/// Windows gives a registered shortcut to the app that registered it and to no one else, so while ClipForge's own
/// shortcuts are on, a box never sees them: pressing one would save a clip instead. They're off while a box has focus.
/// </remarks>
internal static class HotkeyCapture
{
    public static readonly DependencyProperty IsShortcutBoxProperty = DependencyProperty.RegisterAttached(
        "IsShortcutBox", typeof(bool), typeof(HotkeyCapture), new PropertyMetadata(false, OnIsShortcutBoxChanged));

    public static bool GetIsShortcutBox(DependencyObject element) => (bool)element.GetValue(IsShortcutBoxProperty);
    public static void SetIsShortcutBox(DependencyObject element, bool value) => element.SetValue(IsShortcutBoxProperty, value);

    /// <summary>The box the shortcuts are off for.</summary>
    private static TextBox? s_active;

    private static AppServices? Services => (Application.Current as App)?.Services;

    private static void OnIsShortcutBoxChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not TextBox box || e.NewValue is not true)
            return;
        box.PreviewKeyDown += (_, args) => OnKeyDown(box, args);
        box.GotKeyboardFocus += (_, _) =>
        {
            s_active = box;
            Services?.SuspendHotkeys();
        };
        // Also raised when the window loses focus, so alt-tabbing back to a game turns the shortcuts on again.
        box.LostKeyboardFocus += (_, _) => Release(box);
        // A page that goes away with a focused box on it doesn't always raise the event above.
        box.Unloaded += (_, _) => Release(box);
    }

    private static void Release(TextBox box)
    {
        if (s_active != box)
            return;
        s_active = null;
        Services?.ResumeHotkeys();
    }

    /// <summary>
    /// Shortcut capture: the box records the pressed combination instead of
    /// typing text. Backspace/Delete clears (unbinds) the action.
    /// </summary>
    private static void OnKeyDown(TextBox box, KeyEventArgs e)
    {
        e.Handled = true;
        // Alt combos arrive as Key.System with the real key in SystemKey.
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.Tab)
        {
            e.Handled = false; // keep keyboard navigation working
            return;
        }
        if (key is Key.Back or Key.Delete && Keyboard.Modifiers == ModifierKeys.None)
        {
            box.Text = "";
            return;
        }
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
            return; // wait for the main key

        var modifiers = HotkeyModifiers.None;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) modifiers |= HotkeyModifiers.Control;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) modifiers |= HotkeyModifiers.Alt;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) modifiers |= HotkeyModifiers.Shift;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Windows)) modifiers |= HotkeyModifiers.Windows;
        var gesture = new HotkeyGesture(modifiers, KeyInterop.VirtualKeyFromKey(key));
        box.Text = gesture.ToString();
        box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
    }
}
