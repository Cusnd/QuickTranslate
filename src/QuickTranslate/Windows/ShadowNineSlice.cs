using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace QuickTranslate.Windows;

internal sealed class ShadowNineSlice : FrameworkElement
{
    public static Thickness Gutter { get; } = new(18, 14, 18, 22);
    private const double Corner = 23;
    private static readonly Queue<(int Dpi, bool IsLight, BitmapSource[] Tiles)> Templates = new(2);
    private readonly DrawingVisual _visual = new();
    private readonly ImageDrawing[] _slices = new ImageDrawing[9];
    private readonly RectangleGeometry _outline = new() { RadiusX = 10.5, RadiusY = 10.5 };
    private readonly GeometryDrawing _surface = new();
    private Rect _card;
    private int _dpi;
    private bool _isLight;

    public ShadowNineSlice()
    {
        AddVisualChild(_visual);
        var drawing = new DrawingGroup();
        for (int i = 0; i < _slices.Length; i++)
        {
            _slices[i] = new ImageDrawing();
            if (i != 4) drawing.Children.Add(_slices[i]);
        }
        _surface.Geometry = _outline;
        SetTheme(ThemeManager.IsLight);
        drawing.Children.Add(_surface);
        using var context = _visual.RenderOpen();
        context.DrawDrawing(drawing);
    }

    protected override int VisualChildrenCount => 1;
    protected override Visual GetVisualChild(int index) => index == 0 ? _visual : throw new ArgumentOutOfRangeException(nameof(index));

    public void SetTheme(bool isLight)
    {
        if (_surface.Brush != null && _isLight == isLight) return;
        _isLight = isLight;
        var top = isLight ? Color.FromRgb(0xD5, 0xDC, 0xE8) : Color.FromRgb(0x47, 0x4E, 0x66);
        var bottom = isLight ? Color.FromRgb(0xBF, 0xC9, 0xDC) : Color.FromRgb(0x2B, 0x2F, 0x3D);
        var stroke = new Pen(new LinearGradientBrush(top, bottom, 90), 1);
        stroke.Freeze();
        var fill = new SolidColorBrush(isLight ? Colors.White : Color.FromRgb(0x1A, 0x1C, 0x23));
        fill.Freeze();
        _surface.Brush = fill;
        _surface.Pen = stroke;
        if (_dpi != 0) UpdateTiles();
    }

    private void UpdateTiles()
    {
        var tiles = TemplateForDpi(_dpi, _isLight);
        for (int i = 0; i < tiles.Length; i++) _slices[i].ImageSource = tiles[i];
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (!_card.IsEmpty && _card.Width > 0) SetCard(_card);
    }

    public void SetCard(Rect card)
    {
        int dpi = (int)Math.Round(VisualTreeHelper.GetDpi(this).PixelsPerInchX);
        if (_dpi != dpi)
        {
            _dpi = dpi;
            UpdateTiles();
        }
        if (card == _card) return;
        _card = card;
        double cx = Math.Min(Corner, card.Width / 2), cy = Math.Min(Corner, card.Height / 2);
        Span<double> x = stackalloc double[] { card.Left - Gutter.Left, card.Left + cx, card.Right - cx, card.Right + Gutter.Right };
        Span<double> y = stackalloc double[] { card.Top - Gutter.Top, card.Top + cy, card.Bottom - cy, card.Bottom + Gutter.Bottom };
        for (int row = 0; row < 3; row++)
            for (int col = 0; col < 3; col++)
            {
                if (row == 1 && col == 1) continue;
                _slices[row*3+col].Rect = new Rect(x[col], y[row], Math.Max(0, x[col+1]-x[col]), Math.Max(0, y[row+1]-y[row]));
            }
        _outline.Rect = new Rect(card.X + .5, card.Y + .5, Math.Max(0, card.Width - 1), Math.Max(0, card.Height - 1));
    }

    internal static BitmapSource[] TemplateForDpi(int dpi) => TemplateForDpi(dpi, false);

    internal static BitmapSource[] TemplateForDpi(int dpi, bool isLight)
    {
        foreach (var entry in Templates)
            if (entry.Dpi == dpi && entry.IsLight == isLight) return entry.Tiles;
        var tiles = Bake(dpi, isLight);
        if (Templates.Count == 2) Templates.Dequeue();
        Templates.Enqueue((dpi, isLight, tiles));
        return tiles;
    }

    private static BitmapSource[] Bake(int dpi, bool isLight)
    {
        double scale = dpi / 96.0;
        int Pixels(double dips) => (int)Math.Round(dips * scale);
        int side = Pixels(Corner), middle = Math.Max(2, Pixels(4));
        int left = Pixels(Gutter.Left), top = Pixels(Gutter.Top);
        int[] x = [0, left + side, left + side + middle, left + 2*side + middle + Pixels(Gutter.Right)];
        int[] y = [0, top + side, top + side + middle, top + 2*side + middle + Pixels(Gutter.Bottom)];
        var rect = new Rect(left/scale, top/scale, (2*side+middle)/scale, (2*side+middle)/scale);
        var group = new ContainerVisual();
        var shadow = isLight ? Color.FromRgb(0x0F, 0x17, 0x2A) : Colors.Black;
        void AddLayer(double blur, double depth, double opacity)
        {
            var fill = new SolidColorBrush(Color.FromArgb((byte)Math.Round(opacity * 255), shadow.R, shadow.G, shadow.B));
            fill.Freeze();
            var visual = new DrawingVisual
            {
                Effect = new BlurEffect { Radius = blur, KernelType = KernelType.Gaussian, RenderingBias = RenderingBias.Quality }
            };
            var shifted = new Rect(rect.X, rect.Y + depth, rect.Width, rect.Height);
            using (var dc = visual.RenderOpen()) dc.DrawRoundedRectangle(fill, null, shifted, 11, 11);
            group.Children.Add(visual);
        }
        if (isLight)
        {
            AddLayer(14, 4, .14);
            AddLayer(4, 1.5, .10);
        }
        else
        {
            AddLayer(13, 3, .31);
            AddLayer(5, 2, .29);
        }
        var bitmap = new RenderTargetBitmap(x[3], y[3], dpi, dpi, PixelFormats.Pbgra32);
        bitmap.Render(group);
        bitmap.Freeze();
        var tiles = new BitmapSource[9];
        for (int row=0; row<3; row++)
            for (int col=0; col<3; col++)
            {
                var tile = new CroppedBitmap(bitmap, new Int32Rect(x[col], y[row], x[col+1]-x[col], y[row+1]-y[row]));
                tile.Freeze();
                tiles[row*3+col] = tile;
            }
        return tiles;
    }
}
