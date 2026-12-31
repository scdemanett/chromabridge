// Licensed under the MIT license. See LICENSE.txt in the project root.

using System.Runtime.InteropServices;

namespace ChromaBridge;

/// <summary>
/// Remembers when the monitors last came back on after Windows turned them off. That happens
/// without a lock or sleep when only the display timeout passes, so <see cref="AwayMonitor"/>
/// does not see it. Uses the callback form of the power notification API, which needs no window.
/// </summary>
public sealed class DisplayMonitor : IDisposable
{
    private const int DeviceNotifyCallback = 2;
    private const int PbtPowerSettingChange = 0x8013;

    private const int StateUnknown = -1;
    private const int StateOff = 0;

    /// <summary>GUID_CONSOLE_DISPLAY_STATE: 0 off, 1 on, 2 dimmed.</summary>
    private static readonly Guid s_consoleDisplayState = new("6fe69556-704a-47a0-8f24-c28d936fda47");

    // Held for as long as Windows may call it
    private readonly DeviceNotifyCallbackRoutine _callback;
    private IntPtr _registration;
    private IntPtr _parameters;

    private volatile int _state = StateUnknown;
    private long _lastWake;

    public DisplayMonitor()
    {
        _callback = OnPowerEvent;

        try
        {
            _parameters = Marshal.AllocHGlobal(Marshal.SizeOf<SubscribeParameters>());
            Marshal.StructureToPtr(new SubscribeParameters { Callback = _callback }, _parameters, false);

            // Windows reports the current state right away, then every change
            var result = PowerSettingRegisterNotification(in s_consoleDisplayState, DeviceNotifyCallback, _parameters, out _registration);

            if (result != 0)
                Log.Warn($"Monitors turning off and on will not be noticed: power notification registration returned {result}");
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            Log.Warn($"Monitors turning off and on will not be noticed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    public bool IsOff => _state == StateOff;

    /// <summary>
    /// When the monitors last came back on, as a value of <see cref="Environment.TickCount64"/>,
    /// or 0 if they have not since this was created.
    /// </summary>
    public long LastWake => Interlocked.Read(ref _lastWake);

    public void Dispose()
    {
        if (_registration != IntPtr.Zero)
        {
            PowerSettingUnregisterNotification(_registration);
            _registration = IntPtr.Zero;
        }

        if (_parameters != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_parameters);
            _parameters = IntPtr.Zero;
        }
    }

    private uint OnPowerEvent(IntPtr context, int type, IntPtr setting)
    {
        // Called on a system thread: never throw
        try
        {
            if (type != PbtPowerSettingChange || setting == IntPtr.Zero
                || Marshal.PtrToStructure<Guid>(setting) != s_consoleDisplayState)
                return 0;

            var state = Marshal.ReadInt32(setting, SettingDataOffset);
            var previous = _state;

            if (state == StateOff && previous != StateOff)
            {
                Log.Info("The monitors are off");
            }
            else if (state != StateOff && previous == StateOff)
            {
                Interlocked.Exchange(ref _lastWake, Environment.TickCount64);
                Log.Info("The monitors are on again");
            }

            _state = state;
        }
        catch (Exception)
        {
        }

        return 0;
    }

    // POWERBROADCAST_SETTING: the setting's GUID, the data length, then the data
    private const int SettingDataOffset = 20;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint DeviceNotifyCallbackRoutine(IntPtr context, int type, IntPtr setting);

    [StructLayout(LayoutKind.Sequential)]
    private struct SubscribeParameters
    {
        public DeviceNotifyCallbackRoutine Callback;
        public IntPtr Context;
    }

    [DllImport("powrprof.dll")]
    private static extern uint PowerSettingRegisterNotification(in Guid setting, int flags, IntPtr recipient, out IntPtr registrationHandle);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSettingUnregisterNotification(IntPtr registrationHandle);
}
