// Licensed under the MIT license. See LICENSE.txt in the project root.

namespace ChromaBridge.Providers;

/// <summary>
/// A vendor's lighting system: ASUS Aura, Corsair iCUE and so on. One provider runs per
/// host process.
/// </summary>
public interface ILightingProvider : IDisposable
{
    /// <summary>One of <see cref="KnownProviders"/>.</summary>

    /// <summary>
    /// Gives the provider its settings before <see cref="Connect"/>. Most providers need none.
    /// </summary>
    void Configure(ProviderSettings settings)
    {
    }

    /// <summary>
    /// Waits until the vendor software reports devices, takes lighting control, and returns
    /// the devices. Blocks, retrying, until there is at least one device or the token is
    /// cancelled.
    /// </summary>
    /// <param name="report">Called with a plain-words progress message for the UI.</param>
    IReadOnlyList<ILightingDevice> Connect(Action<string> report, CancellationToken cancellationToken);

    /// <summary>
    /// Whether leaving without <see cref="Disconnect"/> would keep the vendor software from
    /// getting its lighting back. Can turn true while <see cref="Connect"/> is still running.
    /// </summary>
    bool HoldsControl => false;

    /// <summary>Hands lighting control back to the vendor software.</summary>
    void Disconnect();
}

/// <summary>
/// One device a provider can light.
/// </summary>
public interface ILightingDevice
{
    string Name { get; }

    int LightCount { get; }

    /// <summary>
    /// Writes one color per light and sends them to the hardware. Throws when the write
    /// fails; throws <see cref="DeviceLostException"/> when the device is known to be gone,
    /// so the host reconnects at once instead of counting failures.
    /// </summary>
    void Apply(ReadOnlySpan<Rgb> colors);
}

/// <summary>
/// The device is gone for a known reason: the connection closed, or the vendor software
/// re-enumerated its devices. The host reconnects at once and logs it as information, not
/// as a failure.
/// </summary>
public sealed class DeviceLostException(string message) : Exception(message);
