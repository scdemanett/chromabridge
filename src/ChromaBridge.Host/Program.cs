// Licensed under the MIT license. See LICENSE.txt in the project root.

using System.Diagnostics;
using ChromaBridge.Chroma;
using ChromaBridge.Providers;
using ChromaBridge.Providers.Asus;
using ChromaBridge.Providers.Corsair;
using ChromaBridge.Providers.OpenRgb;

namespace ChromaBridge.Host;

/// <summary>
/// The provider host: one process per provider, because Razer allows one app ID per process.
/// The service starts it with "--provider &lt;id&gt;", sends settings as JSON lines on standard
/// input, and reads status as JSON lines from standard output. Closing standard input, or a
/// "stop" message, shuts the host down cleanly so lighting control is handed back.
///
/// Exit codes: 0 stopped on request, 2 lost its devices (the service restarts it),
/// 3 cannot run at all (the service does not restart it).
/// </summary>
internal static class Program
{
    private const int ExitStopped = 0;
    private const int ExitDeviceLost = 2;
    private const int ExitCannotRun = 3;

    private static readonly CancellationTokenSource s_stopping = new();
    private static readonly object s_outputLock = new();
    private static readonly ManualResetEventSlim s_settingsReceived = new(false);

    private static volatile ProviderSettings s_settings = new();

    /// <summary>So the provider never ends up with older settings than <see cref="s_settings"/>.</summary>
    private static readonly object s_configureLock = new();
    private static volatile ColorCorrection s_correction = ColorCorrection.Identity;
    private static volatile DeviceWorker[] s_workers = [];
    private static volatile List<DeviceStatus> s_excludedDevices = [];
    private static volatile ILightingProvider? s_provider;
    private static volatile string s_message = "Starting...";
    private static volatile bool s_chromaLive;
    private static volatile bool s_deviceLost;

    private static ProviderState s_state = ProviderState.Starting;
    private static long s_framesReceived;

    /// <summary>The newest <see cref="ChromaFrame"/>; until one arrives, what the host before this one last had.</summary>
    private static volatile object? s_lastFrame;

    /// <summary>Null for a provider that cannot light its devices while the PC is locked.</summary>
    private static volatile LockScreenCycle? s_lockScreen;

    /// <summary>Where the host before this one was in the cycle, if it ran.</summary>
    private static long? s_lockCycleStart;

    private static string s_providerId = "";

    private static int Main(string[] args)
    {
        s_providerId = ReadProviderId(args);

        Log.Initialize("host-" + (s_providerId.Length > 0 ? s_providerId : "unknown"));
        Log.Info($"ChromaBridge host v{ProcessInfo.Version} starting for provider '{s_providerId}' (elevated: {ProcessInfo.IsElevated})");

        using var provider = CreateProvider(s_providerId);

        s_provider = provider;

        if (provider == null)
        {
            Log.Error($"Unknown provider '{s_providerId}'");
            Fault("This provider is not available in this build yet.");
            return ExitCannotRun;
        }

        // "--standalone" runs without a service, for testing: default settings, no input
        if (args.Contains("--standalone", StringComparer.OrdinalIgnoreCase))
        {
            s_settings = new BridgeSettings().For(s_providerId);
            s_correction = new ColorCorrection(s_settings);
        }
        else
        {
            var input = new Thread(ReadInput) { IsBackground = true, Name = "Input" };
            input.Start();

            // The service sends the settings first; they decide which devices are excluded
            s_settingsReceived.Wait(TimeSpan.FromSeconds(5), s_stopping.Token);
        }

        // iCUE turns the SDK away while the PC is locked and runs its own effect
        using var away = s_providerId == KnownProviders.Corsair ? null : new AwayMonitor();
        using var statusTimer = new Timer(_ => WriteStatus(), null, 0, 1000);

        ChromaBroadcastClient? chroma = null;

        try
        {
            s_state = ProviderState.WaitingForDevices;

            lock (s_configureLock)
                provider.Configure(s_settings);

            var devices = provider.Connect(message => s_message = message, s_stopping.Token);

            s_workers = CreateWorkers(devices);

            foreach (var worker in s_workers)
                worker.Start(s_stopping.Token);

            // Before Razer connects, so a real frame always comes after it. Not while the lock
            // screen cycle is about to carry on: the old color would flash up in between
            if (s_lastFrame is ChromaFrame restored && !(s_lockCycleStart != null && away is { IsLocked: true }))
            {
                Log.Info($"Restoring the last color: {restored}");

                foreach (var worker in s_workers)
                    worker.Post(restored);
            }

            if (away != null)
                s_lockScreen = new LockScreenCycle(() => away.IsLocked && s_settings.CycleWhileLocked, PostToWorkers, s_lastFrame as ChromaFrame?, s_lockCycleStart);

            chroma = new ChromaBroadcastClient();
            chroma.FrameReceived += OnFrame;
            chroma.LiveChanged += live =>
            {
                s_chromaLive = live;
                Log.Info(live ? "Razer Chroma Broadcast connected" : "Razer Chroma Broadcast disconnected");
            };

            chroma.Start(AppIds.Get(s_providerId));

            s_state = ProviderState.Running;
            s_message = s_workers.Length == 0 ? "Every device is excluded." : "Following Razer Chroma.";

            Log.Info($"Running with {s_workers.Length} device(s)");

            s_stopping.Token.WaitHandle.WaitOne();
        }
        catch (OperationCanceledException) when (s_stopping.IsCancellationRequested)
        {
        }
        catch (ChromaBroadcastException ex)
        {
            Log.Error("Could not connect to Razer Chroma Broadcast", ex);
            Shutdown(chroma, provider);
            Fault(ex.Message);
            return ExitCannotRun;
        }
        catch (Exception ex)
        {
            // Not a lost device, but worth a retry (a vendor service not up yet, a download
            // that failed): say why before leaving, so the restart message has a reason
            Log.Error("The host failed", ex);
            Shutdown(chroma, provider);
            Report(ProviderState.Restarting, ex.Message);
            return ExitDeviceLost;
        }

        Shutdown(chroma, provider);

        Log.Info(s_deviceLost ? "Stopped: a device was lost" : "Stopped");

        // Carries the newest frame, which no timed status may have yet, for the next host
        Report(ProviderState.Restarting, "Reconnecting...");

        return s_deviceLost ? ExitDeviceLost : ExitStopped;
    }

    private static string ReadProviderId(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--provider", StringComparison.OrdinalIgnoreCase))
                return args[i + 1].ToLowerInvariant();
        }

        return "";
    }

    private static ILightingProvider? CreateProvider(string id) => id switch
    {
        KnownProviders.Asus => new AsusProvider(),
        KnownProviders.Corsair => new CorsairProvider(),
        KnownProviders.OpenRgb => new OpenRgbProvider(),
        _ => null
    };

    private static DeviceWorker[] CreateWorkers(IReadOnlyList<ILightingDevice> devices)
    {
        var settings = s_settings;
        var workers = new List<DeviceWorker>();
        var excluded = new List<DeviceStatus>();

        foreach (var device in devices)
        {
            if (settings.IsExcluded(device.Name))
            {
                Log.Info($"Excluded in settings: \"{device.Name}\"");
                excluded.Add(new DeviceStatus { Name = device.Name, Lights = device.LightCount, Excluded = true });
                continue;
            }

            var name = device.Name;

            // Read through s_settings on every frame so a mapping change applies at once
            workers.Add(new DeviceWorker(device, () => s_settings.MappingFor(name), () => s_correction, OnDeviceLost));
        }

        s_excludedDevices = excluded;

        return [.. workers];
    }

    private static void OnFrame(ChromaFrame frame)
    {
        var first = Interlocked.Increment(ref s_framesReceived) == 1;

        if (first)
            Log.Info($"First Chroma frame: {frame}");

        if (first || !IsBlack(frame))
            Volatile.Write(ref s_lastColorStamp, Environment.TickCount64);

        s_lastFrame = frame;

        if (s_lockScreen is { } lockScreen)
            lockScreen.OnRazerFrame(frame);
        else
            PostToWorkers(frame);
    }

    private static void PostToWorkers(ChromaFrame frame)
    {
        foreach (var worker in s_workers)
            worker.Post(frame);
    }

    private static void OnDeviceLost()
    {
        s_deviceLost = true;
        s_stopping.Cancel();
    }

    private static void Shutdown(ChromaBroadcastClient? chroma, ILightingProvider provider)
    {
        chroma?.Dispose();
        s_lockScreen?.Dispose();

        // Wait so no worker is mid-write when control is released
        s_stopping.Cancel();

        foreach (var worker in s_workers)
            worker.Join();

        try
        {
            provider.Disconnect();
        }
        catch (Exception ex)
        {
            Log.Error("Failed releasing the provider", ex);
        }
    }

    /// <summary>
    /// How long a requested stop may take. Just under the 10 s after which the service ends a
    /// host itself, so it also holds when the service crashed and cannot.
    /// </summary>
    private const int StopDeadlineMs = 9000;

    /// <summary>Reads messages from the service until it asks for a stop or goes away.</summary>
    private static void ReadInput()
    {
        try
        {
            string? line;

            while ((line = Console.In.ReadLine()) != null)
            {
                var message = BridgeJson.TryParseMessage(line);

                if (message == null)
                    continue;

                if (message.Type == MessageTypes.Stop)
                    break;

                if (message.Type == MessageTypes.ProviderSettings && message.ProviderSettings != null)
                {
                    if (message.VerboseLogging is bool verbose)
                        Log.VerboseEnabled = verbose;

                    lock (s_configureLock)
                    {
                        s_settings = message.ProviderSettings;
                        s_provider?.Configure(message.ProviderSettings);
                    }

                    s_correction = new ColorCorrection(message.ProviderSettings);

                    if (ChromaFrame.FromColorRefs(message.LastFrame) is { } last)
                        s_lastFrame ??= last;

                    // Read once, after the signal below
                    if (!s_settingsReceived.IsSet)
                        s_lockCycleStart = message.LockCycleStart;

                    s_settingsReceived.Set();

                    // A game that set one color sends no frame for the change to show on
                    foreach (var worker in s_workers)
                        worker.Refresh();

                    Log.Info($"Settings: gamma {s_correction.Gamma}, saturation {s_correction.Saturation}, brightness {s_correction.Brightness}, {message.ProviderSettings.ExcludedDevices.Count} excluded device(s)");
                }
            }
        }
        catch (IOException)
        {
        }

        // Standard input closing means the service is gone: stop and hand control back
        var wasRunning = s_state == ProviderState.Running;

        // Nobody is left to end this process if a vendor call hangs during the shutdown
        new Thread(() =>
        {
            Thread.Sleep(StopDeadlineMs);
            Log.Error($"The host did not shut down within {StopDeadlineMs / 1000} s; ending it");

            // Not Environment.Exit, which can wait on the very library that hangs
            Process.GetCurrentProcess().Kill();
        })
        { IsBackground = true, Name = "Stop failsafe" }.Start();

        s_stopping.Cancel();

        // While still looking for devices the main thread can be inside a vendor call that
        // takes up to a minute and cannot be cancelled. While nothing is held, just leave.
        // Otherwise the main thread hands control back, within the deadline above.
        if (!wasRunning)
        {
            Thread.Sleep(2000);

            if (s_provider is { HoldsControl: true })
                return;

            Log.Info("Stopped while waiting for devices");
            Environment.Exit(ExitStopped);
        }
    }

    private static long s_lastFrames;
    private static long s_lastFrameStamp = Environment.TickCount64;

    /// <summary>When a frame with any color in it last arrived; set by the first frame too.</summary>
    private static long s_lastColorStamp;

    /// <summary>Black for this long, while frames keep arriving, means the tile is in no Studio layer.</summary>
    private const long OnlyBlackAfterMs = 5000;

    /// <summary>No frames for this long, while Razer says it is connected, is worth a log line.</summary>
    private const long StalledAfterMs = 10000;

    private static long s_stalledSince;
    private static bool s_stallLogged;
    private static bool s_onlyBlackLogged;
    private static int s_statusTicks;

    /// <summary>
    /// Logs the transitions a user would describe as "it stopped following" or "it went
    /// dark": frames stopping and resuming, and Razer sending only black and color again.
    /// Once a minute, with verbose logging on, the frame and write rates as well.
    /// </summary>
    private static void LogFrameFlow(ProviderStatus status, long frames, long now)
    {
        if (status.ChromaConnected && frames == s_lastFrames)
        {
            if (s_stalledSince == 0)
                s_stalledSince = now;
            else if (!s_stallLogged && now - s_stalledSince >= StalledAfterMs)
            {
                Log.Info($"No Chroma frames for {StalledAfterMs / 1000} s while Razer reports connected; the last was {s_lastFrame}");
                s_stallLogged = true;
            }
        }
        else
        {
            if (s_stallLogged)
                Log.Info($"Chroma frames resumed after {(now - s_stalledSince) / 1000} s");

            s_stalledSince = 0;
            s_stallLogged = false;
        }

        // Judged only while Razer is connected: a disconnect is not color coming back
        if (status.ChromaConnected && status.OnlyBlack != s_onlyBlackLogged)
        {
            Log.Info(status.OnlyBlack ? "Razer is sending only black" : "Razer is sending color again");
            s_onlyBlackLogged = status.OnlyBlack;
        }

        if (++s_statusTicks % 60 == 0 && Log.VerboseEnabled)
        {
            var devices = string.Join("; ", status.Devices.Where(d => !d.Excluded)
                .Select(d => $"\"{d.Name}\" {d.UpdatesPerSecond} writes/s, {d.ApplyMilliseconds} ms each, {d.Failures} failed"));

            var workers = string.Join("; ", s_workers.Select(w => $"\"{w.Name}\" slowest {w.TakeSlowestMilliseconds()} ms{(w.Diagnostics is { } more ? $", {more}" : "")}"));

            Log.Verbose($"Razer {status.FramesPerSecond} frames/s, live {status.ChromaConnected}, state {status.State}; {devices}; in the last minute: {workers}");
        }
    }

    private static bool IsBlack(ChromaFrame frame)
    {
        for (var i = 0; i < ChromaFrame.ColorCount; i++)
        {
            if (frame[i].ToColorRef() != 0)
                return false;
        }

        return true;
    }

    /// <summary>A write running this long is taken to never return.</summary>
    private const long StuckWriteMs = 10000;

    private static int s_stuckChecks;
    private static bool s_stuckHandled;

    /// <summary>
    /// Restarts the host when a device's write has not returned. A vendor SDK can block
    /// forever inside a call, typically one made as its software comes back after a lock or
    /// sleep; the worker then writes nothing, fails nothing and logs nothing. Seen on two
    /// checks in a row, so a frame caught mid-flight by the PC going to sleep does not count.
    /// </summary>
    private static void CheckForStuckWrites()
    {
        if (s_stuckHandled || s_state != ProviderState.Running)
            return;

        var stuck = s_workers.FirstOrDefault(x => x.WriteMilliseconds >= StuckWriteMs);

        if (stuck == null)
        {
            s_stuckChecks = 0;
            return;
        }

        if (++s_stuckChecks < 2)
            return;

        s_stuckHandled = true;

        Log.Error($"A write to \"{stuck.Name}\" has not returned for {stuck.WriteMilliseconds / 1000} s; the vendor's software is not answering{(stuck.Diagnostics is { } more ? $" ({more})" : "")}. Restarting the host.");

        // The stuck thread may hold the SDK, so a clean shutdown is not guaranteed either
        new Thread(() =>
        {
            Thread.Sleep(8000);
            Log.Error("The host could not shut down cleanly after a stuck write; exiting");
            Environment.Exit(ExitDeviceLost);
        })
        { IsBackground = true, Name = "Stuck write failsafe" }.Start();

        OnDeviceLost();
    }

    /// <summary>
    /// Restarts the host when a device is gone, and gives a device that lost its colors the last
    /// ones again, when no frame has come along to do either.
    /// </summary>
    private static void CheckConnections()
    {
        if (s_state != ProviderState.Running || s_stopping.IsCancellationRequested)
            return;

        foreach (var worker in s_workers)
        {
            try
            {
                worker.CheckConnection();
            }
            catch (DeviceLostException ex)
            {
                Log.Info($"\"{worker.Name}\": {ex.Message} Reconnecting.");
                OnDeviceLost();
                return;
            }
        }
    }

    private static void WriteStatus()
    {
        try
        {
            CheckForStuckWrites();
            CheckConnections();

            var frames = Interlocked.Read(ref s_framesReceived);
            var now = Environment.TickCount64;
            var seconds = Math.Max((now - s_lastFrameStamp) / 1000.0, 0.001);

            var status = new ProviderStatus
            {
                Id = s_providerId,
                DisplayName = KnownProviders.DisplayName(s_providerId),
                State = s_state,
                Message = s_message,
                ChromaConnected = s_chromaLive,
                FramesPerSecond = Math.Round((frames - s_lastFrames) / seconds, 1),
                OnlyBlack = s_chromaLive && frames > s_lastFrames && now - Volatile.Read(ref s_lastColorStamp) >= OnlyBlackAfterMs
            };

            foreach (var worker in s_workers)
                status.Devices.Add(worker.TakeStatus());

            status.Devices.AddRange(s_excludedDevices);

            LogFrameFlow(status, frames, now);

            s_lastFrames = frames;
            s_lastFrameStamp = now;

            WriteMessage(new BridgeMessage { Type = MessageTypes.ProviderStatus, ProviderStatus = status, LastFrame = LastFrame, LockCycleStart = LockCycleStart });
        }
        catch (Exception ex)
        {
            Log.Error("Failed reporting status", ex);
        }
    }

    private static void Fault(string message) => Report(ProviderState.Faulted, message);

    // Until this host has its own, the one it was given, for another host after it
    private static long? LockCycleStart => s_lockScreen is { } lockScreen ? lockScreen.CycleStart : s_lockCycleStart;

    private static void Report(ProviderState state, string message)
    {
        WriteMessage(new BridgeMessage
        {
            Type = MessageTypes.ProviderStatus,
            ProviderStatus = new ProviderStatus
            {
                Id = s_providerId,
                DisplayName = KnownProviders.DisplayName(s_providerId),
                State = state,
                Message = message
            },
            LastFrame = LastFrame,
            LockCycleStart = LockCycleStart
        });
    }

    private static uint[]? LastFrame => (s_lastFrame as ChromaFrame?)?.ToColorRefs();

    private static void WriteMessage(BridgeMessage message)
    {
        lock (s_outputLock)
        {
            try
            {
                Console.Out.WriteLine(BridgeJson.Serialize(message));
                Console.Out.Flush();
            }
            catch (IOException)
            {
            }
        }
    }
}
