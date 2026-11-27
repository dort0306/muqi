using System.Windows;
using System.Windows.Input;

namespace Muqi.Ui;

public static class FocusFeedback
{
    public static readonly DependencyProperty KeyboardInputProperty = DependencyProperty.RegisterAttached(
        "KeyboardInput", typeof(bool), typeof(FocusFeedback), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));

    public static bool GetKeyboardInput(DependencyObject element) => (bool)element.GetValue(KeyboardInputProperty);
    public static void SetKeyboardInput(DependencyObject element, bool value) => element.SetValue(KeyboardInputProperty, value);

    internal static void Track(Window window)
    {
        window.AddHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler((_, _) => SetKeyboardInput(window, true)), true);
        window.AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler((_, _) => SetKeyboardInput(window, false)), true);
    }
}
