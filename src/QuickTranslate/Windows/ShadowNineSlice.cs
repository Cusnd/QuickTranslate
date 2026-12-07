using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace QuickTranslate.Windows;

internal sealed class ShadowNineSlice : FrameworkElement
{
    public static Thickness Gutter { get; } = new(64, 48, 64, 84);
    public const double CompactRadius = 22;
    public const double ExpandedRadius = 16;
    private const double Corner = 72;
    // In a short pill the top and bottom of the blurred mask overlap. A single
    // tall-card texture would cast too much shadow beneath it and at its sides.
    private static readonly int[] ProfileHeights = [46, 54, 64, 80, 104, 144];
    private sealed class Templates(int dpi, bool isLight)
    {
        internal int Dpi => dpi;
        internal bool IsLight => isLight;
        private readonly BitmapSource[]?[] _profiles = new BitmapSource[ProfileHeights.Length][];
        private int _users;
        private CancellationTokenSource? _worker;

        internal BitmapSource[] Get(int index, CancellationToken token = default)
        {
            var tiles = Volatile.Read(ref _profiles[index]);
            if (tiles != null) return tiles;
            tiles = Bake(dpi, isLight, ProfileHeights[index], token);
            token.ThrowIfCancellationRequested();
            return Interlocked.CompareExchange(ref _profiles[index], tiles, null) ?? tiles;
        }

        internal void Acquire()
        {
            lock (_profiles)
            {
                _users++;
                StartWarmup();
            }
        }

        // Called under the entry lock. A reacquire during cancellation resumes after that worker exits.
        private void StartWarmup()
        {
            if (_users == 0 || _worker != null || Array.IndexOf(_profiles, null) < 0) return;
            var worker = _worker = new CancellationTokenSource();
            _ = Task.Run(() =>
            {
                try
                {
                    for (int i = 0; i < _profiles.Length; i++)
                    {
                        worker.Token.ThrowIfCancellationRequested();
                        Get(i, worker.Token);
                    }
                }
                catch (OperationCanceledException) when (worker.IsCancellationRequested) { }
                finally
                {
                    lock (_profiles)
                    {
                        _worker = null;
                        if (worker.IsCancellationRequested) StartWarmup();
                        worker.Dispose();
                    }
                }
            });
        }

        internal void Release()
        {
            lock (_profiles)
                if (--_users == 0) _worker?.Cancel();
        }

        internal int ReadyCount
        {
            get
            {
                int count = 0;
                for (int i = 0; i < _profiles.Length; i++)
                    if (Volatile.Read(ref _profiles[i]) != null) count++;
                return count;
            }
        }
    }
    private static readonly Queue<Templates> Cache = new(2);
    private Templates? _templates;
    private Templates? _warming;
    private int _profile = -1;
    private readonly DrawingVisual _visual = new();
    private readonly ImageDrawing[] _slices = new ImageDrawing[9];
    private readonly RectangleGeometry _outline = new() { RadiusX = CompactRadius - .5, RadiusY = CompactRadius - .5 };
    private readonly GeometryDrawing _surface = new();
    private Rect _card;
    private double _radius = CompactRadius;
    private int _dpi;
    private bool _isLight;

    public ShadowNineSlice()
    {
        AddVisualChild(_visual);
        IsVisibleChanged += (_, _) => UpdateWarmup();
        RenderOptions.SetBitmapScalingMode(_visual, BitmapScalingMode.Linear);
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
        var fill = new SolidColorBrush(isLight ? Colors.White : Color.FromRgb(0x19, 0x1A, 0x1E));
        fill.Freeze();
        _surface.Brush = fill;
        _surface.Pen = null;
        if (_dpi != 0) UpdateTiles(_card.Height);
    }

    private void UpdateTiles(double height)
    {
        var templates = _templates;
        if (templates == null || templates.Dpi != _dpi || templates.IsLight != _isLight)
            templates = GetTemplates(_dpi, _isLight);
        int profile = 0;
        while (profile + 1 < ProfileHeights.Length && height >= (ProfileHeights[profile] + ProfileHeights[profile + 1]) * .5)
            profile++;
        if (ReferenceEquals(templates, _templates) && profile == _profile) return;
        _templates = templates;
        _profile = profile;
        var tiles = templates.Get(profile);
        for (int i = 0; i < tiles.Length; i++) _slices[i].ImageSource = tiles[i];
        UpdateWarmup();
    }

    private void UpdateWarmup()
    {
        var active = IsVisible ? _templates : null;
        if (_warming == active) return;
        _warming?.Release();
        _warming = active;
        _warming?.Acquire();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (!_card.IsEmpty && _card.Width > 0) SetCard(_card, _radius);
    }

    public void SetCard(Rect card, double radius = CompactRadius)
    {
        int dpi = (int)Math.Round(VisualTreeHelper.GetDpi(this).PixelsPerInchX);
        bool dpiChanged = _dpi != dpi;
        _dpi = dpi;
        double clamped = Math.Clamp(radius, 0, Math.Min(card.Width, card.Height) * .5);
        if (!dpiChanged && card == _card && Math.Abs(clamped - _radius) < .001) return;
        UpdateTiles(card.Height);
        _card = card;
        _radius = clamped;
        double cx = Math.Min(Corner, card.Width / 2), cy = Math.Min((ProfileHeights[_profile] - 2) * .5, card.Height / 2);
        double scale = dpi / 96.0;
        double Snap(double dip) => Math.Round(dip * scale) / scale;
        Span<double> x = stackalloc double[] { Snap(card.Left - Gutter.Left), Snap(card.Left + cx), Snap(card.Right - cx), Snap(card.Right + Gutter.Right) };
        Span<double> y = stackalloc double[] { Snap(card.Top - Gutter.Top), Snap(card.Top + cy), Snap(card.Bottom - cy), Snap(card.Bottom + Gutter.Bottom) };
        for (int row = 0; row < 3; row++)
            for (int col = 0; col < 3; col++)
            {
                if (row == 1 && col == 1) continue;
                _slices[row*3+col].Rect = new Rect(x[col], y[row], Math.Max(0, x[col+1]-x[col]), Math.Max(0, y[row+1]-y[row]));
            }
        double outlineRadius = Math.Max(0, clamped - .5);
        _outline.RadiusX = outlineRadius;
        _outline.RadiusY = outlineRadius;
        _outline.Rect = new Rect(card.X + .5, card.Y + .5, Math.Max(0, card.Width - 1), Math.Max(0, card.Height - 1));
    }

    internal static BitmapSource[] TemplateForDpi(int dpi) => TemplateForDpi(dpi, false);

    internal static BitmapSource[] TemplateForDpi(int dpi, bool isLight) => GetTemplates(dpi, isLight).Get(0);
    internal int CachedProfiles => _templates?.ReadyCount ?? 0;

    private static Templates GetTemplates(int dpi, bool isLight)
    {
        lock (Cache)
        {
            foreach (var entry in Cache)
                if (entry.Dpi == dpi && entry.IsLight == isLight) return entry;
            var templates = new Templates(dpi, isLight);
            if (Cache.Count == 2) Cache.Dequeue();
            Cache.Enqueue(templates);
            return templates;
        }
    }

    private static BitmapSource[] Bake(int dpi, bool isLight, int height, CancellationToken token)
    {
        // Soft shadow masks have no sharp edges. At integer zooms, one sample per DIP
        // retains the falloff and avoids quadrupling the bitmap cache at 200%.
        double textureDpi = (double)dpi / Math.Max(1, dpi / 96);
        double scale = textureDpi / 96.0;
        int Pixels(double dips) => (int)Math.Round(dips * scale);
        int side = Pixels(Corner), middle = Math.Max(2, Pixels(2));
        int left = Pixels(Gutter.Left), top = Pixels(Gutter.Top);
        int[] x = [0, left + side, left + side + middle, left + 2*side + middle + Pixels(Gutter.Right)];
        int verticalSide = Pixels((height - 2) * .5), cardHeight = Pixels(height);
        int[] y = [0, top + verticalSide, top + cardHeight - verticalSide, top + cardHeight + Pixels(Gutter.Bottom)];
        var shadow = isLight ? Color.FromRgb(0x0F, 0x17, 0x2A) : Colors.Black;
        int width = x[3], rows = y[3];
        // The mask is horizontally symmetric; reflect its left half when emitting the bitmap.
        int half = (width + 1) / 2;
        var ambient = new float[half * rows];
        var contact = new float[ambient.Length];
        var pixels = new byte[width * rows * 4];
        void BlurLayer(float[] mask, double blur, double drop, double spread)
        {
            // The output buffer is unused until both masks have finished blurring.
            var scratch = MemoryMarshal.Cast<byte, float>(pixels);
            double radius = ((height == ProfileHeights[0] ? CompactRadius : ExpandedRadius) + spread) * scale;
            double innerTop = top + (drop - spread) * scale, innerBottom = top + (height + drop + spread) * scale;
            for (int row = (int)Math.Floor(innerTop); row < Math.Ceiling(innerBottom); row++)
            {
                double verticalCoverage = Math.Min(row + 1, innerBottom) - Math.Max(row, innerTop);
                double dy = Math.Max(0, Math.Max(innerTop + radius - row - .5, row + .5 - (innerBottom - radius)));
                double edge = left - spread * scale + radius - Math.Sqrt(Math.Max(0, radius * radius - dy * dy));
                int start = (int)Math.Floor(edge);
                mask[row * half + start] = (float)((start + 1 - edge) * verticalCoverage);
                mask.AsSpan(row * half + start + 1, half - start - 1).Fill((float)verticalCoverage);
            }

            // Three sliding box filters approximate the CSS Gaussian (sigma = blur / 2).
            // Compute in device pixels: WPF BlurEffect caps its support at high display scales.
            double sigma = blur * scale / 2;
            int narrow = (int)Math.Floor(Math.Sqrt(4 * sigma * sigma + 1));
            if (narrow % 2 == 0) narrow--;
            int narrowPasses = (int)Math.Round((12 * sigma * sigma - 3 * narrow * narrow - 12 * narrow - 9) / (-4 * narrow - 4));
            for (int pass = 0; pass < 3; pass++)
            {
                token.ThrowIfCancellationRequested();
                int boxRadius = (narrow + (pass < narrowPasses ? 0 : 2)) / 2;
                for (int row = 0; row < rows; row++)
                    BlurLine(mask, scratch, row * half, half, 1, boxRadius, extendEnd: true);
                for (int col = 0; col < half; col++)
                    BlurLine(scratch, mask, col, rows, half, boxRadius, extendEnd: false);
            }
        }
        BlurLayer(ambient, isLight ? 40 : 44, isLight ? 18 : 20, -10);
        BlurLayer(contact, isLight ? 12 : 14, isLight ? 4 : 6, isLight ? -2 : -4);
        float ambientOpacity = isLight ? .12f : .56f, contactOpacity = isLight ? .05f : .28f;
        for (int row = 0; row < rows; row++)
        {
            for (int col = 0; col < width; col++)
            {
                int sample = row * half + Math.Min(col, width - 1 - col);
                float a = ambient[sample] * ambientOpacity, b = contact[sample] * contactOpacity;
                float alpha = a + b * (1 - a);
                int index = (row * width + col) * 4;
                pixels[index] = (byte)Math.Round(shadow.B * alpha);
                pixels[index + 1] = (byte)Math.Round(shadow.G * alpha);
                pixels[index + 2] = (byte)Math.Round(shadow.R * alpha);
                pixels[index + 3] = (byte)Math.Round(255 * alpha);
            }
        }
        var bitmap = BitmapSource.Create(width, rows, textureDpi, textureDpi, PixelFormats.Pbgra32, null, pixels, width * 4);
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

    private static void BlurLine(ReadOnlySpan<float> source, Span<float> target, int start, int count, int stride, int radius, bool extendEnd)
    {
        float sum = 0, weight = 1f / (2 * radius + 1);
        for (int i = 0; i <= radius; i++) sum += source[start + i * stride];
        float tail = extendEnd ? source[start + (count - 1) * stride] : 0;
        int leaving = start - radius * stride, entering = start + (radius + 1) * stride;
        for (int i = 0, dest = start; i < count; i++, dest += stride, leaving += stride, entering += stride)
        {
            target[dest] = sum * weight;
            if (i >= radius) sum -= source[leaving];
            sum += i + radius + 1 < count ? source[entering] : tail;
        }
    }
}

internal sealed class CardRimOverlay : FrameworkElement
{
    private readonly DrawingVisual _visual = new();
    private readonly RectangleGeometry _outer = new();
    private readonly RectangleGeometry _inner = new();
    private readonly GeometryDrawing _border = new();
    private readonly GeometryDrawing _specular = new();
    private Rect _card;
    private double _radius = ShadowNineSlice.CompactRadius;
    private bool _isLight;

    public CardRimOverlay()
    {
        AddVisualChild(_visual);
        _border.Geometry = _outer;
        var inset = new GeometryGroup { Transform = new TranslateTransform(0, 1) };
        inset.Children.Add(_inner);
        _specular.Geometry = new CombinedGeometry(GeometryCombineMode.Exclude, _inner, inset);
        var drawing = new DrawingGroup();
        drawing.Children.Add(_specular);
        drawing.Children.Add(_border);
        SetTheme(ThemeManager.IsLight);
        using var context = _visual.RenderOpen();
        context.DrawDrawing(drawing);
    }

    protected override int VisualChildrenCount => 1;
    protected override Visual GetVisualChild(int index) => index == 0 ? _visual : throw new ArgumentOutOfRangeException(nameof(index));

    public void SetTheme(bool isLight)
    {
        if (_border.Pen != null && _isLight == isLight) return;
        _isLight = isLight;
        var borderColor = isLight ? Color.FromRgb(0xEC, 0xEE, 0xF0) : Color.FromRgb(0x2B, 0x2C, 0x30);
        var borderPen = new Pen(new SolidColorBrush(borderColor), 1);
        borderPen.Freeze();
        _border.Pen = borderPen;

        var highlight = new SolidColorBrush(Color.FromArgb(isLight ? (byte)242 : (byte)20, 255, 255, 255));
        highlight.Freeze();
        _specular.Brush = highlight;
    }

    public void SetCard(Rect card, double radius)
    {
        double clamped = Math.Clamp(radius, 0, Math.Min(card.Width, card.Height) * .5);
        if (card == _card && Math.Abs(clamped - _radius) < .001) return;
        _card = card;
        _radius = clamped;
        double outerRadius = Math.Max(0, clamped - .5);
        _outer.RadiusX = outerRadius;
        _outer.RadiusY = outerRadius;
        _outer.Rect = new Rect(card.X + .5, card.Y + .5, Math.Max(0, card.Width - 1), Math.Max(0, card.Height - 1));

        double innerRadius = Math.Max(0, clamped - 1);
        _inner.RadiusX = innerRadius;
        _inner.RadiusY = innerRadius;
        _inner.Rect = new Rect(card.X + 1, card.Y + 1, Math.Max(0, card.Width - 2), Math.Max(0, card.Height - 2));
    }
}
