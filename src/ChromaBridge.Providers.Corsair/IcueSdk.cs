// Licensed under the MIT license. See LICENSE.txt in the project root.

using System.IO.Compression;
using System.Runtime.InteropServices;

namespace ChromaBridge.Providers.Corsair;

/// <summary>
/// Gets Corsair's iCUE SDK client library in place and loads it. The
/// library is not part of ChromaBridge: the Full installer ships Corsair's SDK archive, the
/// Lite installer downloads it, and either way the one DLL is unpacked from it into the
/// administrator-only data folder. A development build finds the DLL beside itself instead.
/// </summary>
internal static class IcueSdk
{
    private const string LibraryName = "iCUESDK.x64_2019.dll";
    private const string ArchiveEntry = "iCUESDK/redist/x64/" + LibraryName;

    private static string LibraryDirectory => Path.Combine(BridgePaths.DataDirectory, "icue", Bundles.Icue.Version);

    private static string LibraryPath => Path.Combine(LibraryDirectory, LibraryName);

    /// <summary>True once the library can be loaded, unpacking or downloading it if needed.</summary>
    public static bool Ensure(Action<string> report, CancellationToken cancellationToken)
    {
        if (File.Exists(Path.Combine(BridgePaths.InstallDirectory, LibraryName)) || File.Exists(LibraryPath))
            return true;

        var zipPath = BundleStore.Obtain(Bundles.Icue, report, cancellationToken);

        if (zipPath == null)
            return false;

        var partial = LibraryPath + ".unpacking";

        try
        {
            Directory.CreateDirectory(LibraryDirectory);

            using (var archive = ZipFile.OpenRead(zipPath))
            {
                var entry = archive.GetEntry(ArchiveEntry)
                    ?? throw new InvalidDataException($"The iCUE SDK archive does not contain {ArchiveEntry}.");

                entry.ExtractToFile(partial, overwrite: true);
            }

            File.Move(partial, LibraryPath, overwrite: true);
            Log.Info($"[icue] Unpacked {LibraryName} {Bundles.Icue.Version} to {LibraryDirectory}");

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Log.Error("[icue] Unpacking the iCUE SDK library failed", ex);
            return false;
        }
    }

    /// <summary>
    /// Loads the library from the install folder, or else the unpacked copy. Not through
    /// DllImport, which would keep it loaded for good: see <see cref="CorsairSdk"/>.
    /// </summary>
    public static IntPtr Load()
    {
        foreach (var candidate in new[] { Path.Combine(BridgePaths.InstallDirectory, LibraryName), LibraryPath })
        {
            if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out var handle))
                return handle;
        }

        throw new DllNotFoundException($"{LibraryName} could not be loaded.");
    }
}
