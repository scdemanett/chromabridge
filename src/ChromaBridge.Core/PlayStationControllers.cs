// Licensed under the MIT license. See LICENSE.txt in the project root.

namespace ChromaBridge;

/// <summary>
/// The PlayStation controllers OpenRGB can light, which ChromaBridge leaves alone unless the
/// user turns them on (<see cref="ProviderSettings.LightPlayStationControllers"/>).
///
/// Over Bluetooth, one color write moves a DualSense from its standard input report (0x01) to
/// a Sony-specific one (0x31) until it is power-cycled. Programs that read controllers through
/// Windows' generic HID support, browsers included, then get no buttons or sticks from it. For
/// a DualShock 4, OpenRGB only has to open it. So the detectors themselves are off by default.
/// </summary>
public static class PlayStationControllers
{
    /// <summary>OpenRGB's detectors for them, as named in the pinned release's detector list.</summary>
    public static readonly IReadOnlyList<string> DetectorNames = ["Sony DualSense", "Sony DualSense Edge", "Sony DualShock 4"];

    /// <summary>OpenRGB's DEVICE_TYPE_GAMEPAD.</summary>
    private const int GamepadDeviceType = 10;

    /// <summary>
    /// The detector behind a device name such as "Sony DualSense Edge (BT)", or null when it is
    /// not one of these. The longest name wins: "Sony DualSense" also starts the Edge's.
    /// </summary>
    public static string? DetectorFor(string deviceName) => DetectorNames
        .Where(x => deviceName.StartsWith(x, StringComparison.OrdinalIgnoreCase))
        .MaxBy(x => x.Length);

    /// <summary>Whether a controller listed by OpenRGB is one of these, whichever OpenRGB listed it.</summary>
    public static bool Matches(int deviceType, string vendor) =>
        deviceType == GamepadDeviceType && vendor.Contains("Sony", StringComparison.OrdinalIgnoreCase);
}
