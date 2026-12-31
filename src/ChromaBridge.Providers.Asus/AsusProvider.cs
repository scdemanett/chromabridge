// Licensed under the MIT license. See LICENSE.txt in the project root.

using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ChromaBridge.Providers.Asus;

/// <summary>
/// Drives ASUS Aura devices through the Aura SDK that Armoury Crate installs.
///
/// Things the SDK does not tell you:
/// - It only reports devices to an elevated process.
/// - Armoury Crate grants control by exe path through its in-game lighting order;
///   SwitchMode() silently does nothing when another app has higher priority.
/// - Enumerate() caches its result per SDK object, so each attempt uses a fresh object.
/// </summary>
public sealed class AsusProvider : ILightingProvider
{
    /// <summary>The AniMe Matrix is a pixel display, not lighting; Armoury Crate keeps it.</summary>
    private const uint AnimeMatrixDeviceType = 0x000F8100;

    private static readonly TimeSpan s_initialRetryDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan s_maxRetryDelay = TimeSpan.FromSeconds(30);

    private IAuraSdk? _sdk;
    private volatile bool _hasControl;
    private AwayMonitor? _away;
    private DisplayMonitor? _display;

    private volatile bool _cyclesWhileLocked;

    public bool HoldsControl => _hasControl;

    public void Configure(ProviderSettings settings) => _cyclesWhileLocked = settings.CycleWhileLocked;

    public IReadOnlyList<ILightingDevice> Connect(Action<string> report, CancellationToken cancellationToken)
    {
        if (!ProcessInfo.IsElevated)
            Log.Warn("Not running as administrator: ASUS will report no devices");

        WaitForLightingService(report, cancellationToken);

        var delay = s_initialRetryDelay;

        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                report(attempt == 1 ? "Looking for ASUS devices..." : $"Looking for ASUS devices (attempt {attempt})...");

                var devices = TryConnect(attempt, cancellationToken);

                if (devices.Count > 0)
                    return devices;
            }
            catch (Exception ex) when (ex is COMException or InvalidCastException or UnauthorizedAccessException)
            {
                Log.Error($"Attempt {attempt}: the Aura SDK call failed", ex);
            }

            ReleaseSdk();

            report(ProcessInfo.IsElevated
                ? "Armoury Crate has not reported any devices yet."
                : "ASUS only reports devices to an administrator. The helper is not elevated.");

            Log.Info($"Attempt {attempt}: no ASUS devices, retrying in {delay.TotalSeconds:F0} s");

            if (cancellationToken.WaitHandle.WaitOne(delay))
                cancellationToken.ThrowIfCancellationRequested();

            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, s_maxRetryDelay.Ticks));
        }
    }

    public void Disconnect()
    {
        ReleaseControl();
        ReleaseSdk();
    }

    public void Dispose()
    {
        Disconnect();
        _away?.Dispose();
        _display?.Dispose();
    }

    private List<ILightingDevice> TryConnect(int attempt, CancellationToken cancellationToken)
    {
        // Before the seconds of enumerating, so a wake just before control is taken is seen too
        _display ??= new DisplayMonitor();

        _sdk = AuraSdk.Create();

        var found = Enumerate(_sdk);

        Log.Info($"Attempt {attempt}: Aura reported {found.Count} device(s)");

        if (found.Count == 0)
            return [];

        // Enumerating takes seconds; a stop asked for meanwhile must not end up holding Aura
        cancellationToken.ThrowIfCancellationRequested();

        // Take control, then enumerate again and use those objects. The flag goes first, so
        // the host never leaves between the two.
        _hasControl = true;
        _sdk.SwitchMode();

        var controlSince = Environment.TickCount64;

        Log.Info("Requested control of Aura lighting (the SDK does not report whether Armoury Crate granted it)");

        var devices = new List<ILightingDevice>();
        _away ??= new AwayMonitor();

        foreach (var device in Enumerate(_sdk))
        {
            var name = ReadName(device);

            if (IsAnimeMatrix(device, name))
            {
                Log.Info($"Skipped \"{name}\": the AniMe Matrix display is left to Armoury Crate");
                continue;
            }

            var asusDevice = new AsusDevice(device, name, _away, _display, controlSince, () => _cyclesWhileLocked);

            Log.Info($"Device \"{name}\": type 0x{ReadType(device):X8}, {asusDevice.LightCount} light(s)");

            if (asusDevice.LightCount > 0)
                devices.Add(asusDevice);
        }

        if (devices.Count == 0)
            ReleaseControl();

        return devices;
    }

    private static List<IAuraSyncDevice> Enumerate(IAuraSdk sdk)
    {
        var result = new List<IAuraSyncDevice>();
        var collection = sdk.Enumerate(0);

        if (collection != null)
        {
            var count = collection.Count;

            for (var i = 0; i < count; i++)
                result.Add(collection[i]);
        }

        return result;
    }

    private void ReleaseControl()
    {
        if (!_hasControl || _sdk == null)
            return;

        try
        {
            if (_sdk is IAuraSdk2 sdk2)
                sdk2.ReleaseControl(0);
            else
                _sdk.SwitchMode();

            Log.Info("Released control of Aura lighting");
        }
        catch (COMException ex)
        {
            Log.Error("Failed releasing control of Aura lighting", ex);
        }
        finally
        {
            _hasControl = false;
        }
    }

    private void ReleaseSdk()
    {
        ReleaseControl();

        if (_sdk != null && Marshal.IsComObject(_sdk))
            Marshal.FinalReleaseComObject(_sdk);

        _sdk = null;
    }

    private static void WaitForLightingService(Action<string> report, CancellationToken cancellationToken)
    {
        var reported = false;

        while (!IsLightingServiceRunning())
        {
            if (!reported)
            {
                report("Waiting for the ASUS LightingService. Is Armoury Crate installed?");
                Log.Info("Waiting for the ASUS LightingService process");
                reported = true;
            }

            if (cancellationToken.WaitHandle.WaitOne(2000))
                cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private static bool IsLightingServiceRunning()
    {
        var processes = Process.GetProcessesByName("LightingService");

        foreach (var process in processes)
            process.Dispose();

        return processes.Length != 0;
    }

    private static bool IsAnimeMatrix(IAuraSyncDevice device, string name) =>
        ReadType(device) == AnimeMatrixDeviceType || name.Contains("Matrix", StringComparison.OrdinalIgnoreCase);

    private static string ReadName(IAuraSyncDevice device)
    {
        try
        {
            return device.Name ?? "Unknown Aura Device";
        }
        catch (COMException)
        {
            return "Unknown Aura Device";
        }
    }

    private static uint ReadType(IAuraSyncDevice device)
    {
        try
        {
            return device.Type;
        }
        catch (COMException)
        {
            return 0;
        }
    }
}

/// <summary>
/// One Aura device. Setting a light's color is free; all the time goes into Apply(), about
/// 27 ms for a 120 LED addressable header.
/// </summary>
internal sealed class AsusDevice : ILightingDevice
{
    private readonly IAuraSyncDevice _device;
    private readonly AwayMonitor _away;
    private readonly Func<bool> _cyclesWhileLocked;
    private readonly DisplayMonitor _display;
    private readonly long _controlSince;
    private readonly IAuraRgbLight[] _lights;
    private readonly uint?[] _lastColors;

    /// <summary>The last write failed, so the device may not show <see cref="_lastColors"/>.</summary>
    private volatile bool _failed;

    /// <summary>The shortest gap between two writes of the same colors, for as long as they fail.</summary>
    private const long RetryMs = 900;

    private long _lastTry;

    public string Name { get; }

    public int LightCount => _lights.Length;

    public bool NeedsColors => _failed && Environment.TickCount64 - Interlocked.Read(ref _lastTry) >= RetryMs;

    public bool WriteFailed => _failed;

    public AsusDevice(IAuraSyncDevice device, string name, AwayMonitor away, DisplayMonitor display, long controlSince, Func<bool> cyclesWhileLocked)
    {
        _device = device;
        _away = away;
        _display = display;
        _controlSince = controlSince;
        _cyclesWhileLocked = cyclesWhileLocked;
        Name = name;

        var lights = new List<IAuraRgbLight>();

        try
        {
            var collection = _device.Lights;
            var count = collection.Count;

            for (var i = 0; i < count; i++)
                lights.Add(collection[i]);
        }
        catch (COMException ex)
        {
            Log.Error($"Failed reading the lights of \"{name}\"", ex);
        }

        _lights = [.. lights];
        _lastColors = new uint?[_lights.Length];
    }

    /// <summary>
    /// Frames stop while the PC is locked or asleep (Synapse sends nothing then), and Armoury
    /// Crate takes the lights back meanwhile. The SDK keeps accepting writes it no longer
    /// shows, so after a gap this long control must be requested afresh. Only if the PC was
    /// locked or asleep during it: a game that sets one color also sends nothing for minutes.
    /// </summary>
    private const long IdleReconnectMs = 30000;

    private long _lastApply;

    /// <summary>
    /// Armoury Crate also takes the lights when the monitors come back on after the display
    /// timeout, with the PC unlocked and frames arriving all along. It does so within a
    /// second of the wake; reconnecting before that would lose the lights again.
    /// </summary>
    private const long DisplayWakeSettleMs = 3000;

    /// <summary>Gets the lights back once the user returns, even if no frame follows.</summary>
    public void CheckConnection()
    {
        var last = Interlocked.Read(ref _lastApply);
        var idle = Environment.TickCount64 - last;

        if (last != 0 && idle >= IdleReconnectMs && _away.IsBackSince(last))
            throw LightsTaken(idle);

        // While locked this waits for the user, unless the lock screen cycle needs the lights:
        // Armoury Crate may take them until then
        if (TakenByDisplayWake() && !_display.IsOff && (!_away.IsAway || (_away.IsLocked && _cyclesWhileLocked())))
            throw new DeviceLostException("The monitors came back on, so Armoury Crate has likely taken the lights back.");
    }

    private bool TakenByDisplayWake()
    {
        var wake = _display.LastWake;

        // A wake just before control was taken counts: the lights may have been taken after it
        return wake != 0
            && wake > _controlSince - DisplayWakeSettleMs
            && Environment.TickCount64 - wake >= DisplayWakeSettleMs;
    }

    // Only a fresh connection gets control again, so the host is handed over for a restart
    private static DeviceLostException LightsTaken(long idle) =>
        new($"No frames for {idle / 1000} s while the PC was locked or asleep, so Armoury Crate has likely taken the lights back.");

    public void Apply(ReadOnlySpan<Rgb> colors)
    {
        var now = Environment.TickCount64;
        var count = Math.Min(colors.Length, _lights.Length);
        var changed = false;

        for (var i = 0; i < count && !changed; i++)
            changed = _lastColors[i] != colors[i].ToColorRef();

        var retry = !changed && NeedsColors;

        // Repeats of a failed write are no sign of frames, and would hide the gap
        if (changed || !_failed)
        {
            var previous = Interlocked.Exchange(ref _lastApply, now);

            // The time away, not the whole gap: the lock screen cycle's first color can end
            // minutes of a game's single color, with nothing taken
            if (previous != 0 && now - previous >= IdleReconnectMs && _away.AwayTimeSince(previous) >= IdleReconnectMs)
                throw LightsTaken(now - previous);
        }

        if (!changed && !retry)
            return;

        // Until the write succeeds, so a failed one is made again even for the same colors
        var all = _failed;
        _failed = true;
        Interlocked.Exchange(ref _lastTry, now);

        for (var i = 0; i < count; i++)
        {
            var color = colors[i].ToColorRef();

            if (!all && _lastColors[i] == color)
                continue;

            _lastColors[i] = color;
            _lights[i].Color = color;
        }

        _device.Apply();
        _failed = false;
    }
}
