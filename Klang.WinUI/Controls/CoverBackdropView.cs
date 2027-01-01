using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics.DirectX;
using Klang_WinUI.Services;

namespace Klang_WinUI.Controls;

/// <summary>
/// 主界面的“专辑封面”背景：封面放大铺满窗口、高斯模糊，再叠一层压暗（浅色主题是提亮）的颜色，保证文字看得清。
/// 每首歌只在换封面时模糊一次，得到一张小图；只有过渡的那一秒和窗口改变大小时才重画，平时不占用显卡。
/// 没有封面时淡出，露出窗口自己的云母背景。
///
/// 必须画在 SwapChainPanel 上，不能用 XAML 图片或合成层的 Visual：歌词也画在 SwapChainPanel 上，
/// WinUI 会把它下面的其他内容挖空、直接露出窗口底色，歌词区就成了一块没有封面的方块。
/// 两个 SwapChainPanel 之间能正确叠加（沉浸模式的背景和歌词就是这样）。
/// </summary>
public sealed class CoverBackdropView : Grid
{
    private const int Side = 512;            // 模糊后的图很平滑，这个尺寸放大到全屏也看不出来
    private const double FadeSeconds = 0.9;
    private const float ChainDpi = 48;       // 同样因为画面平滑，按一半分辨率画就够

    private readonly CanvasSwapChainPanel _panel = new();
    private CanvasSwapChain? _chain;
    private CanvasBitmap? _from, _to;        // 过渡的起点和终点；null = 透明（没有封面）
    private byte[]? _toPixels;               // 终点图的像素：显卡重置后用它重建
    private double _t = 1;                   // 过渡进度 0–1
    private bool _fading;
    private readonly System.Diagnostics.Stopwatch _clock = new();

    private bool _enabled;
    private string? _path;
    private int _seq;

    public CoverBackdropView()
    {
        IsHitTestVisible = false;
        Visibility = Visibility.Collapsed;
        Children.Add(_panel);
        SizeChanged += (s, e) => Draw();
        ActualThemeChanged += (s, e) => Refresh();
        Unloaded += (s, e) => StopFade();
    }

    /// <summary>开 / 关这个背景。</summary>
    public void SetEnabled(bool enabled)
    {
        if (_enabled == enabled) return;
        _enabled = enabled;
        Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        if (enabled) { _ = RenderAsync(animate: true); return; }
        _seq++;
        StopFade();
        ReleaseChain();
        _from?.Dispose();
        _to?.Dispose();
        _from = _to = null;
        _toPixels = null;
        _t = 1;
    }

    /// <summary>换封面。waitForCover：这首是云端歌曲、封面还在下载，先留着上一张，免得闪一下空背景。</summary>
    public async void SetCover(string? path, bool waitForCover)
    {
        if (path != null && !File.Exists(path)) path = null;
        if (path == _path) return;
        _path = path;
        if (!_enabled) return;
        if (path == null && waitForCover)
        {
            int seq = ++_seq;
            await Task.Delay(2500);
            if (seq != _seq) return;
        }
        await RenderAsync(animate: true);
    }

    /// <summary>设置里拖动滑块、切换深浅色后立即重新生成（一次约几十毫秒）。</summary>
    public void Refresh()
    {
        if (_enabled) _ = RenderAsync(animate: false);
    }

    private async Task RenderAsync(bool animate)
    {
        int seq = ++_seq;
        var path = _path;
        byte[]? pixels = null;
        if (path != null)
        {
            float blur = BlurFor(StateService.Instance.State.CoverBackdropBlur);
            int dim = StateService.Instance.State.CoverBackdropDim;
            bool dark = ActualTheme == ElementTheme.Dark;
            try { pixels = await Task.Run(() => Render(path, blur, dim, dark)); }
            catch (Exception ex) { App.LogError("Cover backdrop", ex.Message); }   // 图打不开：当作没有封面
            if (seq != _seq || !_enabled) return;   // 期间又换了歌，或者关掉了
        }
        Show(pixels, animate);
    }

    /// <summary>过渡到一张新图（null = 淡出）。上一次还没过渡完时，从此刻的画面接着走，不会跳。</summary>
    private void Show(byte[]? pixels, bool animate)
    {
        if (pixels == null && _toPixels == null && _t >= 1) return;   // 本来就没有
        try
        {
            var device = CanvasDevice.GetSharedDevice();
            CanvasBitmap? start = null;
            if (animate && (_from != null || _to != null))
            {
                var now = new CanvasRenderTarget(device, Side, Side, 96);
                using (var ds = now.CreateDrawingSession())
                {
                    ds.Clear(Microsoft.UI.Colors.Transparent);
                    DrawLayers(ds, new Windows.Foundation.Rect(0, 0, Side, Side));
                }
                start = now;
            }
            _from?.Dispose();
            _to?.Dispose();
            _from = start;
            _to = BitmapOf(device, pixels);
        }
        catch (Exception ex) when (CanvasDevice.GetSharedDevice().IsDeviceLost(ex.HResult))
        {
            _from = _to = null;   // 显卡重置了：不做过渡，Draw 里会重建
        }
        _toPixels = pixels;
        _t = animate ? 0 : 1;
        if (animate) StartFade(); else { StopFade(); Draw(); }
    }

    private static CanvasBitmap? BitmapOf(CanvasDevice device, byte[]? pixels) =>
        pixels == null ? null : CanvasBitmap.CreateFromBytes(device, pixels, Side, Side, DirectXPixelFormat.B8G8R8A8UIntNormalized, 96);

    private void StartFade()
    {
        _clock.Restart();
        if (_fading) return;
        _fading = true;
        CompositionTarget.Rendering += OnFrame;
    }

    private void StopFade()
    {
        if (!_fading) return;
        _fading = false;
        CompositionTarget.Rendering -= OnFrame;
    }

    private void OnFrame(object? sender, object e)
    {
        _t = Math.Min(1, _clock.Elapsed.TotalSeconds / FadeSeconds);
        if (_t >= 1)
        {
            StopFade();
            _from?.Dispose();
            _from = null;
        }
        Draw();
    }

    private void ReleaseChain()
    {
        if (_chain == null) return;
        _panel.SwapChain = null;
        _chain.Dispose();
        _chain = null;
    }

    private void Draw()
    {
        double w = ActualWidth, h = ActualHeight;
        if (!_enabled || w < 1 || h < 1) return;
        // 没有封面：拿掉画布，露出云母。留一张全透明的画布在这里，窗口从沉浸模式的全屏缩回来后它后面会变成黑的
        if (_from == null && _toPixels == null) { ReleaseChain(); return; }
        var device = CanvasDevice.GetSharedDevice();
        try
        {
            if (_chain == null || _chain.Device != device)
            {
                // 第一次，或显卡重置后换了新设备：旧设备上的图都不能用了
                _from?.Dispose();
                _from = null;
                _to?.Dispose();
                _to = BitmapOf(device, _toPixels);
                _chain?.Dispose();
                _chain = new CanvasSwapChain(device, (float)w, (float)h, ChainDpi);
                _panel.SwapChain = _chain;
            }
            else if (Math.Abs(_chain.Size.Width - w) > 1 || Math.Abs(_chain.Size.Height - h) > 1)
                _chain.ResizeBuffers((float)w, (float)h, ChainDpi);

            double side = Math.Max(w, h);   // 正方形的图铺满窗口，超出的部分居中裁掉
            using (var ds = _chain.CreateDrawingSession(Microsoft.UI.Colors.Transparent))
                DrawLayers(ds, new Windows.Foundation.Rect((w - side) / 2, (h - side) / 2, side, side));
            _chain.Present(0);
        }
        catch (Exception ex) when (device.IsDeviceLost(ex.HResult))
        {
            device.RaiseDeviceLost();
            _chain = null;   // 下一次画的时候用新设备重建
            DispatcherQueue.TryEnqueue(Draw);
        }
    }

    private void DrawLayers(CanvasDrawingSession ds, Windows.Foundation.Rect area)
    {
        float k = (float)(_t * _t * (3 - 2 * _t));
        var all = new Windows.Foundation.Rect(0, 0, Side, Side);
        // 终点是新封面：旧的保持不变，新的盖上来；终点是空的：旧的淡出
        if (_from != null && _t < 1) ds.DrawImage(_from, area, all, _to != null ? 1f : 1f - k, CanvasImageInterpolation.Linear);
        if (_to != null) ds.DrawImage(_to, area, all, k, CanvasImageInterpolation.Linear);
    }

    /// <summary>
    /// 盖在封面上的颜色，直接画进图里（换歌时和封面一起过渡，不会先跳一下）。设置里的“遮罩强度”是基础值；
    /// 深色主题遇到很亮的封面、浅色主题遇到很暗的封面时自动加重，否则白色封面上的白字会看不清。
    /// </summary>
    private static Windows.UI.Color TintFor(bool dark, int dim, double luma)
    {
        double let = 1 - Math.Clamp(dim, 30, 90) / 100.0;   // 封面透出来的比例
        if (!dark) let *= 0.75;                             // 浅色界面上的灰字更怕花背景
        let *= Math.Min(1, 0.4 / Math.Max(0.01, dark ? luma : 1 - luma));
        byte a = (byte)Math.Round(255 * (1 - let));
        return dark ? Windows.UI.Color.FromArgb(a, 14, 14, 16) : Windows.UI.Color.FromArgb(a, 250, 250, 252);
    }

    /// <summary>0–100 的模糊程度 → 在 512 像素图上的高斯标准差。前半段变化慢一些：轮廓还看得出来的那一段最常用。</summary>
    private static float BlurFor(int percent) => 2f + 38f * MathF.Pow(Math.Clamp(percent, 0, 100) / 100f, 1.5f);

    private static byte[] Render(string path, float amount, int dim, bool dark)
    {
        var device = CanvasDevice.GetSharedDevice();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ras = stream.AsRandomAccessStream();
        using var source = CanvasBitmap.LoadAsync(device, ras, 96).AsTask().GetAwaiter().GetResult();
        double w = source.Size.Width, h = source.Size.Height, side = Math.Min(w, h);
        // 先裁成正方形并缩小，再模糊：原图多大都一样快
        using var small = new CanvasRenderTarget(device, Side, Side, 96);
        using (var ds = small.CreateDrawingSession())
        {
            ds.Clear(Microsoft.UI.Colors.Black);
            ds.DrawImage(source, new Windows.Foundation.Rect(0, 0, Side, Side),
                new Windows.Foundation.Rect((w - side) / 2, (h - side) / 2, side, side), 1f, CanvasImageInterpolation.HighQualityCubic);
        }
        using var result = new CanvasRenderTarget(device, Side, Side, 96);
        using (var ds = result.CreateDrawingSession())
        using (var vivid = new SaturationEffect { Source = small, Saturation = 1.3f })   // 盖上遮罩后颜色会发灰，先提一点
        using (var blur = new GaussianBlurEffect { Source = vivid, BlurAmount = amount, BorderMode = EffectBorderMode.Hard, Optimization = EffectOptimization.Quality })
            ds.DrawImage(blur);

        var px = result.GetPixelBytes();   // BGRA，用来算平均亮度
        double sum = 0;
        int n = 0;
        for (int i = 0; i + 2 < px.Length; i += 4 * 37, n++) sum += 0.114 * px[i] + 0.587 * px[i + 1] + 0.299 * px[i + 2];
        using (var ds = result.CreateDrawingSession())
            ds.FillRectangle(0, 0, Side, Side, TintFor(dark, dim, sum / n / 255.0));
        return result.GetPixelBytes();
    }
}
