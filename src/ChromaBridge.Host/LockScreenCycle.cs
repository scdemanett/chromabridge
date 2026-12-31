// Licensed under the MIT license. See LICENSE.txt in the project root.

namespace ChromaBridge.Host;

/// <summary>
/// Spike: runs a spectrum cycle while the PC is locked, when Synapse sends no frames and the
/// lights would freeze on the last one. Starts from the last color, so nothing jumps. A frame
/// from Razer always wins.
/// </summary>
internal sealed class LockScreenCycle : IDisposable
{
    private const int TickMs = 40;

    /// <summary>Razer sends about 23 frames a second; a gap this long means it has stopped.</summary>
    private const long QuietMs = 1000;

    /// <summary>One turn of the cycle. Spike: copied from one Chroma Studio layer, not read from Synapse.</summary>
    private const double PeriodMs = 37740;

    private static readonly (double At, Rgb Color)[] s_stops =
    [
        (0.00, new(0xFF, 0x18, 0xFF)), (0.18, new(0xFF, 0x10, 0x10)), (0.28, new(0xFF, 0x80, 0x00)),
        (0.35, new(0xEF, 0xFF, 0x00)), (0.42, new(0xDF, 0xFF, 0x00)), (0.49, new(0x00, 0xFF, 0x00)),
        (0.52, new(0x00, 0xFF, 0xFF)), (0.64, new(0x18, 0x58, 0xFF)), (0.77, new(0x00, 0x00, 0xFF)),
        (1.00, new(0xFF, 0x18, 0xFF))
    ];

    private readonly object _lock = new();
    private readonly Func<bool> _isAway;
    private readonly Action<ChromaFrame> _post;
    private readonly Func<long> _clock;
    private readonly Timer? _timer;

    private ChromaFrame? _last;
    private long _lastFrameAt;
    private long _startedAt;
    private double _startedFrom;
    private bool _running;
    private bool _disposed;

    /// <param name="isAway">Whether the PC is locked.</param>
    /// <param name="post">Sends a frame to every device.</param>
    /// <param name="last">The color the lights have now, if known.</param>
    /// <param name="clock">For tests: the time in milliseconds. No timer runs then; call <see cref="Tick"/>.</param>
    public LockScreenCycle(Func<bool> isAway, Action<ChromaFrame> post, ChromaFrame? last, Func<long>? clock = null)
    {
        _isAway = isAway;
        _post = post;
        _last = last;
        _clock = clock ?? (() => Environment.TickCount64);
        _lastFrameAt = _clock();

        if (clock == null)
            _timer = new Timer(_ => Tick(), null, TickMs, TickMs);
    }

    /// <summary>Passes on a frame from Razer. Under the lock, so no cycle color can follow it.</summary>
    public void OnRazerFrame(ChromaFrame frame)
    {
        lock (_lock)
        {
            _last = frame;
            _lastFrameAt = _clock();

            if (_running)
            {
                _running = false;
                Log.Info($"Lock screen cycle stopped: Razer is sending again ({frame.Color1})");
            }

            _post(frame);
        }
    }

    public void Tick()
    {
        lock (_lock)
        {
            if (_disposed)
                return;

            var now = _clock();

            if (!_isAway())
            {
                if (!_running)
                    return;

                _running = false;
                Log.Info("Lock screen cycle stopped: the PC is unlocked");

                // A profile with one color may send no frame of its own
                if (_last is { } last)
                    _post(last);

                return;
            }

            if (!_running)
            {
                if (now - _lastFrameAt < QuietMs)
                    return;

                _running = true;
                _startedAt = now;
                _startedFrom = _last is { } last ? Nearest(last.Color1) : 0;
                Log.Info($"Lock screen cycle started from {_last?.Color1.ToString() ?? "no color"}");
            }

            var color = ColorAt(_startedFrom + ((now - _startedAt) / PeriodMs));

            _post(new ChromaFrame(color, color, color, color, color));
        }
    }

    public void Dispose()
    {
        _timer?.Dispose();

        lock (_lock)
            _disposed = true;
    }

    internal static Rgb ColorAt(double position)
    {
        position -= Math.Floor(position);

        var next = 1;

        while (next < s_stops.Length - 1 && position > s_stops[next].At)
            next++;

        var (fromAt, from) = s_stops[next - 1];
        var (toAt, to) = s_stops[next];
        var part = (position - fromAt) / (toAt - fromAt);

        return new Rgb(Mix(from.R, to.R), Mix(from.G, to.G), Mix(from.B, to.B));

        byte Mix(byte a, byte b) => (byte)Math.Round(a + ((b - a) * part));
    }

    /// <summary>Where in the cycle a color is, or the closest place to it.</summary>
    internal static double Nearest(Rgb color)
    {
        const int Steps = 2000;

        return Enumerable.Range(0, Steps).Select(x => x / (double)Steps).MinBy(x =>
        {
            var c = ColorAt(x);
            var (r, g, b) = (c.R - color.R, c.G - color.G, c.B - color.B);
            return (r * r) + (g * g) + (b * b);
        });
    }
}
