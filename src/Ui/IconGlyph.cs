using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace Muqi.Ui;

/// <summary>
/// Draws one Lucide outline glyph. Buttons use <see cref="Icons"/> to compose icon and caption,
/// while layout surfaces (navigation items, section headers, empty states) need a bare glyph.
/// </summary>
public sealed class IconGlyph : FrameworkElement
{
    private static readonly Dictionary<string, Geometry> Geometries = new(StringComparer.Ordinal);

    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(nameof(Glyph), typeof(string),
        typeof(IconGlyph), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, GlyphChanged));
    public static readonly DependencyProperty ForegroundProperty = TextElement.ForegroundProperty.AddOwner(typeof(IconGlyph),
        new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.Inherits));

    public string? Glyph
    {
        get => (string?)GetValue(GlyphProperty);
        set => SetValue(GlyphProperty, value);
    }

    public Brush Foreground
    {
        get => (Brush)GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) => new(16, 16);

    private static void GlyphChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is IconGlyph glyph) glyph.InvalidateMeasure();
    }

    protected override void OnRender(DrawingContext drawing)
    {
        if (Glyph is not { } name || GeometryFor(name) is not { } geometry) return;
        double scale = Math.Min(ActualWidth, ActualHeight) / 24;
        if (!(scale > 0)) return;
        var pen = new Pen(Foreground, 2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        pen.Freeze();
        drawing.PushTransform(new TranslateTransform((ActualWidth - 24 * scale) / 2, (ActualHeight - 24 * scale) / 2));
        drawing.PushTransform(new ScaleTransform(scale, scale));
        drawing.DrawGeometry(null, pen, geometry);
        drawing.Pop();
        drawing.Pop();
    }

    private static Geometry? GeometryFor(string name)
    {
        if (Geometries.TryGetValue(name, out var cached)) return cached;
        if (!LucidePaths.Paths.TryGetValue(name, out var path)) return null;
        var geometry = Geometry.Parse(path);
        geometry.Freeze();
        Geometries[name] = geometry;
        return geometry;
    }
}
