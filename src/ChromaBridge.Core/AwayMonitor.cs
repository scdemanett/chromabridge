// Licensed under the MIT license. See LICENSE.txt in the project root.

using System.Runtime.InteropServices;

namespace ChromaBridge;

/// <summary>
/// Remembers when the PC was last locked, asleep or switched to another user. A gap in the
/// Chroma frames means little by itself: a game that sets one color sends nothing until it
/// changes. Whether the user was away during the gap tells the two apart.
///
/// Windows only announces a lock to a window, which a host does not have, so this asks once
/// a second.
/// </summary>
public sealed class AwayMonitor : IDisposable
{
    private const int PollMs = 1000;

    /// <summary>The clocks below drift apart by a tick or so without any sleep.</summary>
    private const long SleepToleranceMs = 1000;

    private readonly object _lock = new();
    private readonly Func<bool> _isAway;
    private readonly Timer _timer;
    private volatile bool _awayNow;
    private long _lastAway = -1;
    private long _sleptMs = ReadSleptMs();

    /// <param name="isAway">Whether the user is away right now; the Windows session by default.</param>
    public AwayMonitor(Func<bool>? isAway = null)
    {
        _isAway = isAway ?? IsSessionAway;
        _timer = new Timer(_ => Check(), null, 0, PollMs);
    }

    /// <summary>Whether the PC is locked or on another user, as of the last check.</summary>
    public bool IsAway => _awayNow;

    /// <summary>Whether the PC was locked or asleep at any point since <paramref name="tick"/>.</summary>
    /// <param name="tick">A value of <see cref="Environment.TickCount64"/>.</param>
    public bool WasAwaySince(long tick)
    {
        // The first frame after a sleep can arrive before the timer does
        Check();

        lock (_lock)
            return _lastAway >= tick;
    }

    /// <summary>Whether the user is back after the PC was locked or asleep since <paramref name="tick"/>.</summary>
    /// <param name="tick">A value of <see cref="Environment.TickCount64"/>.</param>
    public bool IsBackSince(long tick) => WasAwaySince(tick) && !_awayNow;

    public void Dispose() => _timer.Dispose();

    private void Check()
    {
        var away = _isAway();

        lock (_lock)
        {
            var slept = ReadSleptMs();

            if (away || slept - _sleptMs > SleepToleranceMs)
                _lastAway = Environment.TickCount64;

            _sleptMs = slept;
            _awayNow = away;
        }
    }

    /// <summary>How long the PC has slept since it started: one clock counts sleep, the other does not.</summary>
    private static long ReadSleptMs()
    {
        QueryUnbiasedInterruptTime(out var awake);

        return Environment.TickCount64 - (long)(awake / 10_000);
    }

    /// <summary>
    /// Whether this session is locked or not the one on screen. When Windows cannot say, the
    /// answer is yes: reconnecting for nothing is better than lights that stay lost.
    /// </summary>
    private static bool IsSessionAway()
    {
        if (!WTSQuerySessionInformation(IntPtr.Zero, CurrentSession, SessionInfoEx, out var buffer, out var size))
            return true;

        try
        {
            if (size < SessionFlagsOffset + sizeof(int) || Marshal.ReadInt32(buffer) != 1)
                return true;

            return Marshal.ReadInt32(buffer, SessionStateOffset) != SessionActive
                || Marshal.ReadInt32(buffer, SessionFlagsOffset) != SessionUnlocked;
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    private const int CurrentSession = -1;
    private const int SessionInfoEx = 25;
    private const int SessionActive = 0;
    private const int SessionUnlocked = 1;

    // WTSINFOEXW: the level, padding, then WTSINFOEX_LEVEL1_W (session id, state, flags, ...)
    private const int SessionStateOffset = 12;
    private const int SessionFlagsOffset = 16;

    [DllImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQuerySessionInformation(IntPtr server, int sessionId, int infoClass, out IntPtr buffer, out int bytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryUnbiasedInterruptTime(out ulong unbiasedTime);
}
