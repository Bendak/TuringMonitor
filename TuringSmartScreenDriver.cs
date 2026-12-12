using System.IO.Ports;
using Microsoft.Extensions.Logging;

namespace TuringMonitor;

public class TuringSmartScreenDriver : IDisplay
{
    private readonly ILogger<TuringSmartScreenDriver> _logger;
    private readonly object _serialLock = new();
    private SerialPort? _serialPort;
    private string _portName;
    private const int BaudRate = 115200;

    private byte _orientation = 2;
    private int _width = 480;
    private int _height = 320;
    private int _brightness = 100;

    private DateTime _lastReconnectAttempt = DateTime.MinValue;
    private int _reconnectIntervalSec = 1;
    private const int MaxReconnectIntervalSec = 30;
    private bool _initializing;

    public event Action? Reconnected;

    public string PortName
    {
        get { lock (_serialLock) return _portName; }
    }

    public bool IsOpen
    {
        get { lock (_serialLock) return _serialPort?.IsOpen == true; }
    }

    public TuringSmartScreenDriver(ILogger<TuringSmartScreenDriver> logger, string? portName = null)
    {
        _logger = logger;
        _portName = portName ?? DetectPort();
    }

    private string DetectPort()
    {
        try
        {
            var ports = SerialPort.GetPortNames();
            var preferred = ports.FirstOrDefault(p => p.Contains("ACM") || p.Contains("USB"));
            return preferred ?? (ports.Length > 0 ? ports[0] : "/dev/ttyACM0");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to enumerate serial ports, defaulting to /dev/ttyACM0");
            return "/dev/ttyACM0";
        }
    }

    public void Open()
    {
        lock (_serialLock)
            OpenLocked();
    }

    private void OpenLocked()
    {
        if (_serialPort?.IsOpen == true) return;

        try
        {
            _serialPort = new SerialPort(_portName, BaudRate)
            {
                ReadTimeout = 1000,
                WriteTimeout = 1000,
                DtrEnable = true,
                RtsEnable = true,
                Handshake = Handshake.None
            };
            _serialPort.Open();
            _serialPort.DiscardInBuffer();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to open serial port {Port}", _portName);
            _serialPort?.Dispose();
            _serialPort = null;
            throw;
        }
    }

    public void EnsureOpen()
    {
        bool reconnected;
        lock (_serialLock)
            EnsureOpenLocked(out reconnected);
        if (reconnected) Reconnected?.Invoke();
    }

    private bool EnsureOpenLocked(out bool reconnected)
    {
        reconnected = false;
        if (_serialPort?.IsOpen == true) return true;
        if (_initializing) return false;

        var now = DateTime.UtcNow;
        if ((now - _lastReconnectAttempt).TotalSeconds < _reconnectIntervalSec)
            return false;

        _initializing = true;
        try
        {
            _lastReconnectAttempt = now;

            try { _serialPort?.Close(); _serialPort?.Dispose(); } catch { }
            _serialPort = null;

            var detected = DetectPort();
            if (detected != _portName)
            {
                _logger.LogInformation("Serial port changed: {Old} -> {New}", _portName, detected);
                _portName = detected;
            }

            OpenLocked();
            SendCommandLocked(101);
            Thread.Sleep(500);
            SendCommandLocked(102);
            Thread.Sleep(500);
            SetOrientationLocked(_orientation, _width, _height);
            SetBrightnessLocked(_brightness);

            if (_serialPort?.IsOpen == true)
            {
                _reconnectIntervalSec = 1;
                _logger.LogInformation("Serial reconnected on {Port}", _portName);
                reconnected = true;
                return true;
            }
            return false;
        }
        catch (Exception ex)
        {
            _reconnectIntervalSec = Math.Min(_reconnectIntervalSec * 2, MaxReconnectIntervalSec);
            _logger.LogWarning(ex, "Reconnect attempt failed on {Port}; next in {Sec}s", _portName, _reconnectIntervalSec);
            return false;
        }
        finally
        {
            _initializing = false;
        }
    }

    private void SendCommand(byte cmd, int x = 0, int y = 0, int ex = 0, int ey = 0)
    {
        bool reconnected;
        lock (_serialLock)
        {
            if (!EnsureOpenLocked(out reconnected)) return;
            SendCommandLocked(cmd, x, y, ex, ey);
        }
        if (reconnected) Reconnected?.Invoke();
    }

    private bool SendCommandLocked(byte cmd, int x = 0, int y = 0, int ex = 0, int ey = 0)
    {
        if (_serialPort?.IsOpen != true) return false;

        var buffer = new byte[6];
        buffer[0] = (byte)(x >> 2);
        buffer[1] = (byte)(((x & 3) << 6) + (y >> 4));
        buffer[2] = (byte)(((y & 15) << 4) + (ex >> 6));
        buffer[3] = (byte)(((ex & 63) << 2) + (ey >> 8));
        buffer[4] = (byte)(ey & 255);
        buffer[5] = cmd;

        try
        {
            _serialPort.Write(buffer, 0, buffer.Length);
            return true;
        }
        catch (Exception wex)
        {
            _logger.LogWarning(wex, "SendCommand failed (cmd={Cmd}); will reconnect", cmd);
            MarkDisconnected();
            return false;
        }
    }

    public void Reset() => SendCommand(101);
    public void Clear() => SendCommand(102);

    public void DisplayBitmap(int x0, int y0, int x1, int y1, byte[] rgb565Data)
    {
        bool reconnected;
        lock (_serialLock)
        {
            if (!EnsureOpenLocked(out reconnected)) return;
            if (!SendCommandLocked(197, x0, y0, x1, y1)) return;

            int chunkSize = 4096;
            for (int i = 0; i < rgb565Data.Length; i += chunkSize)
            {
                int length = Math.Min(chunkSize, rgb565Data.Length - i);
                try { _serialPort!.Write(rgb565Data, i, length); }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "DisplayBitmap write failed at offset {Offset}; will reconnect", i);
                    MarkDisconnected();
                    break;
                }
            }
        }
        if (reconnected) Reconnected?.Invoke();
    }

    public void SetOrientation(byte orientation, int width, int height)
    {
        bool reconnected;
        lock (_serialLock)
        {
            _orientation = orientation;
            _width = width;
            _height = height;
            if (!EnsureOpenLocked(out reconnected)) return;
            SetOrientationLocked(orientation, width, height);
        }
        if (reconnected) Reconnected?.Invoke();
    }

    private void SetOrientationLocked(byte orientation, int width, int height)
    {
        if (_serialPort?.IsOpen != true) return;

        var buffer = new byte[16];
        buffer[5] = 121;
        buffer[6] = (byte)(orientation + 100);
        buffer[7] = (byte)(width >> 8);
        buffer[8] = (byte)(width & 255);
        buffer[9] = (byte)(height >> 8);
        buffer[10] = (byte)(height & 255);
        try { _serialPort.Write(buffer, 0, buffer.Length); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SetOrientation failed; will reconnect");
            MarkDisconnected();
        }
    }

    public void SetBrightness(int level)
    {
        bool reconnected;
        lock (_serialLock)
        {
            _brightness = Math.Clamp(level, 0, 100);
            if (!EnsureOpenLocked(out reconnected)) return;
            SetBrightnessLocked(_brightness);
        }
        if (reconnected) Reconnected?.Invoke();
    }

    private void SetBrightnessLocked(int level)
    {
        int clamped = Math.Clamp(level, 0, 100);
        int levelAbsolute = 255 - (int)((clamped / 100.0) * 255);
        SendCommandLocked(110, levelAbsolute);
    }

    private void MarkDisconnected()
    {
        try { _serialPort?.Close(); _serialPort?.Dispose(); } catch { }
        _serialPort = null;
    }

    public void Dispose()
    {
        lock (_serialLock)
        {
            try { _serialPort?.Close(); _serialPort?.Dispose(); }
            catch (Exception ex) { _logger.LogWarning(ex, "Error disposing serial port"); }
            _serialPort = null;
        }
    }
}