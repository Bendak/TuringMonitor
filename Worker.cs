using System.Threading.Channels;
using System.Diagnostics;
using Microsoft.Extensions.Options;

namespace TuringMonitor;

public record struct Rect(int X, int Y, int Width, int Height)
{
    public bool IntersectsWith(Rect other)
    {
        return X < other.X + other.Width && X + Width > other.X &&
               Y < other.Y + other.Height && Y + Height > other.Y;
    }
}

public record TelemetrySnapshot(
    string CpuName,
    float CpuLoad,
    float CpuTemp,
    float CpuClock,
    float CpuPower,
    float RamUsedGb,
    float RamTotalGb,
    float RamPercent,
    string RamString,
    string GpuName,
    string GpuModel,
    float GpuLoad,
    float GpuTemp,
    float GpuPower,
    float VramUsedGb,
    float VramTotalGb,
    float VramPercent,
    string VramString,
    float NetInMbps,
    float NetOutMbps,
    string NetInString,
    string NetOutString,
    float WeatherTemp,
    string WeatherIcon,
    string GameName,
    float GameFps,
    float GameFrametime,
    string GameApi,
    DateTime Timestamp
);

public class Worker : BackgroundService
{
    private readonly ILogger<Worker> _logger;
    private readonly IDisplay _lcd;
    private readonly ILayoutManager _layout;
    private readonly ITelemetry _telemetry;
    private readonly IOptions<TuringMonitorOptions> _options;
    private readonly Channel<TelemetrySnapshot> _channel;

    private const int ForceRedrawIntervalSec = 30;
    private int _forceRedrawCounter;
    private int _forceNextRedraw;
    private bool _weatherConfigured;

    public Worker(ILogger<Worker> logger, IDisplay lcd, ILayoutManager layout, ITelemetry telemetry, IOptions<TuringMonitorOptions> options)
    {
        _logger = logger;
        _lcd = lcd;
        _layout = layout;
        _telemetry = telemetry;
        _options = options;
        _channel = Channel.CreateBounded<TelemetrySnapshot>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("TuringMonitor ENGINE v11.2 (Pro Weather) Starting...");
        _logger.LogInformation("Detected Serial Port: {Port}", _lcd.PortName);

        try {
            _lcd.Open();
            _lcd.Reset();
            await Task.Delay(500, stoppingToken);
            _lcd.Clear();
            await Task.Delay(500, stoppingToken);
            _lcd.SetOrientation(2, 480, 320);
            _lcd.SetBrightness(100);
            _layout.DrawBackground();
            _logger.LogInformation("LCD Initialized successfully.");
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) {
            _logger.LogError(ex, "Failed to initialize LCD on port {Port}", _lcd.PortName);
        }

        _lcd.Reconnected += OnLcdReconnected;

        var consumerTask = RunConsumerAsync(stoppingToken);

        try {
            while (!stoppingToken.IsCancellationRequested)
            {
                try {
                    if (_layout.ReloadIfNeeded() || !_weatherConfigured) {
                        var theme = _layout.Theme;
                        if (theme != null && _telemetry is LinuxTelemetry lt) {
                            var resolvedKey = _options.Value.OpenWeatherApiKey ?? theme.OpenWeatherApiKey;
                            lt.ConfigureWeather(theme.WeatherApi, resolvedKey);
                            _weatherConfigured = true;
                        }
                    }
                    var ram = _telemetry.GetRamUsage();
                    var gpu = _telemetry.GetGpuStats();
                    var net = _telemetry.GetNetStats();
                    double lat = _layout.Theme?.Latitude ?? 0;
                    double lon = _layout.Theme?.Longitude ?? 0;
                    var weather = await _telemetry.GetWeatherAsync(lat, lon);
                    var game = _telemetry.GetGameStats();

                    var snapshot = new TelemetrySnapshot(
                        _telemetry.CpuName,
                        _telemetry.GetCpuUsage(),
                        _telemetry.GetCpuTemp(),
                        _telemetry.GetCpuClock(),
                        _telemetry.GetCpuPower(),
                        ram.UsedGb,
                        ram.TotalGb,
                        ram.TotalGb > 0 ? (ram.UsedGb / ram.TotalGb) * 100f : 0,
                        $"{ram.UsedGb:F1} GB / {ram.TotalGb:F0} GB",
                        _telemetry.GpuName,
                        _telemetry.GpuModel,
                        gpu.Load, gpu.Temp, gpu.Power,
                        gpu.VramUsed / 1024f, gpu.VramTotal / 1024f,
                        gpu.VramTotal > 0 ? (gpu.VramUsed / gpu.VramTotal) * 100f : 0,
                        $"{gpu.VramUsed/1024f:F1} GB / {gpu.VramTotal/1024f:F0} GB",
                        net.InMbps, net.OutMbps,
                        FormatRate(net.InMbps),
                        FormatRate(net.OutMbps),
                        weather.Temp,
                        weather.IconId,
                        game.Name,
                        game.Fps,
                        game.FrametimeMs,
                        game.Api,
                        DateTime.Now
                    );

                    await _channel.Writer.WriteAsync(snapshot, stoppingToken);
                    _logger.LogDebug("Snapshot produced: CPU={CpuLoad:F1}% RAM={RamPercent:F1}% GPU={GpuLoad:F1}%",
                        snapshot.CpuLoad, snapshot.RamPercent, snapshot.GpuLoad);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex) {
                    _logger.LogError(ex, "Producer loop error");
                }

                try { await Task.Delay(1000, stoppingToken); }
                catch (OperationCanceledException) { break; }
            }
        }
        finally {
            _lcd.Reconnected -= OnLcdReconnected;
            _channel.Writer.Complete();
            await consumerTask;
        }
    }

    private void OnLcdReconnected()
    {
        _logger.LogInformation("LCD reconnected; redrawing background");
        try {
            _layout.DrawBackground();
            Interlocked.Exchange(ref _forceNextRedraw, 1);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Failed to redraw background after reconnect"); }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("TuringMonitor is stopping. Turning off LCD...");
        await base.StopAsync(cancellationToken);

        try {
            if (_lcd.IsOpen) {
                _lcd.Clear();
                await Task.Delay(500, cancellationToken);
                _lcd.SetBrightness(0);
            }
        }
        catch (Exception ex) {
            _logger.LogWarning(ex, "Error while turning off LCD during stop");
        }
    }

    private async Task RunConsumerAsync(CancellationToken stoppingToken)
    {
        TelemetrySnapshot? lastSnapshot = null;
        try {
            await foreach (var snapshot in _channel.Reader.ReadAllAsync(stoppingToken)) {
                var theme = _layout.Theme;
                if (theme == null) {
                    _logger.LogWarning("Consumer: Theme is null, skipping snapshot");
                    continue;
                }
                if (theme.Elements.Count == 0) {
                    _logger.LogWarning("Consumer: Theme has 0 elements, skipping snapshot");
                    continue;
                }

                _logger.LogDebug("Consumer: drawing {Count} elements", theme.Elements.Count);
                var elements = theme.Elements;

                bool forceRedraw = Interlocked.Exchange(ref _forceNextRedraw, 0) == 1
                    | _layout.ConsumePendingRedraw();
                if (forceRedraw) {
                    _forceRedrawCounter = 0;
                }
                else if (++_forceRedrawCounter >= ForceRedrawIntervalSec) {
                    _forceRedrawCounter = 0;
                    forceRedraw = true;
                }

                var drawnRegions = new List<Rect>();
                var toDraw = new List<(ThemeElement el, object value)>();

                foreach (var el in elements) {
                    object value = GetSourceValue(el.Source, snapshot) ?? el.Source;

                    bool hasChanged = theme.DebugMode || lastSnapshot == null || forceRedraw || HasChanged(el, snapshot, lastSnapshot);

                    var rect = new Rect(
                        Math.Clamp(el.X, 0, 479),
                        Math.Clamp(el.Y, 0, 319),
                        Math.Clamp(el.Width, 2, 480 - Math.Clamp(el.X, 0, 479)),
                        Math.Clamp(el.Height, 2, 320 - Math.Clamp(el.Y, 0, 319)));

                    if (hasChanged) {
                        toDraw.Add((el, value));
                        drawnRegions.Add(rect);
                    }
                    else {
                        foreach (var drawn in drawnRegions) {
                            if (rect.IntersectsWith(drawn)) {
                                toDraw.Add((el, value));
                                drawnRegions.Add(rect);
                                break;
                            }
                        }
                    }
                }

                foreach (var (el, value) in toDraw)
                    _layout.DrawElement(el, value);

                lastSnapshot = snapshot;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _logger.LogError(ex, "Consumer loop error"); }
    }

    private static string FormatRate(float mbps)
    {
        if (mbps < 0) mbps = 0;
        if (mbps >= 1000) return $"{mbps / 1000:F2} Gbps";
        if (mbps >= 1) return $"{mbps:F1} Mbps";
        if (mbps >= 0.001) return $"{mbps * 1000:F0} Kbps";
        return $"{mbps * 1000000:F0} bps";
    }

    private static bool HasChanged(ThemeElement el, TelemetrySnapshot current, TelemetrySnapshot last)
    {
        return el.Source switch {
            "DateTime" => DateTimeChanged(el, current.Timestamp, last.Timestamp),
            "CpuLoad" => Math.Abs(current.CpuLoad - last.CpuLoad) > 0.5f,
            "CpuTemp" => Math.Abs(current.CpuTemp - last.CpuTemp) > 1.0f,
            "CpuClock" => Math.Abs(current.CpuClock - last.CpuClock) > 50f,
            "CpuPower" => Math.Abs(current.CpuPower - last.CpuPower) > 0.5f,
            "RamPercent" => Math.Abs(current.RamPercent - last.RamPercent) > 0.1f,
            "GpuLoad" => Math.Abs(current.GpuLoad - last.GpuLoad) > 1.0f,
            "GpuTemp" => Math.Abs(current.GpuTemp - last.GpuTemp) > 1.0f,
            "GpuPower" => Math.Abs(current.GpuPower - last.GpuPower) > 0.5f,
            "VramPercent" => Math.Abs(current.VramPercent - last.VramPercent) > 0.5f,
            "NetInMbps" => Math.Abs(current.NetInMbps - last.NetInMbps) > 1.0f,
            "NetOutMbps" => Math.Abs(current.NetOutMbps - last.NetOutMbps) > 1.0f,
            "WeatherTemp" => Math.Abs(current.WeatherTemp - last.WeatherTemp) > 0.5f,
            "GameFps" => Math.Abs(current.GameFps - last.GameFps) > 0.5f,
            "GameFrametime" => Math.Abs(current.GameFrametime - last.GameFrametime) > 0.1f,
            "GameName" => current.GameName != last.GameName,
            "GameApi" => current.GameApi != last.GameApi,
            "CpuName" => current.CpuName != last.CpuName,
            "GpuModel" => current.GpuModel != last.GpuModel,
            "RamString" => current.RamString != last.RamString,
            "VramString" => current.VramString != last.VramString,
            "NetInString" => current.NetInString != last.NetInString,
            "NetOutString" => current.NetOutString != last.NetOutString,
            _ => !Equals(GetSourceValue(el.Source, current), GetSourceValue(el.Source, last))
        };
    }

    private static bool DateTimeChanged(ThemeElement el, DateTime current, DateTime last)
    {
        try { return string.Format(el.Format, current) != string.Format(el.Format, last); }
        catch { return current != last; }
    }

    private static object? GetSourceValue(string source, TelemetrySnapshot snapshot)
    {
        return source switch {
            "CpuName" => snapshot.CpuName,
            "CpuLoad" => snapshot.CpuLoad,
            "CpuTemp" => snapshot.CpuTemp,
            "CpuClock" => snapshot.CpuClock,
            "CpuPower" => snapshot.CpuPower,
            "RamString" => snapshot.RamString,
            "RamPercent" => snapshot.RamPercent,
            "GpuModel" => snapshot.GpuModel,
            "GpuLoad" => snapshot.GpuLoad,
            "GpuTemp" => snapshot.GpuTemp,
            "GpuPower" => snapshot.GpuPower,
            "VramString" => snapshot.VramString,
            "VramPercent" => snapshot.VramPercent,
            "NetInMbps" => snapshot.NetInMbps,
            "NetOutMbps" => snapshot.NetOutMbps,
            "NetInString" => snapshot.NetInString,
            "NetOutString" => snapshot.NetOutString,
            "WeatherTemp" => snapshot.WeatherTemp,
            "WeatherIcon" => snapshot.WeatherIcon,
            "GameName" => snapshot.GameName,
            "GameFps" => snapshot.GameFps,
            "GameFrametime" => snapshot.GameFrametime,
            "GameApi" => snapshot.GameApi,
            "DateTime" => snapshot.Timestamp,
            _ => null
        };
    }
}