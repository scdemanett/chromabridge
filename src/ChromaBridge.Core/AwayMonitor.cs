// Licensed under the MIT license. See LICENSE.txt in the project root.

using System.Runtime.InteropServices;

namespace ChromaBridge;

/// <summary>Where the user of this Windows session is.</summary>
public enum SessionPresence
{
    InUse,
    Locked,

    /// <summary>Another user has the screen, or Windows cannot say.</summary>
    Elsewhere
}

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

    /// <summary>Two times away this close together count as one.</summary>
    private const long SamePeriodMs = 10000;

    private readonly object _lock = new();
    private readonly Func<SessionPresence> _presence;
    private readonly Timer _timer;
    private volatile SessionPresence _now;
    private long _awayBegan = -1;
    private long _lastAway = -1;
    private long _sleptMs = ReadSleptMs();

    /// <param name="presence">Where the user is right now; the Windows session by default.</param>
    public AwayMonitor(Func<SessionPresence>? presence = null)
    {
        _presence = presence ?? ReadPresence;

        // The first answer must not wait for the timer
        Check();
        _timer = new Timer(_ => Check(), null, PollMs, PollMs);
    }

    /// <summary>Whether the PC is locked or on another user, as of the last check.</summary>
    public bool IsAway => _now != SessionPresence.InUse;

    /// <summary>
    /// Whether the PC is known to be locked, as of the last check. Unlike <see cref="IsAway"/>
    /// it is false while another user has the screen: the lights are theirs then.
    /// </summary>
    public bool IsLocked => _now == SessionPresence.Locked;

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
    public bool IsBackSince(long tick) => WasAwaySince(tick) && !IsAway;

    /// <summary>How much of the time since <paramref name="tick"/> the last lock or sleep took, in milliseconds.</summary>
    /// <param name="tick">A value of <see cref="Environment.TickCount64"/>.</param>
    public long AwayTimeSince(long tick)
    {
        Check();

        lock (_lock)
            return _lastAway < tick ? 0 : _lastAway - Math.Max(tick, _awayBegan);
    }

    public void Dispose() => _timer.Dispose();

    private void Check()
    {
        var presence = _presence();

        lock (_lock)
        {
            var now = Environment.TickCount64;
            var slept = ReadSleptMs();
            var sleep = slept - _sleptMs;

            if (sleep <= SleepToleranceMs)
                sleep = 0;

            if (presence != SessionPresence.InUse || sleep > 0)
            {
                // The lock can show a moment after the sleep it belongs to
                if (_lastAway < 0 || now - sleep - _lastAway > SamePeriodMs)
                    _awayBegan = now - sleep;

                _lastAway = now;
            }

            _sleptMs = slept;
            _now = presence;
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
    /// user counts as away: reconnecting for nothing is better than lights that stay lost.
    /// </summary>
    private static SessionPresence ReadPresence()
    {
        if (!WTSQuerySessionInformation(IntPtr.Zero, CurrentSession, SessionInfoEx, out var buffer, out var size))
            return SessionPresence.Elsewhere;

        try
        {
            if (size < SessionFlagsOffset + sizeof(int) || Marshal.ReadInt32(buffer) != 1)
                return SessionPresence.Elsewhere;

            if (Marshal.ReadInt32(buffer, SessionStateOffset) != SessionActive)
                return SessionPresence.Elsewhere;

            return Marshal.ReadInt32(buffer, SessionFlagsOffset) switch
            {
                SessionUnlocked => SessionPresence.InUse,
                SessionLocked => SessionPresence.Locked,
                _ => SessionPresence.Elsewhere
            };
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    private const int CurrentSession = -1;
    private const int SessionInfoEx = 25;
    private const int SessionActive = 0;
    private const int SessionLocked = 0;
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
