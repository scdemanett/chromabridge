// Licensed under the MIT license. See LICENSE.txt in the project root.

using System.Diagnostics;
using System.Runtime.InteropServices;
using ChromaBridge.Service.OpenRgb;
using ChromaBridge.Service.Updates;

namespace ChromaBridge.Service;

/// <summary>
/// The ChromaBridge helper. It has no window: it starts one host process per enabled
/// provider, keeps them running, owns the settings file, and answers the tray app over a
/// named pipe. Lighting keeps working when the tray app is closed; "Exit app and helper" in
/// the tray app stops this process, its hosts and the OpenRGB it started.
///
/// It needs administrator rights for ASUS (the host processes inherit them), so it is meant
/// to be started by a logon scheduled task that runs with highest privileges.
///
/// Switches:
///   --stop                          asks a running service to shut down cleanly
///   --register-startup [--user SID] creates the logon task (needs administrator rights)
///   --disable-startup [--user SID]  keeps the task for starting on demand, not at logon
///   --unregister-startup            removes the logon task (needs administrator rights)
/// </summary>
internal static class Program
{
    private static readonly object s_settingsLock = new();
    private static readonly Dictionary<string, ProviderSupervisor> s_supervisors = new(StringComparer.OrdinalIgnoreCase);

    private static readonly OpenRgbManager s_openRgb = new();
    private static readonly UpdateManager s_updates = new();

    /// <summary>Set by --stop, the installer or "Exit app and helper" in the tray app.</summary>
    private static EventWaitHandle? s_stopEvent;

    private static BridgeSettings s_settings = new();
    private static bool s_startsAtLogin;
    private static long s_startsAtLoginChecked;

    private static int Main(string[] args)
    {
        if (args.Contains("--stop", StringComparer.OrdinalIgnoreCase))
        {
            if (EventWaitHandle.TryOpenExisting(BridgePaths.ServiceStopEventName, out var existing))
            {
                using (existing)
                    existing.Set();
            }

            return 0;
        }

        var disableStartup = args.Contains("--disable-startup", StringComparer.OrdinalIgnoreCase);

        if (disableStartup || args.Contains("--register-startup", StringComparer.OrdinalIgnoreCase))
        {
            // The folder is checked before anything (the log included) is written into it
            if (!DataDirectory.Secure())
                return 1;

            Log.Initialize("setup");

            return StartupTask.Register(ReadOption(args, "--user"), atLogon: !disableStartup) ? 0 : 1;
        }

        if (args.Contains("--unregister-startup", StringComparer.OrdinalIgnoreCase))
        {
            Log.Initialize("setup");

            return StartupTask.Unregister() ? 0 : 1;
        }

        using var mutex = new Mutex(true, BridgePaths.ServiceMutexName, out var first);

        if (!first)
        {
            // Say so in the log, or a helper that "never started" is a mystery (the logon task
            // firing while an older helper is still releasing its devices does this)
            if (DataDirectory.Secure())
            {
                Log.Initialize("service");
                Log.Info($"Another ChromaBridge helper is already running; this one (PID {Environment.ProcessId}) exits");
            }

            return 1;
        }

        // The folder would hold settings this elevated process trusts; it is checked before
        // anything, the log included, is written into it
        if (!DataDirectory.Secure())
            return 1;

        Log.Initialize("service");
        Log.Info($"ChromaBridge service v{ProcessInfo.Version} starting (elevated: {ProcessInfo.IsElevated})");

        using var stopEvent = new EventWaitHandle(false, EventResetMode.ManualReset, BridgePaths.ServiceStopEventName);
        using var stopping = new CancellationTokenSource();

        s_stopEvent = stopEvent;

        s_settings = SettingsStore.Load();
        Log.VerboseEnabled = s_settings.VerboseLogging;

        Log.Info(DescribeEnvironment());
        PowerEvents.Start();

        foreach (var (id, _) in KnownProviders.All)
            s_supervisors[id] = new ProviderSupervisor(id, s_settings.For(id));

        foreach (var supervisor in s_supervisors.Values)
            supervisor.Start();

        ConfigureOpenRgb(s_settings);
        s_openRgb.Start(stopping.Token);

        UpdateManager.RelaunchTrayAfterUpdate();
        s_updates.SetAutomatic(s_settings.CheckForUpdates);
        s_updates.Start(stopping.Token);

        new ControlPipeServer(Handle).Start(stopping.Token);

        Log.Info("Ready");

        stopEvent.WaitOne();

        Log.Info("Stopping...");

        stopping.Cancel();

        // Stop the hosts together: each one waits for its own devices to be released
        Task.WaitAll([.. s_supervisors.Values.Select(x => Task.Run(x.Stop))], TimeSpan.FromSeconds(15));

        // After the hosts, so the OpenRGB provider is not still writing to it
        s_openRgb.Stop();
        PowerEvents.Stop();

        Log.Info("Stopped");

        return 0;
    }

    /// <summary>
    /// The facts a log reader needs before anything else: what this PC runs, which edition
    /// this is, and whether Razer's Chroma Broadcast library is there at all.
    /// </summary>
    private static string DescribeEnvironment()
    {
        string chroma;

        try
        {
            var path = Path.Combine(Environment.SystemDirectory, "RzChromaBroadcastAPI64.dll");
            chroma = File.Exists(path) ? FileVersionInfo.GetVersionInfo(path).FileVersion ?? "unknown version" : "not installed";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            chroma = "unreadable";
        }

        return $"Environment: {RuntimeInformation.OSDescription}, .NET {Environment.Version}, {Environment.ProcessorCount} logical processors; " +
               $"{BridgePaths.Edition} edition in \"{BridgePaths.InstallDirectory}\"; Razer Chroma Broadcast API {chroma}; " +
               $"session {Process.GetCurrentProcess().SessionId} as {Environment.UserName}; verbose logging {(Log.VerboseEnabled ? "on" : "off")}";
    }

    /// <summary>Answers one request from the tray app, noting any that take long enough to make the window lag.</summary>
    private static BridgeMessage Handle(BridgeMessage request)
    {
        var started = Stopwatch.GetTimestamp();
        var reply = HandleCore(request);
        var elapsed = Stopwatch.GetElapsedTime(started);

        if (elapsed.TotalSeconds >= 2)
            Log.Warn($"Request '{request.Type}' took {elapsed.TotalSeconds:F1} s to answer");
        else
            Log.Verbose($"Request '{request.Type}' answered with '{reply.Type}' in {elapsed.TotalMilliseconds:F0} ms");

        return reply;
    }

    private static BridgeMessage HandleCore(BridgeMessage request)
    {
        switch (request.Type)
        {
            case MessageTypes.GetStatus:
                return new BridgeMessage { Type = MessageTypes.Status, Status = CreateStatus() };

            case MessageTypes.GetSettings:
                lock (s_settingsLock)
                    return new BridgeMessage { Type = MessageTypes.Settings, Settings = s_settings.Clone() };

            case MessageTypes.SetSettings when request.Settings != null:
                return ApplySettings(request.Settings);

            case MessageTypes.CheckForUpdates:
                s_updates.RequestCheck();
                return new BridgeMessage { Type = MessageTypes.Status, Status = CreateStatus() };

            // The client only asks; what gets installed is decided and verified here
            case MessageTypes.InstallUpdate:
                s_updates.RequestInstall();
                return new BridgeMessage { Type = MessageTypes.Status, Status = CreateStatus() };

            // Stopping closes the pipe, so it waits a moment for the reply to go out: the app
            // takes the reply as proof that the helper heard it
            case MessageTypes.Shutdown:
                Log.Info("The app asked the helper to stop");
                _ = Task.Delay(250).ContinueWith(_ => s_stopEvent?.Set(), TaskScheduler.Default);
                return new BridgeMessage { Type = MessageTypes.Shutdown };

            default:
                return new BridgeMessage { Type = MessageTypes.Error, Error = $"Unknown request '{request.Type}'." };
        }
    }

    private static BridgeMessage ApplySettings(BridgeSettings settings)
    {
        lock (s_settingsLock)
        {
            var previous = s_settings;
            s_settings = settings.Normalize();

            var changes = DescribeChanges(previous, s_settings);

            if (changes.Length > 0)
                Log.Info($"Settings from the app: {changes}");
            else
                Log.Verbose("Settings from the app: no change");

            Log.VerboseEnabled = s_settings.VerboseLogging;

            try
            {
                SettingsStore.Save(s_settings);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Error("Could not save the settings file", ex);
            }

            foreach (var (id, supervisor) in s_supervisors)
                supervisor.UpdateSettings(s_settings.For(id));

            ConfigureOpenRgb(s_settings);
            s_updates.SetAutomatic(s_settings.CheckForUpdates);

            return new BridgeMessage { Type = MessageTypes.Settings, Settings = s_settings.Clone() };
        }
    }

    /// <summary>What the app changed, in the words the log reader needs ("corsair off; asus gamma 1 -> 2").</summary>
    private static string DescribeChanges(BridgeSettings previous, BridgeSettings next)
    {
        var changes = new List<string>();

        if (previous.CheckForUpdates != next.CheckForUpdates)
            changes.Add($"update checks {(next.CheckForUpdates ? "on" : "off")}");

        if (previous.VerboseLogging != next.VerboseLogging)
            changes.Add($"verbose logging {(next.VerboseLogging ? "on" : "off")}");

        if (previous.CycleWhileLocked != next.CycleWhileLocked)
            changes.Add($"color cycle while locked {(next.CycleWhileLocked ? "on" : "off")}");

        foreach (var (id, _) in KnownProviders.All)
        {
            var before = previous.For(id);
            var after = next.For(id);

            if (before.Enabled != after.Enabled)
                changes.Add($"{id} {(after.Enabled ? "on" : "off")}");

            if (before.Gamma != after.Gamma)
                changes.Add($"{id} gamma {before.Gamma} -> {after.Gamma}");

            if (before.Saturation != after.Saturation)
                changes.Add($"{id} saturation {before.Saturation} -> {after.Saturation}");

            if (before.Brightness != after.Brightness)
                changes.Add($"{id} brightness {before.Brightness} -> {after.Brightness}");

            if (before.LightPlayStationControllers != after.LightPlayStationControllers)
                changes.Add($"{id} PlayStation controllers {(after.LightPlayStationControllers ? "on" : "off")}");

            foreach (var device in after.ExcludedDevices.Except(before.ExcludedDevices, StringComparer.OrdinalIgnoreCase))
                changes.Add($"{id} \"{device}\" off");

            foreach (var device in before.ExcludedDevices.Except(after.ExcludedDevices, StringComparer.OrdinalIgnoreCase))
                changes.Add($"{id} \"{device}\" on");

            foreach (var (device, mapping) in after.Mappings)
            {
                if (!before.Mappings.TryGetValue(device, out var old) || old != mapping)
                    changes.Add($"{id} \"{device}\" mapped {mapping}");
            }
        }

        return string.Join("; ", changes);
    }

    private static void ConfigureOpenRgb(BridgeSettings settings)
    {
        var openRgb = settings.For(KnownProviders.OpenRgb);

        s_openRgb.Configure(openRgb.Enabled, openRgb.SkipVendors, openRgb.ExcludedDevices, openRgb.LightPlayStationControllers);
    }

    private static string? ReadOption(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }

        return null;
    }

    /// <summary>Asks Task Scheduler at most every five seconds; the tray app polls every second.</summary>
    private static bool StartsAtLogin()
    {
        var now = Environment.TickCount64;

        if (s_startsAtLoginChecked == 0 || now - s_startsAtLoginChecked > 5000)
        {
            s_startsAtLogin = StartupTask.StartsAtLogon();
            s_startsAtLoginChecked = now;
        }

        return s_startsAtLogin;
    }

    private static BridgeStatus CreateStatus()
    {
        var status = new BridgeStatus { Version = ProcessInfo.Version, Elevated = ProcessInfo.IsElevated, StartsAtLogin = StartsAtLogin(), Update = s_updates.Status };

        foreach (var (id, _) in KnownProviders.All)
        {
            var providerStatus = s_supervisors[id].Status;

            // While OpenRGB itself is being downloaded or started, say that instead of the
            // provider's "waiting for OpenRGB"
            if (id == KnownProviders.OpenRgb && providerStatus.State != ProviderState.Running && s_openRgb.Message is { } message)
            {
                providerStatus = new ProviderStatus
                {
                    Id = providerStatus.Id,
                    DisplayName = providerStatus.DisplayName,
                    State = providerStatus.State,
                    Message = message,
                    Devices = providerStatus.Devices
                };
            }

            status.Providers.Add(providerStatus);
        }

        return status;
    }
}
