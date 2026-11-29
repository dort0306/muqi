using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Glyph = System.Windows.Shapes.Path;

namespace Muqi.Ui;

public static class Icons
{
    public static readonly DependencyProperty NameProperty = DependencyProperty.RegisterAttached("Name", typeof(string),
        typeof(Icons), new PropertyMetadata(null, AppearanceChanged));
    public static readonly DependencyProperty OnlyProperty = DependencyProperty.RegisterAttached("Only", typeof(bool),
        typeof(Icons), new PropertyMetadata(false, AppearanceChanged));
    public static readonly DependencyProperty FilledProperty = DependencyProperty.RegisterAttached("Filled", typeof(bool),
        typeof(Icons), new PropertyMetadata(false, AppearanceChanged));

    private static readonly Dictionary<(string Name, bool Only, bool Filled), DataTemplate> Templates = [];

    public static string? GetName(DependencyObject target) => (string?)target.GetValue(NameProperty);
    public static void SetName(DependencyObject target, string? value) => target.SetValue(NameProperty, value);
    public static bool GetOnly(DependencyObject target) => (bool)target.GetValue(OnlyProperty);
    public static void SetOnly(DependencyObject target, bool value) => target.SetValue(OnlyProperty, value);
    public static bool GetFilled(DependencyObject target) => (bool)target.GetValue(FilledProperty);
    public static void SetFilled(DependencyObject target, bool value) => target.SetValue(FilledProperty, value);

    private static void AppearanceChanged(DependencyObject element, DependencyPropertyChangedEventArgs _)
    {
        if (element is not Button button) return;
        if (GetName(button) is not { } name || !LucidePaths.Paths.TryGetValue(name, out var path))
        {
            button.ClearValue(ContentControl.ContentTemplateProperty);
            return;
        }

        bool only = GetOnly(button);
        bool filled = GetFilled(button);
        var key = (name, only, filled);
        if (!Templates.TryGetValue(key, out var template))
        {
            var geometry = Geometry.Parse(path);
            geometry.Freeze();
            var row = new FrameworkElementFactory(typeof(StackPanel));
            row.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);

            var icon = new FrameworkElementFactory(typeof(Viewbox));
            icon.SetValue(FrameworkElement.WidthProperty, 16d);
            icon.SetValue(FrameworkElement.HeightProperty, 16d);
            icon.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            var canvas = new FrameworkElementFactory(typeof(Canvas));
            canvas.SetValue(FrameworkElement.WidthProperty, 24d);
            canvas.SetValue(FrameworkElement.HeightProperty, 24d);
            var glyph = new FrameworkElementFactory(typeof(Glyph));
            glyph.SetValue(Glyph.DataProperty, geometry);
            glyph.SetBinding(filled ? Glyph.FillProperty : Glyph.StrokeProperty, new Binding(nameof(Button.Foreground))
                { RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Button), 1) });
            glyph.SetValue(Glyph.StrokeThicknessProperty, 2d);
            glyph.SetValue(Glyph.StrokeStartLineCapProperty, PenLineCap.Round);
            glyph.SetValue(Glyph.StrokeEndLineCapProperty, PenLineCap.Round);
            glyph.SetValue(Glyph.StrokeLineJoinProperty, PenLineJoin.Round);
            canvas.AppendChild(glyph);
            icon.AppendChild(canvas);
            row.AppendChild(icon);

            if (!only)
            {
                var label = new FrameworkElementFactory(typeof(TextBlock));
                label.SetBinding(TextBlock.TextProperty, new Binding());
                label.SetValue(FrameworkElement.MarginProperty, new Thickness(7, 0, 0, 0));
                label.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
                row.AppendChild(label);
            }
            template = new DataTemplate { VisualTree = row };
            Templates.Add(key, template);
        }
        button.ContentTemplate = template;
    }
}
