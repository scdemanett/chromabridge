// Licensed under the MIT license. See LICENSE.txt in the project root.

namespace ChromaBridge.Host;

/// <summary>
/// Runs a slow spectrum cycle while the PC is locked. Synapse sends nothing then, and the
/// lights would stay on the last color. It fades in from that color, and does not start when
/// all of them were off. A frame from Razer always wins.
/// </summary>
internal sealed class LockScreenCycle : IDisposable
{
    /// <summary>One turn through the spectrum.</summary>
    internal const long PeriodMs = 38000;

    /// <summary>Razer sends about 23 frames a second; a gap this long means it has stopped.</summary>
    private const long QuietMs = 1000;

    private const long FadeMs = 1500;

    /// <summary>Between colors, about as often as Razer sends them.</summary>
    private const int RunningMs = 40;

    /// <summary>Between looks at whether the PC is locked.</summary>
    private const int WaitingMs = 250;

    private readonly object _lock = new();
    private readonly Func<bool> _isWanted;
    private readonly Action<ChromaFrame> _post;
    private readonly Func<long> _clock;
    private readonly Timer? _timer;

    private ChromaFrame? _last;
    private long _lastFrameAt;

    /// <summary>When the cycle was at its first color; null while it does not run.</summary>
    private long? _cycleStart;

    /// <summary>Where the host before this one was, until this one carries on or the PC is unlocked.</summary>
    private long? _carriedStart;

    private long _fadeStart;
    private bool _disposed;

    /// <param name="isWanted">Whether the PC is locked and the cycle is turned on.</param>
    /// <param name="post">Hands a frame to every device; must not block.</param>
    /// <param name="last">The colors the lights have now, if known.</param>
    /// <param name="carriedStart">The <see cref="CycleStart"/> of the host before this one.</param>
    /// <param name="clock">For tests: the time in milliseconds. No timer runs then; call <see cref="Tick"/>.</param>
    public LockScreenCycle(Func<bool> isWanted, Action<ChromaFrame> post, ChromaFrame? last, long? carriedStart, Func<long>? clock = null)
    {
        _isWanted = isWanted;
        _post = post;
        _last = last;
        _carriedStart = carriedStart;
        _clock = clock ?? (() => Environment.TickCount64);
        _lastFrameAt = _clock();

        if (clock == null)
        {
            _timer = new Timer(_ => Tick());
            _timer.Change(0, WaitingMs);
        }
    }

    /// <summary>For the next host, so it can carry on; still readable after <see cref="Dispose"/>.</summary>
    public long? CycleStart
    {
        get
        {
            lock (_lock)
                return _cycleStart ?? _carriedStart;
        }
    }

    /// <summary>Passes on a frame from Razer. Under the lock, so no color of the cycle can follow it.</summary>
    public void OnRazerFrame(ChromaFrame frame)
    {
        lock (_lock)
        {
            _last = frame;
            _lastFrameAt = _clock();
            _carriedStart = null;

            Stop("Razer is sending again");
            _post(frame);
        }
    }

    public void Tick()
    {
        lock (_lock)
        {
            if (_disposed)
                return;

            if (!_isWanted())
            {
                // A Chroma profile with one color may send no frame of its own. A host that was
                // to carry on has not shown any color yet
                var owed = Stop("the PC is unlocked, or it was turned off") || _carriedStart != null;

                _carriedStart = null;

                if (owed && _last is { } last)
                    _post(last);

                return;
            }

            var now = _clock();

            if (_cycleStart == null && !TryStart(now))
                return;

            _post(FrameAt(now));
        }
    }

    public void Dispose()
    {
        lock (_lock)
            _disposed = true;

        _timer?.Dispose();
    }

    private bool TryStart(long now)
    {
        if (_last is not { } last || last == default)
            return false;

        if (_carriedStart is { } carried)
        {
            // The lights were on the cycle seconds ago: straight back to it
            _cycleStart = carried;
            _carriedStart = null;
            _fadeStart = now - FadeMs;
            Log.Info("Lock screen cycle carried on from the host before");
        }
        else
        {
            if (now - _lastFrameAt < QuietMs)
                return false;

            _cycleStart = now - (long)(PositionOf(last) * PeriodMs);
            _fadeStart = now;
            Log.Info($"The PC is locked and Razer stopped sending: lock screen cycle started from {last}");
        }

        _timer?.Change(RunningMs, RunningMs);
        return true;
    }

    private bool Stop(string reason)
    {
        if (_cycleStart == null)
            return false;

        _cycleStart = null;

        if (!_disposed)
            _timer?.Change(WaitingMs, WaitingMs);

        Log.Info($"Lock screen cycle stopped: {reason}");
        return true;
    }

    private ChromaFrame FrameAt(long now)
    {
        var color = ColorAt((now - _cycleStart!.Value) / (double)PeriodMs);
        var faded = Math.Clamp((now - _fadeStart) / (double)FadeMs, 0, 1);

        if (faded >= 1 || _last is not { } last)
            return new ChromaFrame(color, color, color, color, color);

        return new ChromaFrame(Mix(last.Color1), Mix(last.Color2), Mix(last.Color3), Mix(last.Color4), Mix(last.Color5));

        Rgb Mix(Rgb from) => new(Step(from.R, color.R), Step(from.G, color.G), Step(from.B, color.B));

        byte Step(byte from, byte to) => (byte)Math.Round(from + ((to - from) * faded));
    }

    /// <summary>The color at a position in the cycle: 0 is red, a third green, two thirds blue, 1 red again.</summary>
    internal static Rgb ColorAt(double position)
    {
        var hue = (position - Math.Floor(position)) * 6;

        return new Rgb(Channel(hue + 6), Channel(hue + 4), Channel(hue + 2));

        // One hump around 0, two sixths wide at the top and four at the foot
        static byte Channel(double x) => (byte)Math.Round(255 * Math.Clamp(Math.Abs((x % 6) - 3) - 1, 0, 1));
    }

    /// <summary>The position with the hue of the first color that has one; 0 when they are all gray.</summary>
    internal static double PositionOf(ChromaFrame frame)
    {
        for (var i = 0; i < ChromaFrame.ColorCount; i++)
        {
            var (r, g, b) = (frame[i].R, frame[i].G, frame[i].B);
            var max = Math.Max(r, Math.Max(g, b));
            double range = max - Math.Min(r, Math.Min(g, b));

            if (range == 0)
                continue;

            var hue = max == r ? (g - b) / range : max == g ? 2 + ((b - r) / range) : 4 + ((r - g) / range);

            return (hue < 0 ? hue + 6 : hue) / 6;
        }

        return 0;
    }
}
