namespace Nealytics.Engine.Infrastructure.Storage.Wal.Native;

using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;

internal static class EmbeddedNativeAssetExtractor
{
    private const string EngineAssetFolder = "Nealytics.Engine";
    private const string NativeWalLibraryName = "nealytics_wal";
    private const string NativeWalFileName = "libnealytics_wal.so";
    private static readonly Lock ExtractLock = new();
    private static int _walResolverRegistered;

    public static void RegisterEngineWalResolver()
    {
        if (Interlocked.CompareExchange(ref _walResolverRegistered, 1, 0) == 0)
        {
            NativeLibrary.SetDllImportResolver(typeof(NativeWalMethods).Assembly, ResolveEngineLibrary);
        }
    }

    private static nint ResolveEngineLibrary(
        string libraryName,
        Assembly assembly,
        DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, NativeWalLibraryName, StringComparison.Ordinal))
        {
            return 0;
        }

        if (NativeLibrary.TryLoad(libraryName, assembly, searchPath, out nint directHandle))
        {
            return directHandle;
        }

        string? extracted = TryExtractEmbeddedLibrary(NativeWalFileName, NativeWalFileName);
        if (extracted is not null && NativeLibrary.TryLoad(extracted, out nint extractedHandle))
        {
            return extractedHandle;
        }

        return 0;
    }

    public static string? TryExtractEmbeddedLibrary(
        string resourceName,
        string fileName,
        string? extractBaseDirOverride = null,
        Assembly? resourceAssembly = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceName);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        if (extractBaseDirOverride is null)
        {
            string localPath = Path.Combine(AppContext.BaseDirectory, fileName);
            if (File.Exists(localPath))
            {
                return localPath;
            }
        }

        Assembly assembly = resourceAssembly ?? typeof(EmbeddedNativeAssetExtractor).Assembly;
        using Stream? resource = assembly.GetManifestResourceStream(resourceName);
        if (resource is null)
        {
            return null;
        }

        using MemoryStream buffer = new();
        resource.CopyTo(buffer);
        byte[] bytes = buffer.ToArray();
        string hashPrefix = Convert.ToHexStringLower(SHA256.HashData(bytes))[..16];

        string baseDir = ResolveExtractBaseDirectory(extractBaseDirOverride);
        string targetDirectory = Path.Combine(baseDir, EngineAssetFolder, hashPrefix);
        string targetFile = Path.Combine(targetDirectory, fileName);

        lock (ExtractLock)
        {
            if (!File.Exists(targetFile))
            {
                Directory.CreateDirectory(targetDirectory);
                string tempFile = Path.Combine(targetDirectory, $".{fileName}.{Guid.NewGuid():N}.tmp");
                try
                {
                    File.WriteAllBytes(tempFile, bytes);
                    if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                    {
                        File.SetUnixFileMode(
                            tempFile,
                            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                    }
                    File.Move(tempFile, targetFile, overwrite: true);
                }
                catch
                {
                    if (File.Exists(tempFile))
                    {
                        File.Delete(tempFile);
                    }
                    throw;
                }
            }
        }

        return targetFile;
    }

    private static string ResolveExtractBaseDirectory(string? extractBaseDirOverride)
    {
        if (!string.IsNullOrWhiteSpace(extractBaseDirOverride))
        {
            return extractBaseDirOverride;
        }

        string? envDir = Environment.GetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR");
        if (!string.IsNullOrWhiteSpace(envDir))
        {
            return envDir;
        }

        return Path.Combine(Path.GetTempPath(), ".net");
    }
}
