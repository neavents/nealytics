using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;
using FluentAssertions;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Storage.Wal.Native;

namespace Nealytics.Engine.Tests.Unit;

public sealed class EmbeddedNativeAssetExtractorTests
{
    [Fact]
    public void TryExtractEmbeddedLibrary_ReturnsNull_WhenResourceDoesNotExist()
    {
        string baseDir = Path.Combine(Path.GetTempPath(), "nea-asset-" + Guid.NewGuid().ToString("N"));
        try
        {
            string? resolved = EmbeddedNativeAssetExtractor.TryExtractEmbeddedLibrary(
                "nonexistent-native-library.so",
                "nonexistent-native-library.so",
                extractBaseDirOverride: baseDir,
                resourceAssembly: typeof(HostResourceDetector).Assembly);

            resolved.Should().BeNull();
            Directory.Exists(baseDir).Should().BeFalse();
        }
        finally
        {
            if (Directory.Exists(baseDir))
            {
                Directory.Delete(baseDir, true);
            }
        }
    }

    [Fact]
    public void TryExtractEmbeddedLibrary_ExtractsAtomicallyWithExecutablePermissionsAndReusesCachedFile()
    {
        string baseDir = Path.Combine(Path.GetTempPath(), "nea-asset-" + Guid.NewGuid().ToString("N"));
        try
        {
            string? firstPath = EmbeddedNativeAssetExtractor.TryExtractEmbeddedLibrary(
                "Nealytics.Engine.Infrastructure.Configuration.resource-brackets.yaml",
                "brackets-test.so",
                extractBaseDirOverride: baseDir,
                resourceAssembly: typeof(HostResourceDetector).Assembly);

            firstPath.Should().NotBeNull();
            File.Exists(firstPath!).Should().BeTrue();
            byte[] extractedBytes = File.ReadAllBytes(firstPath!);
            string expectedHash = Convert.ToHexStringLower(SHA256.HashData(extractedBytes))[..16];
            firstPath.Should().Be(Path.Combine(baseDir, "Nealytics.Engine", expectedHash, "brackets-test.so"));

            using Stream expectedStream = typeof(HostResourceDetector).Assembly
                .GetManifestResourceStream("Nealytics.Engine.Infrastructure.Configuration.resource-brackets.yaml")!;
            using MemoryStream expectedMs = new();
            expectedStream.CopyTo(expectedMs);
            extractedBytes.Should().Equal(expectedMs.ToArray());

            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                UnixFileMode mode = File.GetUnixFileMode(firstPath!);
                mode.Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            DateTime firstWriteTimeUtc = File.GetLastWriteTimeUtc(firstPath!);
            string? secondPath = EmbeddedNativeAssetExtractor.TryExtractEmbeddedLibrary(
                "Nealytics.Engine.Infrastructure.Configuration.resource-brackets.yaml",
                "brackets-test.so",
                extractBaseDirOverride: baseDir,
                resourceAssembly: typeof(HostResourceDetector).Assembly);

            secondPath.Should().Be(firstPath);
            File.GetLastWriteTimeUtc(secondPath!).Should().Be(firstWriteTimeUtc);
        }
        finally
        {
            if (Directory.Exists(baseDir))
            {
                Directory.Delete(baseDir, true);
            }
        }
    }

    [Fact]
    public async Task TryExtractEmbeddedLibrary_SupportsConcurrentExtractionSafely()
    {
        string baseDir = Path.Combine(Path.GetTempPath(), "nea-asset-conc-" + Guid.NewGuid().ToString("N"));
        try
        {
            Task<string?>[] tasks = new Task<string?>[16];
            for (int i = 0; i < tasks.Length; i++)
            {
                tasks[i] = Task.Run(() => EmbeddedNativeAssetExtractor.TryExtractEmbeddedLibrary(
                    "Nealytics.Engine.Infrastructure.Configuration.resource-brackets.yaml",
                    "concurrent-test.so",
                    extractBaseDirOverride: baseDir,
                    resourceAssembly: typeof(HostResourceDetector).Assembly));
            }

            string?[] paths = await Task.WhenAll(tasks);
            paths.Should().AllSatisfy(p => p.Should().Be(paths[0]));
            Directory.GetFiles(Path.GetDirectoryName(paths[0]!)!, "*.tmp").Should().BeEmpty();
        }
        finally
        {
            if (Directory.Exists(baseDir))
            {
                Directory.Delete(baseDir, true);
            }
        }
    }

    [Fact]
    public void RegisterEngineWalResolver_IsIdempotent()
    {
        Action act = () =>
        {
            EmbeddedNativeAssetExtractor.RegisterEngineWalResolver();
            EmbeddedNativeAssetExtractor.RegisterEngineWalResolver();
        };

        act.Should().NotThrow();
    }

    [Theory]
    [InlineData(null, "valid.so")]
    [InlineData("", "valid.so")]
    [InlineData("   ", "valid.so")]
    [InlineData("valid.res", null)]
    [InlineData("valid.res", "")]
    [InlineData("valid.res", "   ")]
    public void TryExtractEmbeddedLibrary_ThrowsArgumentException_OnInvalidArguments(
        string? resourceName,
        string? fileName)
    {
        Action act = () => EmbeddedNativeAssetExtractor.TryExtractEmbeddedLibrary(
            resourceName!,
            fileName!,
            extractBaseDirOverride: Path.GetTempPath(),
            resourceAssembly: typeof(HostResourceDetector).Assembly);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void TryExtractEmbeddedLibrary_ReturnsLocalBaseDirectoryFile_WhenOverrideIsNullAndFileExists()
    {
        string uniqueFileName = "nea-local-" + Guid.NewGuid().ToString("N") + ".so";
        string localPath = Path.Combine(AppContext.BaseDirectory, uniqueFileName);
        File.WriteAllText(localPath, "local");
        try
        {
            string? resolved = EmbeddedNativeAssetExtractor.TryExtractEmbeddedLibrary(
                "nonexistent-resource.so",
                uniqueFileName,
                extractBaseDirOverride: null,
                resourceAssembly: typeof(HostResourceDetector).Assembly);

            resolved.Should().Be(localPath);
        }
        finally
        {
            if (File.Exists(localPath))
            {
                File.Delete(localPath);
            }
        }
    }

    [Fact]
    public void TryExtractEmbeddedLibrary_ResolvesBundleEnvAndDefaultTempDirectory()
    {
        string envBaseDir = Path.Combine(Path.GetTempPath(), "nea-env-" + Guid.NewGuid().ToString("N"));
        string uniqueEnvFile = "env-" + Guid.NewGuid().ToString("N") + ".so";
        string uniqueDefaultFile = "def-" + Guid.NewGuid().ToString("N") + ".so";
        string? previousEnv = Environment.GetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR");
        string? extractedEnv = null;
        string? extractedDefault = null;

        try
        {
            Environment.SetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR", envBaseDir);
            extractedEnv = EmbeddedNativeAssetExtractor.TryExtractEmbeddedLibrary(
                "Nealytics.Engine.Infrastructure.Configuration.resource-brackets.yaml",
                uniqueEnvFile,
                extractBaseDirOverride: null,
                resourceAssembly: typeof(HostResourceDetector).Assembly);

            extractedEnv.Should().NotBeNull();
            extractedEnv!.Should().StartWith(Path.Combine(envBaseDir, "Nealytics.Engine") + Path.DirectorySeparatorChar);
            File.Exists(extractedEnv).Should().BeTrue();

            Environment.SetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR", null);
            extractedDefault = EmbeddedNativeAssetExtractor.TryExtractEmbeddedLibrary(
                "Nealytics.Engine.Infrastructure.Configuration.resource-brackets.yaml",
                uniqueDefaultFile,
                extractBaseDirOverride: null,
                resourceAssembly: typeof(HostResourceDetector).Assembly);

            extractedDefault.Should().NotBeNull();
            string expectedDefaultPrefix = Path.Combine(Path.GetTempPath(), ".net", "Nealytics.Engine");
            extractedDefault!.Should().StartWith(expectedDefaultPrefix + Path.DirectorySeparatorChar);
            File.Exists(extractedDefault).Should().BeTrue();
        }
        finally
        {
            Environment.SetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR", previousEnv);
            if (Directory.Exists(envBaseDir))
            {
                Directory.Delete(envBaseDir, true);
            }
            if (extractedDefault is not null && File.Exists(extractedDefault))
            {
                File.Delete(extractedDefault);
            }
        }
    }

    [Fact]
    public void TryExtractEmbeddedLibrary_CleansUpTemporaryFile_WhenDestinationMoveFails()
    {
        string baseDir = Path.Combine(Path.GetTempPath(), "nea-fail-" + Guid.NewGuid().ToString("N"));
        try
        {
            using Stream expectedStream = typeof(HostResourceDetector).Assembly
                .GetManifestResourceStream("Nealytics.Engine.Infrastructure.Configuration.resource-brackets.yaml")!;
            using MemoryStream ms = new();
            expectedStream.CopyTo(ms);
            string expectedHash = Convert.ToHexStringLower(SHA256.HashData(ms.ToArray()))[..16];

            string targetDirectory = Path.Combine(baseDir, "Nealytics.Engine", expectedHash);
            string blockingDirPath = Path.Combine(targetDirectory, "blocked.so");
            Directory.CreateDirectory(blockingDirPath);
            File.WriteAllText(Path.Combine(blockingDirPath, "keep"), "x");

            Action act = () => EmbeddedNativeAssetExtractor.TryExtractEmbeddedLibrary(
                "Nealytics.Engine.Infrastructure.Configuration.resource-brackets.yaml",
                "blocked.so",
                extractBaseDirOverride: baseDir,
                resourceAssembly: typeof(HostResourceDetector).Assembly);

            act.Should().Throw<IOException>();
            Directory.GetFiles(targetDirectory, "*.tmp").Should().BeEmpty();
        }
        finally
        {
            if (Directory.Exists(baseDir))
            {
                Directory.Delete(baseDir, true);
            }
        }
    }
}
