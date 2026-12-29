// Licensed under the MIT license. See LICENSE.txt in the project root.

using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ChromaBridge.Service.OpenRgb;

/// <summary>
/// Runs OpenRGB for the OpenRGB provider, so the user does not have to install or start it.
///
/// What it does, and the limits it keeps:
/// - Downloads one pinned OpenRGB release from OpenRGB's official release host the first
///   time the provider is turned on, and only uses it if its SHA-256 matches.
/// - Keeps the program in the administrator-only data folder, so it cannot be swapped out.
/// - Starts it as the logged-in user without administrator rights, with no window, serving
///   its SDK on this PC only.
/// - Writes its settings so detectors for vendors that ChromaBridge drives natively are off.
/// - Turns the PlayStation controller detectors off unless the user asked for them.
/// - Never installs PawnIO, so OpenRGB cannot reach memory or motherboard buses.
/// - Leaves an OpenRGB the user runs themselves alone: if something already serves the SDK
///   port, that one is used and nothing is started.
/// </summary>
internal sealed class OpenRgbManager
{
    private static readonly string Version = Bundles.OpenRgb.Version;
    private const string ExeName = "OpenRGB.exe";
    private const int SdkPort = 6742;

    /// <summary>
    /// Detectors that are always off, whatever vendors are skipped. "HID LampArray Device"
    /// claims any device that speaks the generic LampArray standard, whoever made it, so a
    /// vendor rule cannot keep it away from devices their own software drives (it picked up
    /// a Razer keyboard that Synapse owns).
    /// </summary>
    private static readonly string[] s_alwaysOff = ["HID LampArray Device"];

    private static readonly TimeSpan s_initialRestartDelay = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan s_maxRestartDelay = TimeSpan.FromMinutes(2);

    private readonly object _lock = new();
    private readonly AutoResetEvent _wake = new(false);

    private bool _wanted;
    private string[] _skipVendors = [];
    private string[] _excludedDevices = [];
    private bool _lightPlayStation;
    private string[] _runningWith = [];
    private KillOnCloseJob? _job;
    private Process? _process;
    private TimeSpan _restartDelay = s_initialRestartDelay;
    private DateTime _notBefore = DateTime.MinValue;
    private volatile string? _message;

    /// <summary>Where the pinned OpenRGB release is unpacked. Administrators only may write here.</summary>
    private static string InstallDirectory => Path.Combine(BridgePaths.DataDirectory, "openrgb", Version);

    /// <summary>OpenRGB writes its settings and logs here as the logged-in user.</summary>
    private static string ConfigDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), BridgePaths.ProductName, "OpenRGB");

    /// <summary>What the manager is doing or why OpenRGB is not running; null when all is well.</summary>
    public string? Message => _message;

    private Thread? _thread;

    public void Start(CancellationToken stoppingToken)
    {
        _thread = new Thread(() => Run(stoppingToken)) { IsBackground = true, Name = "OpenRGB Manager" };
        _thread.Start();
    }

    /// <summary>
    /// Says whether OpenRGB should be running, which vendors it must leave alone, which of its
    /// devices the user has switched off, and whether it may light PlayStation controllers. A switched-off device gets its detector turned
    /// off too, so OpenRGB does not open it at all and whatever else drives it keeps control.
    /// </summary>
    public void Configure(bool wanted, IEnumerable<string> skipVendors, IEnumerable<string> excludedDevices, bool lightPlayStation)
    {
        lock (_lock)
        {
            _wanted = wanted;
            _lightPlayStation = lightPlayStation;
            _skipVendors = [.. skipVendors.Order(StringComparer.OrdinalIgnoreCase)];
            _excludedDevices = [.. excludedDevices.Select(x => x.Trim()).Where(x => x.Length > 0).Order(StringComparer.OrdinalIgnoreCase)];
        }

        _wake.Set();
    }

    /// <summary>
    /// Stops the OpenRGB this manager started. Called when the service shuts down, after its
    /// token is cancelled: the manager thread is given time to finish what it is doing (it may
    /// be unpacking or starting OpenRGB), so no OpenRGB is started after this returns.
    /// </summary>
    public void Stop()
    {
        _wake.Set();
        _thread?.Join(TimeSpan.FromSeconds(20));
        StopProcess();
    }

    private void Run(CancellationToken stoppingToken)
    {
        var handles = new[] { _wake, stoppingToken.WaitHandle };

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                Reconcile(stoppingToken);
            }
            catch (Exception ex)
            {
                Log.Error("[openrgb] Managing OpenRGB failed", ex);
                Fail("ChromaBridge could not start OpenRGB. See the service log.");
            }

            WaitHandle.WaitAny(handles, TimeSpan.FromSeconds(3));
        }
    }

    private void Reconcile(CancellationToken stoppingToken)
    {
        bool wanted, lightPlayStation;
        string[] skipVendors, excludedDevices;

        lock (_lock)
        {
            wanted = _wanted;
            lightPlayStation = _lightPlayStation;
            skipVendors = _skipVendors;
            excludedDevices = _excludedDevices;
        }

        // What the running OpenRGB was configured with; a change means a restart
        string[] configuration = [.. skipVendors, .. excludedDevices.Select(x => "device:" + x), $"playstation:{lightPlayStation}"];

        if (!wanted)
        {
            StopProcess();
            _message = null;
            return;
        }

        if (_process is { HasExited: false })
        {
            // The vendors or devices to leave alone changed: restart so OpenRGB lets go of (or picks up) them
            if (!configuration.SequenceEqual(_runningWith, StringComparer.OrdinalIgnoreCase))
            {
                Log.Info("[openrgb] The devices to leave alone changed; restarting OpenRGB");
                StopProcess();
            }
            else
            {
                _message = null;
                return;
            }
        }
        else if (_process != null)
        {
            Log.Warn($"[openrgb] OpenRGB exited with code {SafeExitCode(_process)}; restarting in {_restartDelay.TotalSeconds:F0} s");

            _process.Dispose();
            _process = null;
            _notBefore = DateTime.UtcNow + _restartDelay;
            _restartDelay = TimeSpan.FromTicks(Math.Min(_restartDelay.Ticks * 2, s_maxRestartDelay.Ticks));
        }

        if (DateTime.UtcNow < _notBefore)
            return;

        // An OpenRGB the user started themselves: use it and stay out of its way
        if (IsSdkServerListening())
        {
            _message = null;
            return;
        }

        if (!EnsureInstalled(stoppingToken))
            return;

        WriteSettings(skipVendors, excludedDevices, lightPlayStation);

        var exePath = Path.Combine(InstallDirectory, ExeName);

        try
        {
            _message = "Starting OpenRGB...";

            // "--server" alone runs OpenRGB with no window. Its SDK has no authentication, so
            // it is bound to this PC only; OpenRGB's own default is every network interface.
            _process = UnelevatedLauncher.Start(exePath, $"--server --server-host 127.0.0.1 --config \"{ConfigDirectory}\"", InstallDirectory);
            _runningWith = configuration;

            Log.Info($"[openrgb] Started OpenRGB {Version} unelevated (PID {_process.Id})");

            EndWithHelper(_process);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            Log.Error("[openrgb] Could not start OpenRGB as the logged-in user", ex);
            Fail("OpenRGB could not be started as your user account. See the service log.");
        }
    }

    /// <summary>
    /// OpenRGB does not notice when the helper is gone, so a crash would leave it running and
    /// the next helper would take it for one the user started. Lighting works without this,
    /// so a failure is only logged.
    /// </summary>
    private void EndWithHelper(Process process)
    {
        try
        {
            // The one before it held a process that has ended by now
            _job?.Dispose();
            _job = null;
            _job = new KillOnCloseJob();
            _job.Add(process);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            Log.Error("[openrgb] OpenRGB will keep running if the helper crashes", ex);
        }
    }

    private bool EnsureInstalled(CancellationToken stoppingToken)
    {
        var exePath = Path.Combine(InstallDirectory, ExeName);

        if (File.Exists(exePath))
            return true;

        // Only an elevated service may write the install folder; unelevated development runs
        // would put the program where any process could replace it
        var stagingDirectory = InstallDirectory + ".staging";

        try
        {
            // The Full installer ships the archive; otherwise it is downloaded and checked
            var zipPath = BundleStore.Obtain(Bundles.OpenRgb, text => _message = text, stoppingToken);

            if (zipPath == null)
            {
                if (stoppingToken.IsCancellationRequested)
                    return false;

                Fail("OpenRGB could not be downloaded. ChromaBridge will try again.", TimeSpan.FromMinutes(2));
                return false;
            }

            _message = "Unpacking OpenRGB...";

            if (Directory.Exists(stagingDirectory))
                Directory.Delete(stagingDirectory, recursive: true);

            ExtractFlattened(zipPath, stagingDirectory);

            if (!File.Exists(Path.Combine(stagingDirectory, ExeName)))
                throw new InvalidDataException($"The OpenRGB archive does not contain {ExeName}.");

            // Move into place in one step so a half-unpacked folder is never used
            Directory.Move(stagingDirectory, InstallDirectory);

            Log.Info($"[openrgb] Installed OpenRGB {Version} to {InstallDirectory}");

            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Log.Error("[openrgb] Unpacking OpenRGB failed", ex);
            Fail("OpenRGB could not be unpacked. ChromaBridge will try again.", TimeSpan.FromMinutes(2));
            return false;
        }
    }

    /// <summary>
    /// Unpacks the archive, dropping its single top-level folder. Entries that would land
    /// outside the target folder are refused.
    /// </summary>
    private static void ExtractFlattened(string zipPath, string targetDirectory)
    {
        var root = Path.GetFullPath(targetDirectory) + Path.DirectorySeparatorChar;

        Directory.CreateDirectory(root);

        using var archive = ZipFile.OpenRead(zipPath);

        foreach (var entry in archive.Entries)
        {
            var separator = entry.FullName.IndexOf('/');
            var relative = separator >= 0 ? entry.FullName[(separator + 1)..] : entry.FullName;

            if (relative.Length == 0)
                continue;

            var destination = Path.GetFullPath(Path.Combine(root, relative));

            if (!destination.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"The OpenRGB archive has an entry outside its folder: {entry.FullName}");

            if (entry.FullName.EndsWith('/'))
            {
                Directory.CreateDirectory(destination);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            entry.ExtractToFile(destination, overwrite: true);
        }
    }

    /// <summary>
    /// Writes which detectors OpenRGB may run. Detectors for a vendor in
    /// <paramref name="skipVendors"/> are off, because ChromaBridge drives that vendor's
    /// devices through the vendor's own software and two writers on one device fight. The
    /// PlayStation controller detectors are off unless <paramref name="lightPlayStation"/>.
    /// Everything else OpenRGB has written to its settings file is kept.
    /// </summary>
    private static void WriteSettings(string[] skipVendors, string[] excludedDevices, bool lightPlayStation)
    {
        Directory.CreateDirectory(ConfigDirectory);

        var path = Path.Combine(ConfigDirectory, "OpenRGB.json");
        JsonObject settings;

        try
        {
            settings = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? [] : [];
        }
        catch (JsonException)
        {
            settings = [];
        }

        var detectorSettings = settings["Detectors"] as JsonObject ?? [];
        var detectors = detectorSettings["detectors"] as JsonObject ?? [];

        // The names from the pinned release, plus any OpenRGB added to the file by itself
        var names = new HashSet<string>(ReadDetectorNames(), StringComparer.Ordinal);

        foreach (var existing in detectors)
            names.Add(existing.Key);

        var forExcluded = DetectorsForDevices(excludedDevices, names);
        var updated = new JsonObject();
        var skipped = 0;

        foreach (var name in names.Order(StringComparer.Ordinal))
        {
            var skip = s_alwaysOff.Contains(name, StringComparer.OrdinalIgnoreCase)
                || skipVendors.Any(x => name.Contains(x, StringComparison.OrdinalIgnoreCase))
                || forExcluded.Contains(name)
                || (!lightPlayStation && PlayStationControllers.DetectorNames.Contains(name, StringComparer.OrdinalIgnoreCase));

            if (skip)
                skipped++;

            updated[name] = !skip;
        }

        detectorSettings["detectors"] = updated;
        settings["Detectors"] = detectorSettings;

        File.WriteAllText(path, settings.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        Log.Info($"[openrgb] Wrote OpenRGB settings: {names.Count} detectors, {skipped} off for {(skipVendors.Length == 0 ? "no vendors" : string.Join(", ", skipVendors))}; PlayStation controllers {(lightPlayStation ? "on" : "off")}"
            + (forExcluded.Count == 0 ? "" : $"; off for switched-off devices: {string.Join(", ", forExcluded.Order(StringComparer.Ordinal))}"));
    }

    /// <summary>
    /// The detectors behind the devices the user switched off. OpenRGB does not say which
    /// detector found a device, so this goes by name: a detector whose name is the device's
    /// name or a prefix of it (Creative SoundBlaster AE-5 for "Creative SoundBlaster AE-5
    /// Plus"), or, failing that, every detector naming the device's make (an NVIDIA card comes
    /// from "Nvidia NvAPI Illumination"), which leaves that whole brand alone.
    /// </summary>
    private static HashSet<string> DetectorsForDevices(string[] devices, IEnumerable<string> detectorNames)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var detectors = detectorNames.ToArray();

        foreach (var device in devices)
        {
            // Switching off a DualSense Edge must not take a DualSense with it
            if (PlayStationControllers.DetectorFor(device) is { } playStation)
            {
                result.Add(playStation);
                continue;
            }

            var byName = detectors
                .Where(d => d.Length >= 6 && device.StartsWith(d, StringComparison.OrdinalIgnoreCase))
                .ToArray();

            if (byName.Length > 0)
            {
                result.UnionWith(byName);
                continue;
            }

            var make = device.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();

            if (make is { Length: >= 3 })
                result.UnionWith(detectors.Where(d => d.Contains(make, StringComparison.OrdinalIgnoreCase)));
        }

        return result;
    }

    private static IEnumerable<string> ReadDetectorNames()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"ChromaBridge.Service.OpenRgb.Detectors-{Version}.txt");

        // Without the list no detector would be turned off and OpenRGB would fight the native
        // providers for their devices, so a bump of OpenRGB without its list must not run
        if (stream == null)
            throw new InvalidOperationException($"The detector list for OpenRGB {Version} is not embedded: add OpenRgb\\Detectors-{Version}.txt to the Service project.");

        using var reader = new StreamReader(stream);

        while (reader.ReadLine() is { } line)
        {
            if (line.Length > 0)
                yield return line;
        }
    }

    private static bool IsSdkServerListening()
    {
        try
        {
            using var client = new TcpClient();

            return client.ConnectAsync("127.0.0.1", SdkPort).Wait(TimeSpan.FromMilliseconds(400)) && client.Connected;
        }
        catch (Exception ex) when (ex is SocketException or AggregateException)
        {
            return false;
        }
    }

    private void StopProcess()
    {
        var process = _process;

        if (process == null)
            return;

        _process = null;

        try
        {
            if (!process.HasExited)
            {
                // OpenRGB has no window in server mode, so there is nothing to ask politely
                process.Kill();
                process.WaitForExit(5000);

                Log.Info("[openrgb] Stopped OpenRGB");
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            Log.Error("[openrgb] Failed stopping OpenRGB", ex);
        }
        finally
        {
            process.Dispose();
        }
    }

    private void Fail(string message, TimeSpan? retryAfter = null)
    {
        _message = message;
        _notBefore = DateTime.UtcNow + (retryAfter ?? TimeSpan.FromSeconds(30));
    }

    private static int SafeExitCode(Process process)
    {
        try
        {
            return process.ExitCode;
        }
        catch (InvalidOperationException)
        {
            return -1;
        }
    }
}
