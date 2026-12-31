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
    /// Gives the provider its settings before <see cref="Connect"/>, and again, from another
    /// thread, when they change. Most providers need none.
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

    /// <summary>
    /// Whether the last <see cref="Apply"/> held its colors back to limit how often it writes.
    /// The host then applies them again if no other frame follows.
    /// </summary>
    bool HasHeldColors => false;

    /// <summary>
    /// Called about once a second from another thread. Throws <see cref="DeviceLostException"/>
    /// when the device is known to be gone. <see cref="Apply"/> alone would only find out at
    /// the next frame, which a game that sets one color may not send for a long time.
    /// </summary>
    void CheckConnection()
    {
    }

    /// <summary>
    /// Whether the device does not show the colors last applied and would take them now: a
    /// write failed, or the vendor software came back without them. Read about once a second
    /// from another thread; the host then applies the last frame again.
    /// </summary>
    bool NeedsColors => false;

    /// <summary>
    /// Whether the last write failed. <see cref="Apply"/> may return without writing until it
    /// tries again, which is not a write that worked.
    /// </summary>
    bool WriteFailed => false;

    /// <summary>What a log should say about the device's connection, if anything.</summary>
    string? Diagnostics => null;
}

/// <summary>
/// The device is gone for a known reason: the connection closed, or the vendor software
/// re-enumerated its devices. The host reconnects at once and logs it as information, not
/// as a failure.
/// </summary>
public sealed class DeviceLostException(string message) : Exception(message);
