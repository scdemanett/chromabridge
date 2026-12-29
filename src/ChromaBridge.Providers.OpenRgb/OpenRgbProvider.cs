// Licensed under the MIT license. See LICENSE.txt in the project root.

using System.Diagnostics;
using System.Net.Sockets;

namespace ChromaBridge.Providers.OpenRgb;

/// <summary>
/// Drives every device OpenRGB supports through OpenRGB's SDK server on this PC. The
/// service downloads and runs OpenRGB for the user (see OpenRgbManager); an OpenRGB the user
/// runs themselves with its SDK server on works too.
///
/// OpenRGB talks to hardware directly, so it cannot share a device with the vendor's own
/// software. Controllers from vendors that ChromaBridge already drives natively are skipped
/// here (see <see cref="ProviderSettings.SkipVendors"/>); the user should also turn those
/// devices off inside OpenRGB.
/// </summary>
public sealed class OpenRgbProvider : ILightingProvider
{
    private const string Host = "127.0.0.1";

    private static readonly TimeSpan s_retryDelay = TimeSpan.FromSeconds(5);

    private OpenRgbClient? _client;
    private IReadOnlyList<string> _skipVendors = [];
    private bool _lightPlayStation;
    private bool _loggedPlayStationSkip;

    public void Configure(ProviderSettings settings)
    {
        _skipVendors = [.. settings.SkipVendors];
        _lightPlayStation = settings.LightPlayStationControllers;
    }

    public IReadOnlyList<ILightingDevice> Connect(Action<string> report, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                _client ??= OpenRgbClient.Connect(Host, OpenRgbClient.DefaultPort, BridgePaths.ProductName);

                if (attempt == 1 || attempt % 12 == 0)
                    Log.Info($"Connected to OpenRGB (SDK protocol {_client.ProtocolVersion})");

                var devices = FindDevices(_client);

                if (devices.Count > 0)
                {
                    _client.StartListening();
                    return devices;
                }

                report("OpenRGB is running but has no devices to drive yet.");
            }
            catch (Exception ex) when (ex is SocketException or IOException)
            {
                if (attempt == 1 || attempt % 12 == 0)
                    Log.Info($"Attempt {attempt}: OpenRGB is not reachable ({ex.Message})");

                _client?.Dispose();
                _client = null;

                report("Waiting for OpenRGB to start...");
            }

            if (cancellationToken.WaitHandle.WaitOne(s_retryDelay))
                cancellationToken.ThrowIfCancellationRequested();
        }
    }

    public void Disconnect()
    {
        _client?.Dispose();
        _client = null;
    }

    public void Dispose() => Disconnect();

    private List<ILightingDevice> FindDevices(OpenRgbClient client)
    {
        var devices = new List<ILightingDevice>();
        var controllers = client.GetControllers();

        foreach (var group in controllers.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
        {
            var number = 1;

            foreach (var controller in group)
            {
                // Names identify devices in the settings, so identical ones get a number
                var name = group.Count() == 1 ? controller.Name : $"{controller.Name} {number++}";

                if (controller.LedCount == 0)
                {
                    Log.Info($"Skipped \"{name}\": it has no LEDs");
                    continue;
                }

                if (_skipVendors.Any(x => controller.Vendor.Contains(x, StringComparison.OrdinalIgnoreCase) || controller.Name.Contains(x, StringComparison.OrdinalIgnoreCase)))
                {
                    Log.Info($"Skipped \"{name}\" ({controller.Vendor}): ChromaBridge drives this vendor through its own provider");
                    continue;
                }

                var isPlayStation = PlayStationControllers.Matches(controller.Type, controller.Vendor);

                // Normally its detector is off and it is not listed, but an OpenRGB the user
                // runs themselves has its own settings
                if (isPlayStation && !_lightPlayStation)
                {
                    // Connect retries every few seconds while nothing else is listed
                    if (!_loggedPlayStationSkip)
                        Log.Info($"Skipped \"{name}\": lighting PlayStation controllers is off");

                    _loggedPlayStationSkip = true;
                    continue;
                }

                // A DualSense lists its lightbar, then five player lights, which are only on or
                // off. OpenRGB sets all six in every write and the controller does not report
                // which player it is, so a game's indicator cannot be kept. They go on and off
                // with the lightbar instead.
                var driven = isPlayStation ? 1 : controller.LedCount;

                client.SetCustomMode(controller.Index);

                Log.Info($"Device \"{name}\": vendor \"{controller.Vendor}\", {driven} light(s)");

                devices.Add(new OpenRgbDevice(client, controller.Index, name, driven, controller.LedCount));
            }
        }

        return devices;
    }
}

/// <param name="lightCount">How many lights follow Chroma, from the first.</param>
/// <param name="ledCount">How many OpenRGB lists. It is sent all of them; the rest repeat the last color.</param>
internal sealed class OpenRgbDevice(OpenRgbClient client, int index, string name, int lightCount, int ledCount) : ILightingDevice
{
    /// <summary>
    /// The shortest gap between two writes. OpenRGB writes to hardware over slow buses
    /// (SMBus memory, USB, the sound card's own path) and spends around 10 ms of CPU per
    /// write on some controllers, so at Chroma's 28 frames/s it is sent every other frame.
    /// Spectrum and static effects change far slower than that; the dropped frame is the
    /// next one's small step.
    /// </summary>
    public static readonly TimeSpan MinWriteInterval = TimeSpan.FromMilliseconds(45);

    /// <summary>
    /// The shortest gap between two writes while the color only creeps. A slow effect such as
    /// a spectrum cycle changes every frame by a step too small to see, and each one cost a
    /// full hardware write. Bigger changes still go out after <see cref="MinWriteInterval"/>.
    /// </summary>
    public static readonly TimeSpan SmallStepInterval = TimeSpan.FromMilliseconds(150);

    /// <summary>A change below this, in every channel of every light, is a small step (of 255).</summary>
    private const int SmallStep = 8;

    private readonly Rgb[] _last = new Rgb[lightCount];
    private readonly Rgb[] _leds = new Rgb[ledCount];
    private bool _written;
    private long _lastWrite;

    public string Name { get; } = name;

    public int LightCount { get; } = lightCount;

    public bool HasHeldColors { get; private set; }

    public void CheckConnection()
    {
        // The host reconnects, which lists the controllers again
        if (client.Closed)
            throw new DeviceLostException("The connection to OpenRGB was lost.");

        if (client.DeviceListChanged)
            throw new DeviceLostException("OpenRGB's device list changed.");
    }

    public void Apply(ReadOnlySpan<Rgb> colors)
    {
        CheckConnection();

        HasHeldColors = false;

        if (_written && colors.SequenceEqual(_last))
            return;

        var now = Stopwatch.GetTimestamp();

        // A later frame normally writes the color a fade ends on. If the frames stop first (a
        // game set one color, or the PC was locked), the host applies the held color again.
        if (_written && Stopwatch.GetElapsedTime(_lastWrite, now) < (IsSmallStep(colors) ? SmallStepInterval : MinWriteInterval))
        {
            HasHeldColors = true;
            return;
        }

        colors.CopyTo(_leds);
        _leds.AsSpan(colors.Length).Fill(colors[^1]);
        client.UpdateLeds(index, _leds);

        colors.CopyTo(_last);
        _written = true;
        _lastWrite = now;
    }

    /// <summary>Whether every light is within <see cref="SmallStep"/> of the color last written.</summary>
    private bool IsSmallStep(ReadOnlySpan<Rgb> colors)
    {
        for (var i = 0; i < colors.Length; i++)
        {
            // Off is never a small step: a light left faintly on is visible
            if (colors[i].ToColorRef() == 0 && _last[i].ToColorRef() != 0)
                return false;

            if (Math.Abs(colors[i].R - _last[i].R) >= SmallStep
                || Math.Abs(colors[i].G - _last[i].G) >= SmallStep
                || Math.Abs(colors[i].B - _last[i].B) >= SmallStep)
                return false;
        }

        return true;
    }
}
