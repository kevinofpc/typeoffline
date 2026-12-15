using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace VoiceInput.App;

/// <summary>
/// v1.8.0 原生 WPF 矢量线性图标库（基于 24×24 ViewBox 几何路径，125%/150%/200% DPI 绝对锐利，零位图发虚、零 Emoji 割裂）。
/// </summary>
public static class VectorIcons
{
    public static readonly Geometry Mic = Parse("M12,2.5 A3,3 0 0 0 9,5.5 L9,11.5 A3,3 0 0 0 15,11.5 L15,5.5 A3,3 0 0 0 12,2.5 Z M5.5,10.5 A6.5,6.5 0 0 0 18.5,10.5 M12,17 L12,21 M8.8,21 L15.2,21");
    public static readonly Geometry Clock = Parse("M12,3 A9,9 0 1 0 12,21 A9,9 0 1 0 12,3 Z M12,7.5 L12,12.2 L15.4,14");
    public static readonly Geometry Book = Parse("M5,4.5 A2,2 0 0 1 7,2.5 L18.5,2.5 L18.5,19.5 L7,19.5 A2,2 0 0 0 5,21.5 Z M5,4.5 L5,21.5 M8.5,7.5 L15,7.5 M8.5,11.5 L13.5,11.5");
    public static readonly Geometry Sliders = Parse("M4,7 L10,7 M14,7 L20,7 M12,5 A2,2 0 1 0 12,9 A2,2 0 1 0 12,5 Z M4,17 L8,17 M12,17 L20,17 M10,15 A2,2 0 1 0 10,19 A2,2 0 1 0 10,15 Z");
    public static readonly Geometry Shield = Parse("M12,2.5 L19.5,5.5 L19.5,11.5 C19.5,16.2 16.3,19.8 12,21.5 C7.7,19.8 4.5,16.2 4.5,11.5 L4.5,5.5 Z M9,12 L11.2,14.2 L15.5,9.8");
    public static readonly Geometry Search = Parse("M11,4 A7,7 0 1 0 11,18 A7,7 0 1 0 11,4 Z M16.2,16.2 L20.5,20.5");
    public static readonly Geometry Copy = Parse("M9,9 L19,9 L19,19 L9,19 Z M5,15 L5,5 L15,5");
    public static readonly Geometry Compare = Parse("M4,7 L16,7 M12.5,3.8 L16,7 L12.5,10.2 M20,17 L8,17 M11.5,13.8 L8,17 L11.5,20.2");
    public static readonly Geometry Edit = Parse("M15.5,4.5 L19.5,8.5 L9,19 L4.5,19.5 L5,15 Z");
    public static readonly Geometry Trash = Parse("M4,6.5 L20,6.5 M9,6.5 L9,4.2 L15,4.2 L15,6.5 M6.5,6.5 L7.5,20 L16.5,20 L17.5,6.5 M10,10.5 L10,16.5 M14,10.5 L14,16.5");
    public static readonly Geometry Refresh = Parse("M19.5,12 A7.5,7.5 0 1 1 17.2,6.6 M19.5,4 L19.5,8 L15.5,8");
    public static readonly Geometry Close = Parse("M6,6 L18,18 M18,6 L6,18");
    public static readonly Geometry Check = Parse("M5,12.5 L10,17.5 L19,7.5");
    public static readonly Geometry ChevronUpDown = Parse("M8,9.5 L12,5.5 L16,9.5 M8,14.5 L12,18.5 L16,14.5");
    public static readonly Geometry ChevronRight = Parse("M9.5,6 L15.5,12 L9.5,18");
    public static readonly Geometry Plus = Parse("M12,5 L12,19 M5,12 L19,12");
    public static readonly Geometry Import = Parse("M12,4 L12,15 M8,11 L12,15 L16,11 M4.5,17.5 L4.5,19.5 L19.5,19.5 L19.5,17.5");
    public static readonly Geometry Export = Parse("M12,15 L12,4 M8,8 L12,4 L16,8 M4.5,17.5 L4.5,19.5 L19.5,19.5 L19.5,17.5");
    public static readonly Geometry Sparkle = Parse("M12,3 L14,9.5 L20.5,11.5 L14,13.5 L12,20 L10,13.5 L3.5,11.5 L10,9.5 Z");

    private static Geometry Parse(string data)
    {
        var g = Geometry.Parse(data);
        g.Freeze();
        return g;
    }

    /// <summary>创建抗锯齿线性矢量图标控件。</summary>
    public static Viewbox Stroke(Geometry geometry, double size, Brush brush, double strokeThickness = 1.8, Thickness? margin = null)
    {
        var path = new System.Windows.Shapes.Path
        {
            Data = geometry,
            Stroke = brush,
            StrokeThickness = strokeThickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Width = 24,
            Height = 24,
        };
        var vb = new Viewbox
        {
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            Child = path,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        if (margin.HasValue) vb.Margin = margin.Value;
        return vb;
    }

    public static Viewbox Stroke(Geometry geometry, Brush brush, double size = 16, double strokeThickness = 1.8) =>
        Stroke(geometry, size, brush, strokeThickness, null);

    /// <summary>更新由 <see cref="Stroke"/> 创建的图标颜色。</summary>
    public static void SetStrokeBrush(Viewbox icon, Brush brush)
    {
        if (icon.Child is System.Windows.Shapes.Path p) p.Stroke = brush;
    }

    /// <summary>绘制 typeoffline 品牌圆角蓝标（与官网统一：蓝紫渐变圆角方底 + 白色话筒图标，高分屏绝对清晰）。</summary>
    public static Border BrandMark(double size = 28)
    {
        var bg = new LinearGradientBrush(new GradientStopCollection
        {
            new GradientStop(Color.FromRgb(0x3B, 0x82, 0xF6), 0.0),
            new GradientStop(Color.FromRgb(0x33, 0x70, 0xFF), 0.58),
            new GradientStop(Color.FromRgb(0x4F, 0x46, 0xE5), 1.0),
        }, new Point(0, 0), new Point(1, 1));
        bg.Freeze();

        var canvas = new Canvas { Width = 24, Height = 24 };
        var capsule = new Rectangle
        {
            Width = 6,
            Height = 11,
            RadiusX = 3,
            RadiusY = 3,
            Fill = Brushes.White,
        };
        Canvas.SetLeft(capsule, 9);
        Canvas.SetTop(capsule, 3);
        canvas.Children.Add(capsule);

        var stand = new System.Windows.Shapes.Path
        {
            Data = Parse("M5.5,11.5 A6.5,6.5 0 0 0 18.5,11.5 M12,18 L12,21 M9,21 L15,21"),
            Stroke = Brushes.White,
            StrokeThickness = 2.1,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
        };
        canvas.Children.Add(stand);

        var icon = new Viewbox
        {
            Width = size * 0.58,
            Height = size * 0.58,
            Stretch = Stretch.Uniform,
            Child = canvas,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        return new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size * 0.30),
            Background = bg,
            Child = icon,
            VerticalAlignment = VerticalAlignment.Center,
            SnapsToDevicePixels = true,
        };
    }
}
