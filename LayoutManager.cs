using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using SixLabors.ImageSharp.Drawing.Processing;
using SixLabors.ImageSharp.Drawing;
using SixLabors.Fonts;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace TuringMonitor;

public class ThemeElement
{
    public string Id { get; set; } = "unnamed";
    public string Type { get; set; } = "Text";
    public string Source { get; set; } = "";
    public string Format { get; set; } = "{0}";
    public double Multiplier { get; set; } = 1.0;
    public int X { get; set; } = 0;
    public int Y { get; set; } = 0;
    public int Width { get; set; } = 50;
    public int Height { get; set; } = 20;
    public string Color { get; set; } = "#ffffff";
    public string? OffColor { get; set; } = null;
    public string? BackgroundColor { get; set; } = null;
    public string Alignment { get; set; } = "Left";
    public int FontSize { get; set; } = 12;
    public int Blocks { get; set; } = 10;
    public bool ShowPercentage { get; set; } = false;
}

public class ThemeConfig
{
    public string Background { get; set; } = "background.png";
    public string FontPath { get; set; } = "";
    public bool DebugMode { get; set; }
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public string WeatherApi { get; set; } = "openmeteo";
    public string WeatherIconsSource { get; set; } = "local";
    public string? OpenWeatherApiKey { get; set; } = null;
    public List<ThemeElement> Elements { get; set; } = new();
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(ThemeConfig))]
internal partial class ThemeJsonContext : JsonSerializerContext { }

public class LayoutManager : ILayoutManager
{
    private readonly IDisplay _lcd;
    private readonly ILogger<LayoutManager> _logger;
    private readonly string _themesRoot;
    private readonly string _themeName;
    private string _themePath => System.IO.Path.Combine(_themesRoot, _themeName);
    private string _jsonPath => System.IO.Path.Combine(_themePath, "theme.json");
    private string _iconsPath => System.IO.Path.Combine(_themePath, "Icons");
    private string _iconCachePath => System.IO.Path.Combine(_themePath, "IconCache");

    private readonly HttpClient _iconHttp = new() { Timeout = TimeSpan.FromSeconds(10) };
    private const string OwmIconBaseUrl = "https://openweathermap.org/payload/api/media/file/";
    private static readonly TimeSpan IconDownloadBackoff = TimeSpan.FromSeconds(60);
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly DecoderOptions SafePngDecoderOptions = new() { SkipMetadata = true };

    private readonly object _themeLock = new();
    private readonly object _iconDownloadLock = new();
    private readonly HashSet<string> _iconsDownloading = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _iconRetryAfter = new(StringComparer.OrdinalIgnoreCase);
    private Image<Rgb24>? _backgroundImage;
    private FontFamily? _fontFamily;
    private DateTime _lastJsonWrite;
    private string? _lastLoggedIconsSource;
    private volatile ThemeConfig? _theme;
    private int _pendingRedraw;

    public ThemeConfig? Theme => _theme;

    public LayoutManager(IDisplay lcd, ILogger<LayoutManager> logger, string themesRoot, string themeName = "Default")
    {
        _lcd = lcd;
        _logger = logger;
        _themesRoot = themesRoot;
        _themeName = themeName;
        ReloadInternal(force: true, drawBackground: false);
    }

    public bool ConsumePendingRedraw() => Interlocked.Exchange(ref _pendingRedraw, 0) == 1;

    private SixLabors.ImageSharp.Color ParseColorSafe(string? hex, SixLabors.ImageSharp.Color fallback)
    {
        if (string.IsNullOrEmpty(hex) || hex == "transparent") return SixLabors.ImageSharp.Color.Transparent;
        try { return SixLabors.ImageSharp.Color.ParseHex(hex.StartsWith("#") ? hex : "#" + hex); } catch { return fallback; }
    }

    public bool ReloadIfNeeded(bool force = false) => ReloadInternal(force, drawBackground: true);

    private bool ReloadInternal(bool force, bool drawBackground)
    {
        ThemeConfig? newTheme = null;
        Image<Rgb24>? newBg = null;
        FontFamily? newFont = default;
        bool shouldUpdate = false;

        try
        {
            if (!System.IO.File.Exists(_jsonPath))
            {
                string templatePath = System.IO.Path.Combine(_themePath, "theme.template.json");
                if (System.IO.File.Exists(templatePath))
                {
                    _logger.LogInformation("Theme file missing. Creating default from template: {Path}", _jsonPath);
                    System.IO.File.Copy(templatePath, _jsonPath);
                    _logger.LogInformation("IMPORTANT: Please edit theme.json with your coordinates for accurate weather data.");
                }
                else return false;
            }

            var currentWrite = System.IO.File.GetLastWriteTime(_jsonPath);
            if (!force && currentWrite <= _lastJsonWrite) return false;

            _logger.LogInformation("Loading theme: {Theme}...", _themeName);
            var json = System.IO.File.ReadAllText(_jsonPath);
            newTheme = JsonSerializer.Deserialize(json, ThemeJsonContext.Default.ThemeConfig);

            if (newTheme != null) {
                if (System.IO.File.Exists(newTheme.FontPath)) newFont = new FontCollection().Add(newTheme.FontPath);
                var bgPath = System.IO.Path.Combine(_themePath, newTheme.Background);
                if (System.IO.File.Exists(bgPath)) {
                    newBg = Image.Load<Rgb24>(SafePngDecoderOptions, bgPath);
                    newBg.Mutate(x => x.Resize(480, 320));
                }
                shouldUpdate = true;
            }
            _lastJsonWrite = currentWrite;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to reload theme {Theme}", _themeName);
            return false;
        }

        if (!shouldUpdate) return false;

        lock (_themeLock)
        {
            var oldBg = _backgroundImage;
            _backgroundImage = newBg;
            _fontFamily = newFont;
            _theme = newTheme;
            if (oldBg != null) try { oldBg.Dispose(); } catch { }
        }

        if (newTheme != null) {
            var source = string.IsNullOrEmpty(newTheme.WeatherIconsSource) ? "local" : newTheme.WeatherIconsSource;
            if (_lastLoggedIconsSource != source) {
                _lastLoggedIconsSource = source;
                _logger.LogInformation("Weather icons source: {Source}", source);
            }
        }

        if (drawBackground)
        {
            DrawBackground();
            Interlocked.Exchange(ref _pendingRedraw, 1);
        }
        return true;
    }

    public void DrawBackground()
    {
        byte[]? data = null;
        lock (_themeLock)
        {
            if (_backgroundImage == null) return;
            data = ConvertToRgb565(_backgroundImage);
        }
        _lcd.DisplayBitmap(0, 0, 479, 319, data);
    }

    public void DrawElement(ThemeElement el, object value)
    {
        byte[]? data = null;
        int x = 0, y = 0, w = 0, h = 0;

        lock (_themeLock)
        {
            if (_backgroundImage == null) return;

            try
            {
                x = Math.Clamp(el.X, 0, 479);
                y = Math.Clamp(el.Y, 0, 319);
                w = Math.Clamp(el.Width, 2, 480 - x);
                h = Math.Clamp(el.Height, 2, 320 - y);

                using var canvas = _backgroundImage.Clone(ctx => ctx.Crop(new Rectangle(x, y, w, h)));

                canvas.Mutate(ctx => {
                    var bgColor = ParseColorSafe(el.BackgroundColor, SixLabors.ImageSharp.Color.Transparent);
                    if (bgColor != SixLabors.ImageSharp.Color.Transparent) ctx.Clear(bgColor);

                    if (Theme?.DebugMode == true)
                        ctx.Draw(SixLabors.ImageSharp.Color.Red, 1f, new RectangleF(0, 0, w - 1, h - 1));

                    if (el.Type == "Icon") {
                        DrawIconWithPlaceholder(ctx, w, h, value.ToString() ?? "0");
                    }
                    else if (el.Type == "ProgressBar" && value is float fVal) {
                        var activeColor = ParseColorSafe(el.Color, SixLabors.ImageSharp.Color.White);
                        var offColor = ParseColorSafe(el.OffColor, SixLabors.ImageSharp.Color.Transparent);
                        DrawProgressBar(ctx, w, h, el, (float)(fVal * el.Multiplier), activeColor, offColor);
                    }
                    else if (el.Type == "Gauge" && value is float gVal) {
                        var activeColor = ParseColorSafe(el.Color, SixLabors.ImageSharp.Color.White);
                        var offColor = ParseColorSafe(el.OffColor, SixLabors.ImageSharp.Color.Transparent);
                        DrawArcGauge(ctx, w, h, el, (float)(gVal * el.Multiplier), activeColor, offColor);
                    }
                    else if (_fontFamily.HasValue) {
                        var font = _fontFamily.Value.CreateFont(el.FontSize > 0 ? el.FontSize : 12, FontStyle.Bold);
                        var text = "err";
                        try { text = string.Format(el.Format, value is float v ? v * el.Multiplier : value); } catch { text = value.ToString() ?? ""; }
                        var color = ParseColorSafe(el.Color, SixLabors.ImageSharp.Color.White);
                        var size = TextMeasurer.MeasureSize(text, new TextOptions(font));
                        float tx = 2;
                        if (el.Alignment == "Center") tx = (w - size.Width) / 2;
                        else if (el.Alignment == "Right") tx = w - size.Width - 2;
                        ctx.DrawText(text, font, color, new PointF(tx, (h - size.Height) / 2));
                    }
                });

                data = ConvertToRgb565(canvas);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "DrawElement failed for element {Id}", el.Id);
            }
        }

        if (data != null)
            _lcd.DisplayBitmap(x, y, x + w - 1, y + h - 1, data);
    }

    private void DrawIconWithPlaceholder(IImageProcessingContext ctx, int w, int h, string iconCode)
    {
        var source = Theme?.WeatherIconsSource ?? "local";
        var normalizedSource = (source ?? "local").Trim().ToLowerInvariant();

        if (normalizedSource == "online")
        {
            var cachePath = System.IO.Path.Combine(_iconCachePath, $"{iconCode}.png");
            var localPath = System.IO.Path.Combine(_iconsPath, $"{iconCode}.png");

            if (System.IO.File.Exists(cachePath)) {
                DrawIconFile(ctx, cachePath, w, h);
                return;
            }

            QueueIconDownload(iconCode, cachePath);

            if (System.IO.File.Exists(localPath)) {
                DrawIconFile(ctx, localPath, w, h);
                return;
            }
            DrawPlaceholder(ctx, w, h, iconCode);
            return;
        }

        var iconPath = System.IO.Path.Combine(_iconsPath, $"{iconCode}.png");
        if (System.IO.File.Exists(iconPath)) {
            DrawIconFile(ctx, iconPath, w, h);
        } else {
            DrawPlaceholder(ctx, w, h, iconCode);
        }
    }

    private void QueueIconDownload(string iconCode, string cachePath)
    {
        var now = DateTime.UtcNow;
        lock (_iconDownloadLock)
        {
            if (_iconsDownloading.Contains(iconCode)) return;
            if (_iconRetryAfter.TryGetValue(iconCode, out var retryAfter) && now < retryAfter) return;
            _iconsDownloading.Add(iconCode);
        }
        _ = DownloadIconAsync(iconCode, cachePath);
    }

    private async Task DownloadIconAsync(string iconCode, string cachePath)
    {
        try
        {
            System.IO.Directory.CreateDirectory(_iconCachePath);
            var bytes = await _iconHttp.GetByteArrayAsync(OwmIconBaseUrl + $"{iconCode}.png");
            if (bytes.Length < PngSignature.Length || !bytes.AsSpan(0, PngSignature.Length).SequenceEqual(PngSignature))
                throw new InvalidDataException($"Downloaded icon '{iconCode}' is not a valid PNG");
            var tmpPath = cachePath + ".tmp";
            await System.IO.File.WriteAllBytesAsync(tmpPath, bytes);
            System.IO.File.Move(tmpPath, cachePath, overwrite: true);
            lock (_iconDownloadLock) _iconRetryAfter.Remove(iconCode);
            _logger.LogInformation("Weather icon downloaded to cache: {Path}", System.IO.Path.GetFullPath(cachePath));
            Interlocked.Exchange(ref _pendingRedraw, 1);
        }
        catch (Exception ex)
        {
            lock (_iconDownloadLock) _iconRetryAfter[iconCode] = DateTime.UtcNow + IconDownloadBackoff;
            _logger.LogWarning(ex, "Failed to download weather icon {Icon}; using fallback", iconCode);
        }
        finally
        {
            lock (_iconDownloadLock) _iconsDownloading.Remove(iconCode);
        }
    }

    private static void DrawIconFile(IImageProcessingContext ctx, string path, int w, int h)
    {
        using var fs = System.IO.File.OpenRead(path);
        using var icon = PngDecoder.Instance.Decode<Rgba32>(SafePngDecoderOptions, fs);
        icon.Mutate(x => x.Resize(w, h));
        ctx.DrawImage(icon, 1f);
    }

    private static void DrawPlaceholder(IImageProcessingContext ctx, int w, int h, string iconCode)
    {
        bool sunny = iconCode.StartsWith("01", StringComparison.Ordinal) || iconCode.StartsWith("02", StringComparison.Ordinal);
        var color = sunny ? SixLabors.ImageSharp.Color.Yellow : SixLabors.ImageSharp.Color.DeepSkyBlue;
        float radius = Math.Max(1f, Math.Min(w, h) / 2f - 2f);
        ctx.Fill(color, new EllipsePolygon(w / 2f, h / 2f, radius));
    }

    private void DrawProgressBar(IImageProcessingContext ctx, int w, int h, ThemeElement el, float percent, SixLabors.ImageSharp.Color activeColor, SixLabors.ImageSharp.Color offColor)
    {
        float p = Math.Clamp(percent / 100f, 0, 1);
        int blocks = el.Blocks > 0 ? el.Blocks : 10;
        int activeBlocks = (int)(blocks * p);
        float reservedTextWidth = 0;
        Font? font = null;
        if (el.ShowPercentage && _fontFamily.HasValue) {
            font = _fontFamily.Value.CreateFont(el.FontSize > 0 ? el.FontSize : 12, FontStyle.Bold);
            reservedTextWidth = TextMeasurer.MeasureSize("100%", new TextOptions(font)).Width + 5;
        }
        float barWidth = w - reservedTextWidth;
        if (barWidth > 1f) {
            float blockWidth = barWidth / blocks;
            float blockHeight = Math.Max(1f, h - 6);
            float drawWidth = Math.Max(1f, blockWidth - 2);
            for (int i = 0; i < blocks; i++) {
                var rect = new RectangleF(i * blockWidth + 1, (h - blockHeight) / 2, drawWidth, blockHeight);
                if (i < activeBlocks) ctx.Fill(activeColor, rect);
                else if (offColor != SixLabors.ImageSharp.Color.Transparent) ctx.Fill(offColor, rect);
            }
        }
        if (el.ShowPercentage && font != null) {
            var text = $"{percent:0}%";
            var size = TextMeasurer.MeasureSize(text, new TextOptions(font));
            ctx.DrawText(text, font, activeColor, new PointF(w - size.Width - 2, (h - size.Height) / 2));
        }
    }

    private void DrawArcGauge(IImageProcessingContext ctx, int w, int h, ThemeElement el, float percent, SixLabors.ImageSharp.Color activeColor, SixLabors.ImageSharp.Color offColor)
    {
        float p = Math.Clamp(percent / 100f, 0, 1);
        int blocks = el.Blocks > 0 ? el.Blocks : 10;
        int activeBlocks = (int)(blocks * p);
        float centerX = w / 2f, centerY = h - 5f, radius = Math.Min(w / 2f, h) - 10f;
        if (radius <= 1f) return;
        float thickness = 10f, startAngle = 180f, totalSweep = 180f, stepAngle = totalSweep / blocks;
        float gap = stepAngle > 4f ? 2f : 0f;
        float sweep = Math.Max(1f, stepAngle - (gap * 2f));
        for (int i = 0; i < blocks; i++) {
            float angle = startAngle + (i * stepAngle);
            var section = new ArcLineSegment(new PointF(centerX, centerY), new SizeF(radius, radius), 0, angle + gap, sweep);
            var color = i < activeBlocks ? activeColor : offColor;
            if (color != SixLabors.ImageSharp.Color.Transparent) ctx.Draw(color, thickness, new SixLabors.ImageSharp.Drawing.Path(section));
        }
    }

    private static byte[] ConvertToRgb565(Image<Rgb24> image)
    {
        var result = new byte[image.Width * image.Height * 2];
        image.ProcessPixelRows(accessor =>
        {
            int idx = 0;
            for (int y = 0; y < accessor.Height; y++)
            {
                var row = accessor.GetRowSpan(y);
                for (int x = 0; x < row.Length; x++)
                {
                    var pixel = row[x];
                    ushort rgb565 = (ushort)(((pixel.R & 0xF8) << 8) | ((pixel.G & 0xFC) << 3) | (pixel.B >> 3));
                    result[idx++] = (byte)(rgb565 & 0xFF);
                    result[idx++] = (byte)(rgb565 >> 8);
                }
            }
        });
        return result;
    }
}