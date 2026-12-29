// Licensed under the MIT license. See LICENSE.txt in the project root.

using System.Runtime.InteropServices;

namespace ChromaBridge.Providers.Corsair;

/// <summary>
/// Drives Corsair devices through iCUE with the iCUE SDK v4.
///
/// The SDK runs in shared mode: iCUE keeps its own lighting on a layer with priority 127 and
/// SDK clients draw on top at 128, so there is no control to take or hand back. When this
/// provider disconnects, iCUE's own lighting shows again by itself.
/// </summary>
public sealed class CorsairProvider : ILightingProvider
{
    private static readonly TimeSpan s_retryDelay = TimeSpan.FromSeconds(5);
    private const string NotReachable = "not reachable; the SDK keeps retrying";

    private readonly ManualResetEventSlim _stateChanged = new(false);

    // Held for as long as the SDK may call it
    private readonly Native.SessionStateChangedHandler _onStateChanged;

    private readonly CorsairSession _session = new();
    private readonly CorsairSdk _sdk;
    private bool _connectCalled;
    // The SDK reports "closed" while we disconnect; that is not a lost session
    private volatile bool _disconnecting;
    // Starts as "not reachable" so the transient "connecting" at startup is not logged
    private string _lastLoggedReachability = NotReachable;
    private long _lastAttemptLog;

    public CorsairProvider()
    {
        _onStateChanged = OnSessionStateChanged;
        _sdk = new CorsairSdk(_session, _onStateChanged);
    }

    public IReadOnlyList<ILightingDevice> Connect(Action<string> report, CancellationToken cancellationToken)
    {
        if (!IcueSdk.Ensure(report, cancellationToken))
            throw new InvalidOperationException("The iCUE SDK library could not be downloaded. ChromaBridge will try again.");

        report("Connecting to iCUE...");
        _disconnecting = false;

        try
        {
            var error = _sdk.Connect();

            _connectCalled = true;

            if (error != Native.Success)
                throw new InvalidOperationException($"CorsairConnect failed: {Native.Describe(error)}.");
        }
        catch (DllNotFoundException ex)
        {
            throw new InvalidOperationException("The iCUE SDK library (iCUESDK.x64_2019.dll) could not be loaded.", ex);
        }

        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (_session.State == Native.StateConnected)
            {
                var devices = FindDevices();

                if (devices.Count > 0)
                    return devices;

                report("iCUE is connected but has not reported any devices with lights yet.");
            }
            else
            {
                // The SDK keeps retrying by itself; this loop only reports and waits
                report(_session.State == Native.StateConnectionRefused
                    ? "iCUE refused the connection. Turn on the SDK in iCUE's settings."
                    : "Waiting for iCUE. Is it running?");
            }

            // The SDK's own retry wakes this loop every second while iCUE is away, so log
            // by time, not by count: once a minute, with the first attempt
            var now = Environment.TickCount64;

            if (attempt == 1 || now - _lastAttemptLog >= 60_000)
            {
                Log.Info($"Attempt {attempt}: no Corsair devices yet (session state {Native.DescribeState(_session.State)})");
                _lastAttemptLog = now;
            }

            _stateChanged.Reset();

            // Wake early when the session state changes
            WaitHandle.WaitAny([_stateChanged.WaitHandle, cancellationToken.WaitHandle], s_retryDelay);
        }
    }

    public void Disconnect()
    {
        if (!_connectCalled)
            return;

        _disconnecting = true;

        try
        {
            _sdk.Disconnect();
            Log.Info("Disconnected from iCUE");
        }
        catch (Exception ex) when (ex is DllNotFoundException or SEHException)
        {
            Log.Error("Failed disconnecting from iCUE", ex);
        }

        _connectCalled = false;
    }

    public void Dispose() => Disconnect();

    private List<ILightingDevice> FindDevices()
    {
        var infos = new Native.DeviceInfo[Native.DeviceCountMax];
        var filter = new Native.DeviceFilter { DeviceTypeMask = Native.DeviceTypeAll };

        var error = _sdk.GetDevices(ref filter, infos.Length, infos, out var count);

        if (error != Native.Success)
        {
            Log.Warn($"CorsairGetDevices failed: {Native.Describe(error)}");
            return [];
        }

        // Sort by serial so numbering of identical models (four memory modules, say) is
        // the same on every start
        var found = infos.Take(count)
            .Where(x => x.LedCount > 0)
            .OrderBy(x => x.ModelText, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.SerialText, StringComparer.Ordinal)
            .ThenBy(x => x.IdText, StringComparer.Ordinal)
            .ToList();

        var devices = new List<ILightingDevice>();

        foreach (var group in found.GroupBy(x => x.ModelText, StringComparer.OrdinalIgnoreCase))
        {
            var index = 1;

            foreach (var info in group)
            {
                // Names identify devices in the settings, so identical models get a number
                var name = group.Count() == 1 ? info.ModelText : $"{info.ModelText} {index++}";
                var device = CorsairDevice.TryCreate(info, name, _session, _sdk);

                if (device == null)
                    continue;

                Log.Info($"Device \"{name}\": type 0x{info.Type:X4}, {device.LightCount} light(s)");

                devices.Add(device);
            }
        }

        return devices;
    }

    private void OnSessionStateChanged(IntPtr context, IntPtr eventData)
    {
        // Called on an SDK thread: never throw
        try
        {
            if (eventData == IntPtr.Zero)
                return;

            var state = Marshal.ReadInt32(eventData);

            _session.Update(state);

            if (_disconnecting || _sdk.Reloading)
                return;

            // While iCUE is away the SDK alternates "connecting" and "timeout" every second,
            // for hours when the PC sleeps. Log only when reachability changes.
            var reachability = state switch
            {
                Native.StateConnected => "connected",
                Native.StateConnectionRefused => "connection refused (is the SDK turned on in iCUE?)",
                _ => NotReachable
            };

            if (reachability != _lastLoggedReachability)
            {
                Log.Info($"iCUE session: {reachability}");
                _lastLoggedReachability = reachability;
            }

            _stateChanged.Set();
        }
        catch (Exception ex)
        {
            Log.Error("The iCUE session handler failed", ex);
        }
    }
}

/// <summary>
/// The connection to iCUE. The SDK reconnects by itself, but iCUE does not keep the colors of
/// the session before, so devices compare <see cref="Number"/> to know when to write again.
/// </summary>
internal sealed class CorsairSession
{
    /// <summary>
    /// How long a new session is left alone before unchanged colors are written again. iCUE
    /// may only just have started and still be setting its devices up.
    /// </summary>
    private const long SettleMs = 2000;

    private volatile int _state = Native.StateClosed;
    private volatile int _number;
    private long _connectedAt;

    public int State => _state;

    /// <summary>Goes up with every new connection; 0 before the first.</summary>
    public int Number => _number;

    public bool IsSettled => _state == Native.StateConnected && Environment.TickCount64 - Interlocked.Read(ref _connectedAt) >= SettleMs;

    /// <summary>Ends the wait after a new connection that iCUE itself had no part in.</summary>
    public void Settle() => Interlocked.Exchange(ref _connectedAt, Environment.TickCount64 - SettleMs);

    /// <summary>Called on an SDK thread, one state at a time.</summary>
    public void Update(int state)
    {
        if (state == Native.StateConnected && _state != Native.StateConnected)
        {
            Interlocked.Exchange(ref _connectedAt, Environment.TickCount64);
            _number++;
        }

        _state = state;
    }
}

/// <summary>
/// The iCUE SDK library, reloaded before it wears out. SDK 4.0.84 stops at its millionth call:
/// that call and every later one never return, also after a disconnect and a new connect, until
/// the library is loaded afresh. At Chroma's frame rate that took about 13 hours. A reload takes
/// some 30 ms, during which iCUE's own lighting may show.
/// </summary>
internal sealed class CorsairSdk(CorsairSession session, Native.SessionStateChangedHandler onStateChanged)
{
    /// <summary>Well short of the limit, since the SDK may count calls of its own as well.</summary>
    internal const int ReloadAfterCalls = 500_000;

    private const int ConnectTimeoutMs = 2000;

    // Calls share it; a reload must have the library to itself
    private readonly ReaderWriterLockSlim _lock = new();

    private IntPtr _library;
    private Native.Disconnect? _disconnect;
    private Native.GetDevices? _getDevices;
    private Native.GetLedPositions? _getLedPositions;
    private Native.SetLedColors? _setLedColors;
    private int _calls;
    private volatile bool _reloading;

    public int Calls => Volatile.Read(ref _calls);

    /// <summary>The session closes and opens again by our own doing.</summary>
    public bool Reloading => _reloading;

    public int Connect()
    {
        if (_library == IntPtr.Zero)
            _library = IcueSdk.Load();

        _disconnect = Export<Native.Disconnect>("CorsairDisconnect");
        _getDevices = Export<Native.GetDevices>("CorsairGetDevices");
        _getLedPositions = Export<Native.GetLedPositions>("CorsairGetLedPositions");
        _setLedColors = Export<Native.SetLedColors>("CorsairSetLedColors");

        return Export<Native.Connect>("CorsairConnect")(onStateChanged, IntPtr.Zero);
    }

    // Without the lock: a call that never returns would hold it
    public void Disconnect() => _disconnect?.Invoke();

    public int GetDevices(ref Native.DeviceFilter filter, int sizeMax, Native.DeviceInfo[] devices, out int size)
    {
        Interlocked.Increment(ref _calls);
        return _getDevices!(ref filter, sizeMax, devices, out size);
    }

    public int GetLedPositions(byte[] deviceId, int sizeMax, Native.LedPosition[] ledPositions, out int size)
    {
        Interlocked.Increment(ref _calls);
        return _getLedPositions!(deviceId, sizeMax, ledPositions, out size);
    }

    public int SetLedColors(byte[] deviceId, int size, Native.LedColor[] ledColors)
    {
        _lock.EnterReadLock();

        try
        {
            var setLedColors = _setLedColors ?? throw new DeviceLostException("The iCUE SDK is not loaded.");

            Interlocked.Increment(ref _calls);
            return setLedColors(deviceId, size, ledColors);
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    /// <summary>
    /// Loads the library afresh when it has served long enough. True when it did, and the device
    /// that asked must write its colors again.
    /// </summary>
    public bool ReloadIfWorn()
    {
        if (Volatile.Read(ref _calls) < ReloadAfterCalls || session.State != Native.StateConnected)
            return false;

        _lock.EnterWriteLock();

        try
        {
            // Another device's thread may have been first
            if (_calls < ReloadAfterCalls)
                return false;

            var started = Environment.TickCount64;
            var calls = _calls;

            _reloading = true;
            _disconnect!();

            // Not to be called any more if loading it afresh fails
            _disconnect = null;
            _getDevices = null;
            _getLedPositions = null;
            _setLedColors = null;

            NativeLibrary.Free(_library);
            _library = IntPtr.Zero;
            _calls = 0;
            session.Update(Native.StateClosed);

            var error = Connect();

            if (error != Native.Success)
                throw new DeviceLostException($"CorsairConnect failed after reloading the iCUE SDK: {Native.Describe(error)}.");

            if (!SpinWait.SpinUntil(() => session.State == Native.StateConnected, ConnectTimeoutMs))
                throw new DeviceLostException("iCUE did not answer after reloading the iCUE SDK.");

            session.Settle();
            Log.Info($"Reloaded the iCUE SDK after {calls} calls, in {Environment.TickCount64 - started} ms");

            return true;
        }
        catch (DllNotFoundException ex)
        {
            throw new DeviceLostException($"The iCUE SDK could not be loaded again: {ex.Message}");
        }
        finally
        {
            _reloading = false;
            _lock.ExitWriteLock();
        }
    }

    private T Export<T>(string name) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(_library, name));
}

internal sealed class CorsairDevice : ILightingDevice
{
    private readonly CorsairSession _session;
    private readonly CorsairSdk _sdk;
    private readonly byte[] _id;
    private readonly Native.LedColor[] _colors;

    /// <summary>The session that has the colors in <see cref="_colors"/>; 0 when none does.</summary>
    private volatile int _writtenTo;

    /// <summary>The shortest gap between two writes of the same colors, for as long as they fail.</summary>
    private const long RetryMs = 900;

    private long _lastTry;

    public string Name { get; }

    public int LightCount => _colors.Length;

    public bool NeedsColors => _writtenTo != _session.Number && _session.IsSettled && (_writtenTo != 0 || Environment.TickCount64 - Interlocked.Read(ref _lastTry) >= RetryMs);

    public bool WriteFailed => _writtenTo == 0 && Interlocked.Read(ref _lastTry) != 0;

    public string Diagnostics => $"{_sdk.Calls} iCUE SDK calls since it was loaded";

    private CorsairDevice(byte[] id, string name, Native.LedColor[] colors, CorsairSession session, CorsairSdk sdk)
    {
        _sdk = sdk;
        _session = session;
        _id = id;
        Name = name;
        _colors = colors;
    }

    public static CorsairDevice? TryCreate(Native.DeviceInfo info, string name, CorsairSession session, CorsairSdk sdk)
    {
        var positions = new Native.LedPosition[Native.DeviceLedCountMax];
        var error = sdk.GetLedPositions(info.Id, positions.Length, positions, out var count);

        if (error != Native.Success || count <= 0)
        {
            Log.Warn($"Could not read the lights of \"{name}\": {Native.Describe(error)}");
            return null;
        }

        var colors = new Native.LedColor[count];

        for (var i = 0; i < count; i++)
            colors[i] = new Native.LedColor { Id = positions[i].Id, A = 255 };

        return new CorsairDevice(info.Id, name, colors, session, sdk);
    }

    public void Apply(ReadOnlySpan<Rgb> colors)
    {
        // Before the session is read, since it starts a new one
        var reloaded = _sdk.ReloadIfWorn();

        var session = _session.Number;
        var changed = reloaded || _lastTry == 0;
        var count = Math.Min(colors.Length, _colors.Length);

        for (var i = 0; i < count; i++)
        {
            var color = colors[i];

            if (_colors[i].R == color.R && _colors[i].G == color.G && _colors[i].B == color.B)
                continue;

            _colors[i].R = color.R;
            _colors[i].G = color.G;
            _colors[i].B = color.B;
            changed = true;
        }

        // The same colors go out again only once iCUE is ready for them: after a failed write,
        // or for a new session
        if (!changed && !NeedsColors)
            return;

        _writtenTo = 0;
        Interlocked.Exchange(ref _lastTry, Environment.TickCount64);

        var error = _sdk.SetLedColors(_id, _colors.Length, _colors);

        // Throwing tells the host the device is gone, for example after iCUE restarts
        if (error != Native.Success)
            throw new InvalidOperationException($"CorsairSetLedColors failed: {Native.Describe(error)}.");

        _writtenTo = session;
    }
}

/// <summary>
/// The parts of iCUESDK.h (SDK 4.0.84) this provider uses.
/// </summary>
internal static class Native
{
    public const int StringSize = 128;
    public const int DeviceCountMax = 64;
    public const int DeviceLedCountMax = 512;
    public const int DeviceTypeAll = unchecked((int)0xFFFFFFFF);

    public const int Success = 0;

    public const int StateClosed = 1;
    public const int StateConnectionRefused = 4;
    public const int StateConnected = 6;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void SessionStateChangedHandler(IntPtr context, IntPtr eventData);

    [StructLayout(LayoutKind.Sequential)]
    public struct DeviceFilter
    {
        public int DeviceTypeMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DeviceInfo
    {
        public int Type;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = StringSize)]
        public byte[] Id;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = StringSize)]
        public byte[] Serial;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = StringSize)]
        public byte[] Model;

        public int LedCount;

        public int ChannelCount;

        public readonly string IdText => Text(Id);

        public readonly string SerialText => Text(Serial);

        public readonly string ModelText => Text(Model) is { Length: > 0 } model ? model : "Corsair Device";
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct LedPosition
    {
        public uint Id;
        public double X;
        public double Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct LedColor
    {
        public uint Id;
        public byte R;
        public byte G;
        public byte B;
        public byte A;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int Connect(SessionStateChangedHandler onStateChanged, IntPtr context);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int Disconnect();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int GetDevices(ref DeviceFilter filter, int sizeMax, [In, Out] DeviceInfo[] devices, out int size);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int GetLedPositions(byte[] deviceId, int sizeMax, [In, Out] LedPosition[] ledPositions, out int size);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int SetLedColors(byte[] deviceId, int size, [In] LedColor[] ledColors);

    public static string Describe(int error) => error switch
    {
        0 => "success",
        1 => "not connected to iCUE",
        2 => "another app has exclusive control",
        3 => "incompatible protocol",
        4 => "invalid arguments",
        5 => "invalid operation",
        6 => "device not found",
        7 => "not allowed",
        _ => $"error {error}"
    };

    public static string DescribeState(int state) => state switch
    {
        1 => "closed",
        2 => "connecting",
        3 => "timeout",
        4 => "connection refused",
        5 => "connection lost",
        6 => "connected",
        _ => $"state {state}"
    };

    private static string Text(byte[]? value)
    {
        if (value == null)
            return "";

        var length = Array.IndexOf(value, (byte)0);

        return System.Text.Encoding.UTF8.GetString(value, 0, length < 0 ? value.Length : length).Trim();
    }
}
