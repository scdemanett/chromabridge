// Licensed under the MIT license. See LICENSE.txt in the project root.

using System.Diagnostics;
using ChromaBridge.Providers;

namespace ChromaBridge.Host;

/// <summary>
/// Writes Chroma frames to one device on its own thread. Only the newest frame is kept, so a
/// slow device drops frames instead of falling behind.
/// </summary>
internal sealed class DeviceWorker
{
    /// <summary>After this many failed writes in a row the device is treated as lost.</summary>
    private const int LostAfterFailures = 50;

    /// <summary>
    /// How long after the last frame a color the device held back is applied again. Several
    /// frames long, so it adds no writes while frames keep coming.
    /// </summary>
    private const int HeldColorsMs = 150;

    /// <summary>The shortest gap between two log lines about writes that start to fail.</summary>
    private const long FailureLogMs = 60000;

    private readonly ILightingDevice _device;
    private readonly Func<ZoneMapping> _mapping;
    private readonly Func<ColorCorrection> _correction;
    private readonly Action _deviceLost;
    private readonly AutoResetEvent _signal = new(false);
    private readonly Rgb[] _buffer;

    private object? _pending;
    private int _refresh;
    private Thread? _thread;
    private long _applied;
    private long _applyTicks;
    private long _failures;
    private int _consecutiveFailures;
    private long _writeSince;
    private long _slowestTicks;

    // The run of failed writes in progress, for the log. Used by the worker's thread only
    private long _failedInRow;
    private long _failingSince;
    private long _failureLoggedAt;
    private bool _failureLogged;

    // Snapshot taken by the previous TakeStatus call, to turn totals into rates
    private long _lastApplied;
    private long _lastTicks;
    private long _lastStamp = Stopwatch.GetTimestamp();

    public string Name => _device.Name;

    public int LightCount => _device.LightCount;

    public string? Diagnostics => _device.Diagnostics;

    /// <summary>The slowest write since the last call, in milliseconds.</summary>
    public double TakeSlowestMilliseconds() => Math.Round(Interlocked.Exchange(ref _slowestTicks, 0) * 1000.0 / Stopwatch.Frequency, 1);

    /// <param name="mapping">How the five Chroma Link colors are laid out on this device right now.</param>
    /// <param name="deviceLost">Called once when the device stops accepting writes.</param>
    public DeviceWorker(ILightingDevice device, Func<ZoneMapping> mapping, Func<ColorCorrection> correction, Action deviceLost)
    {
        _device = device;
        _mapping = mapping;
        _correction = correction;
        _deviceLost = deviceLost;
        _buffer = new Rgb[device.LightCount];
    }

    public void Start(CancellationToken stoppingToken)
    {
        _thread = new Thread(() => Run(stoppingToken)) { IsBackground = true, Name = $"Apply - {Name}" };
        _thread.Start();
    }

    public void Post(ChromaFrame frame)
    {
        Interlocked.Exchange(ref _pending, frame);
        _signal.Set();
    }

    /// <summary>
    /// Applies the last frame again, with the settings as they are now. Does nothing before the
    /// first frame, and a newer frame that is already waiting goes first.
    /// </summary>
    public void Refresh()
    {
        Interlocked.Exchange(ref _refresh, 1);
        _signal.Set();
    }

    /// <summary>
    /// How long the write in progress has been running, or 0 when there is none. It grows
    /// without bound when a write never returns: vendor SDKs can block forever inside a call,
    /// which shows no failure and no log line.
    /// </summary>
    public long WriteMilliseconds
    {
        get
        {
            var since = Interlocked.Read(ref _writeSince);
            return since == 0 ? 0 : Environment.TickCount64 - since;
        }
    }

    /// <summary>
    /// Throws <see cref="DeviceLostException"/> when the device is known to be gone, and applies
    /// the last frame again when the device lost its colors.
    /// </summary>
    public void CheckConnection()
    {
        _device.CheckConnection();

        if (_device.NeedsColors)
            Refresh();
    }

    /// <summary>Waits for the worker to finish after its stopping token was cancelled.</summary>
    public void Join()
    {
        _signal.Set();
        _thread?.Join(3000);
    }

    /// <summary>The device's state, with rates measured since the previous call.</summary>
    public DeviceStatus TakeStatus()
    {
        var applied = Interlocked.Read(ref _applied);
        var ticks = Interlocked.Read(ref _applyTicks);
        var now = Stopwatch.GetTimestamp();

        var recent = applied - _lastApplied;
        var seconds = Math.Max((now - _lastStamp) / (double)Stopwatch.Frequency, 0.001);

        var status = new DeviceStatus
        {
            Name = Name,
            Lights = LightCount,
            UpdatesPerSecond = Math.Round(recent / seconds, 1),
            ApplyMilliseconds = recent > 0 ? Math.Round((ticks - _lastTicks) * 1000.0 / Stopwatch.Frequency / recent, 1) : 0,
            Failures = Interlocked.Read(ref _failures)
        };

        _lastApplied = applied;
        _lastTicks = ticks;
        _lastStamp = now;

        return status;
    }

    /// <summary>Logs the first failure of a run, but not every run of a device that comes and goes.</summary>
    private void LogFailure(long failures, Exception ex)
    {
        var now = Environment.TickCount64;

        if (_failedInRow++ == 0)
        {
            _failingSince = now;
            _failureLogged = _failureLoggedAt == 0 || now - _failureLoggedAt >= FailureLogMs;

            if (_failureLogged)
                _failureLoggedAt = now;
        }

        if ((_failureLogged && _failedInRow == 1) || failures % 500 == 0)
            Log.Error($"Failed writing to \"{Name}\" ({failures} failure(s) so far)", ex);
    }

    private void LogRecovery(ChromaFrame frame)
    {
        // It skipped the write until its next try
        if (_device.WriteFailed)
            return;

        if (_failureLogged)
            Log.Info($"Writes to \"{Name}\" work again after {_failedInRow} failure(s) in {(Environment.TickCount64 - _failingSince) / 1000.0:F1} s; now {frame}");

        _failedInRow = 0;
    }

    private void Run(CancellationToken stoppingToken)
    {
        var handles = new[] { _signal, stoppingToken.WaitHandle };
        Span<Rgb> colors = stackalloc Rgb[ChromaFrame.ColorCount];
        ChromaFrame? last = null;

        while (!stoppingToken.IsCancellationRequested)
        {
            var woken = WaitHandle.WaitAny(handles, _device.HasHeldColors ? HeldColorsMs : Timeout.Infinite);

            if (stoppingToken.IsCancellationRequested)
                break;

            var again = Interlocked.Exchange(ref _refresh, 0) == 1 || woken == WaitHandle.WaitTimeout;

            var isNew = false;

            if (Interlocked.Exchange(ref _pending, null) is ChromaFrame next)
            {
                isNew = last is not { } previous || next != previous;
                last = next;
            }
            else if (!again)
            {
                continue;
            }

            if (last is not { } frame)
                continue;

            Interlocked.Exchange(ref _writeSince, Environment.TickCount64);

            try
            {
                var started = Stopwatch.GetTimestamp();
                var correction = _correction();

                for (var i = 0; i < ChromaFrame.ColorCount; i++)
                    colors[i] = correction.Apply(frame[i]);

                ZoneMapper.Fill(_buffer, colors, _mapping());

                var needed = _device.NeedsColors;

                _device.Apply(_buffer);

                var ticks = Stopwatch.GetTimestamp() - started;

                Interlocked.Add(ref _applyTicks, ticks);

                if (ticks > Interlocked.Read(ref _slowestTicks))
                    Interlocked.Exchange(ref _slowestTicks, ticks);

                if (_failedInRow > 0)
                    LogRecovery(frame);
                else if (needed && _applied > 0 && !_device.NeedsColors)
                    Log.Info($"\"{Name}\" came back without its color; sent it again: {frame}");


                // While writes fail, a device skips frames until its next try: no write worked
                if (!_device.WriteFailed)
                {
                    Interlocked.Increment(ref _applied);
                    _consecutiveFailures = 0;
                }
            }
            catch (DeviceLostException ex)
            {
                Log.Info($"\"{Name}\": {ex.Message} Reconnecting.");
                _deviceLost();
                return;
            }
            catch (Exception ex)
            {
                var failures = Interlocked.Increment(ref _failures);

                LogFailure(failures, ex);

                // Repeats of one color do not count: while another app has exclusive control they
                // all fail, and a new host would fare no better
                if (isNew && ++_consecutiveFailures == LostAfterFailures)
                {
                    Log.Error($"\"{Name}\" stopped accepting writes; reconnecting");
                    _deviceLost();
                    return;
                }
            }
            finally
            {
                // The write returned, whatever its outcome
                Interlocked.Exchange(ref _writeSince, 0);
            }
        }
    }
}
