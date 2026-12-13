using System.Diagnostics;
using System.Text.Json;
using Nealytics.Engine.Features.ValidateConfiguration;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Serialization;

namespace Nealytics.Engine.Tests.Unit;

public sealed class ConfigurationValidationTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "nealytics-validate-config-" + Guid.NewGuid().ToString("N"));

    public ConfigurationValidationTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, true);
        }
    }

    [Fact]
    public void NonValidationArgumentsBypassRunnerWithZeroOutput()
    {
        StringWriter stdout = new();
        StringWriter stderr = new();

        Assert.False(ConfigurationValidationRunner.TryRun([], _directory, null, stdout, stderr, out int code1));
        Assert.Equal(0, code1);
        Assert.False(ConfigurationValidationRunner.TryRun(
            ["--urls=http://127.0.0.1:0"], _directory, null, stdout, stderr, out int code2));
        Assert.Equal(0, code2);
        Assert.Equal("", stdout.ToString());
        Assert.Equal("", stderr.ToString());
    }

    [Fact]
    public void PublicEntryPointResolvesAppContextAndAcceptsValidCliAndEnvConfiguration()
    {
        string walDir = Path.Combine(_directory, "never-created-wal");
        StringWriter stdout = new();
        StringWriter stderr = new();

        string schema = WriteSchema("valid.json", new
        {
            TelemetryEngine = new
            {
                JwtSymmetricKey = "this-is-a-test-jwt-key-at-least-32-bytes-long!!",
                WriteAheadLogDirectory = walDir,
                EnableCsvImport = true,
                EnableNdjsonImport = true,
                EnableImportJobs = true,
                ImportMaxLineBytes = 512,
                ImportMaxRecords = 5,
                MaxRequestBodyBytes = 4096,
                IngestionKeys = new[]
                {
                    new { Key = "k1", Scope = "server", ProjectId = "p1", EventTypes = "action" }
                },
                ProjectSchemas = new[]
                {
                    new { ProjectId = "p1" },
                    new { ProjectId = "p2" }
                },
                Kafka = new
                {
                    Enabled = true,
                    BootstrapServers = "localhost:9092",
                    Topic = "events",
                    GroupId = "g1",
                    ProjectKey = "k1",
                    SecurityProtocol = "plaintext",
                    PoisonSkipPartition = 0,
                    PoisonSkipOffset = 12
                }
            }
        });

        Dictionary<string, string?> env = new()
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Production"
        };

        bool handled = ConfigurationValidationRunner.TryRun(
            ["--validate-config", "--TelemetryEngine:SchemaFile=" + Path.GetFileName(schema), "--TelemetryEngine:MaxQueryLimit=100"],
            _directory, env, stdout, stderr, out int exitCode);

        Assert.True(handled);
        Assert.Equal(0, exitCode);
        Assert.Equal("", stderr.ToString());
        Assert.False(Directory.Exists(walDir));

        ConfigurationValidationResponse? parsed = JsonSerializer.Deserialize(
            stdout.ToString().Trim(), TelemetryAotContext.Default.ConfigurationValidationResponse);
        Assert.NotNull(parsed);
        Assert.True(parsed.Valid);
        Assert.Equal(2, parsed.Projects);
        Assert.True(parsed.KafkaEnabled);
        Assert.True(parsed.ImportJobsEnabled);
        Assert.Null(parsed.Error);

        // Also cover rooted SchemaFile, appsettings-only without SchemaFile or extra args, and public TryRun overload.
        File.WriteAllText(Path.Combine(_directory, "appsettings.json"), File.ReadAllText(schema));
        StringWriter stdoutAppSettings = new();
        StringWriter stderrAppSettings = new();
        Assert.True(ConfigurationValidationRunner.TryRun(
            ["--validate-config"], _directory, new Dictionary<string, string?>(), stdoutAppSettings, stderrAppSettings, out int codeAppSettings));
        Assert.Equal(0, codeAppSettings);

        StringWriter stdout2 = new();
        StringWriter stderr2 = new();
        Assert.True(ConfigurationValidationRunner.TryRun(
            ["--validate-config", "--TelemetryEngine:SchemaFile=" + schema],
            _directory, null, stdout2, stderr2, out int codeRooted));
        Assert.Equal(0, codeRooted);

        // Null TelemetryEngine section without SchemaFile exercises ?? new TelemetryEngineOptions(),
        // and non-null Kafka with Enabled = false exercises false branch on Kafka?.Enabled == true.
        string emptyDir = Path.Combine(_directory, "empty-subdir");
        Directory.CreateDirectory(emptyDir);
        StringWriter stdout3 = new();
        StringWriter stderr3 = new();
        Assert.True(ConfigurationValidationRunner.TryRun(
            ["--validate-config"], emptyDir, new Dictionary<string, string?>(), stdout3, stderr3, out int emptyExit));
        Assert.Equal(1, emptyExit);
        Assert.Equal("", stdout3.ToString());

        string disabledKafkaSchema = WriteSchema("disabled-kafka.json", new
        {
            TelemetryEngine = new
            {
                JwtSymmetricKey = "this-is-a-test-jwt-key-at-least-32-bytes-long!!",
                WriteAheadLogDirectory = walDir,
                Kafka = new { Enabled = false }
            }
        });
        StringWriter stdout4 = new();
        StringWriter stderr4 = new();
        Assert.True(ConfigurationValidationRunner.TryRun(
            ["--validate-config", "--TelemetryEngine:SchemaFile=" + disabledKafkaSchema],
            emptyDir, new Dictionary<string, string?>(), stdout4, stderr4, out int disabledKafkaExit));
        Assert.Equal(0, disabledKafkaExit);

        string minimalSchema = WriteSchema("minimal.json", new
        {
            TelemetryEngine = new
            {
                JwtSymmetricKey = "this-is-a-test-jwt-key-at-least-32-bytes-long!!",
                WriteAheadLogDirectory = walDir
            }
        });
        Assert.True(ConfigurationValidationRunner.TryRun(
            ["--validate-config", "--TelemetryEngine:SchemaFile=" + minimalSchema],
            emptyDir, new Dictionary<string, string?>(), new StringWriter(), new StringWriter(), out int minimalExit));
        Assert.Equal(0, minimalExit);
    }

    [Theory]
    [MemberData(nameof(InvalidConfigurations))]
    public void InvalidConfigurationsFailClosedWithStructuredErrorOnStderr(string json, string expectedFragment)
    {
        string schema = WriteSchema("bad.json", json);
        StringWriter stdout = new();
        StringWriter stderr = new();

        bool handled = ConfigurationValidationRunner.TryRun(
            ["--validate-config", "--TelemetryEngine:SchemaFile=" + schema],
            _directory, new Dictionary<string, string?>(), stdout, stderr, out int exitCode);

        Assert.True(handled);
        Assert.Equal(1, exitCode);
        Assert.Equal("", stdout.ToString());

        ConfigurationValidationResponse? parsed = JsonSerializer.Deserialize(
            stderr.ToString().Trim(), TelemetryAotContext.Default.ConfigurationValidationResponse);
        Assert.NotNull(parsed);
        Assert.False(parsed.Valid);
        Assert.Equal(0, parsed.Projects);
        Assert.False(parsed.KafkaEnabled);
        Assert.False(parsed.ImportJobsEnabled);
        Assert.NotNull(parsed.Error);
        Assert.Contains(expectedFragment, parsed.Error, StringComparison.Ordinal);
    }

    public static IEnumerable<object[]> InvalidConfigurations()
    {
        const string key = "this-is-a-test-jwt-key-at-least-32-bytes-long!!";
        yield return ["{bad json", "Configuration JSON is malformed."];
        yield return [JsonSerializer.Serialize(new { TelemetryEngine = new { JwtSymmetricKey = "short" } }), "at least 32 bytes"];
        yield return [JsonSerializer.Serialize(new { TelemetryEngine = new { JwtSymmetricKey = key, RateLimitPermitCount = 0 } }), "Rate limit settings"];
        yield return [JsonSerializer.Serialize(new { TelemetryEngine = new { JwtSymmetricKey = key, RateLimitWindowSeconds = 0 } }), "Rate limit settings"];
        yield return [JsonSerializer.Serialize(new { TelemetryEngine = new { JwtSymmetricKey = key, RateLimitQueueSize = -1 } }), "Rate limit settings"];
        yield return [JsonSerializer.Serialize(new { TelemetryEngine = new { JwtSymmetricKey = key, WriteAheadLogDirectory = " " } }), "WriteAheadLogDirectory"];
        yield return [JsonSerializer.Serialize(new { TelemetryEngine = new { JwtSymmetricKey = key, WalIoBackend = "bogus" } }), "WalIoBackend"];
        yield return [JsonSerializer.Serialize(new { TelemetryEngine = new { JwtSymmetricKey = key, ClickHouseConnectionString = "InvalidConnectionString" } }), "Format of the initialization string"];
        yield return [JsonSerializer.Serialize(new { TelemetryEngine = new { JwtSymmetricKey = key, EnableImportJobs = true } }), "Import jobs require"];
        yield return [JsonSerializer.Serialize(new
        {
            TelemetryEngine = new
            {
                JwtSymmetricKey = key,
                EnableAnalyticsRollupPlanning = true,
                AnalyticsRollupSourceIsAppendOnly = true,
                Kafka = new
                {
                    Enabled = true,
                    BootstrapServers = "localhost:9092",
                    Topic = "t",
                    GroupId = "g",
                    ProjectKey = "k",
                    SecurityProtocol = "plaintext"
                }
            }
        }), "append-only analytics rollup"];
        yield return [JsonSerializer.Serialize(new
        {
            TelemetryEngine = new
            {
                JwtSymmetricKey = key,
                EnableAnalyticsRollupPlanning = false,
                AnalyticsRollupSourceIsAppendOnly = true,
                IngestionKeys = new[] { new { Key = "k", Scope = "server", ProjectId = "p" } },
                Kafka = new
                {
                    Enabled = true,
                    BootstrapServers = "localhost:9092",
                    Topic = "t",
                    GroupId = "g",
                    ProjectKey = "k",
                    SecurityProtocol = "plaintext",
                    PoisonSkipPartition = 1
                }
            }
        }), "PoisonSkipPartition"];
    }

    [Fact]
    public void MissingSchemaFileAndInvalidCliOverrideAreReportedCleanly()
    {
        StringWriter stdout = new();
        StringWriter stderr = new();

        bool handled = ConfigurationValidationRunner.TryRun(
            ["--validate-config", "--TelemetryEngine:SchemaFile=does-not-exist.json"],
            _directory, new Dictionary<string, string?>(), stdout, stderr, out int exitCode);

        Assert.True(handled);
        Assert.Equal(1, exitCode);
        Assert.Contains("does not exist", stderr.ToString(), StringComparison.Ordinal);

        // Also cover public TryRun overload using real AppContext + stdout/stderr writers directly.
        Assert.False(ConfigurationValidationRunner.TryRun([], new StringWriter(), new StringWriter(), out int nonValidationCode));
        Assert.Equal(0, nonValidationCode);
    }

    [Fact]
    public void SubprocessEngineBinaryValidatesValidAndInvalidConfigsWithoutBindingPorts()
    {
        string localRuntimeConfig = Path.Combine(AppContext.BaseDirectory, "Nealytics.Engine.runtimeconfig.json");
        string runtimeConfig;
        if (File.Exists(localRuntimeConfig))
        {
            runtimeConfig = localRuntimeConfig;
        }
        else
        {
            string engineRoot = Path.Combine(RepositoryFiles.Root().FullName, "src", "Nealytics.Engine", "bin");
            runtimeConfig = Directory.GetFiles(engineRoot, "Nealytics.Engine.runtimeconfig.json", SearchOption.AllDirectories)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .First();
        }
        string dllPath = runtimeConfig.Replace(".runtimeconfig.json", ".dll", StringComparison.Ordinal);
        string walDir = Path.Combine(_directory, "subproc-wal");
        string validSchema = WriteSchema("subproc-valid.json", new
        {
            TelemetryEngine = new
            {
                JwtSymmetricKey = "this-is-a-test-jwt-key-at-least-32-bytes-long!!",
                WriteAheadLogDirectory = walDir
            }
        });

        ProcessStartInfo okStart = new("dotnet", [dllPath, "--validate-config", "--TelemetryEngine:SchemaFile=" + validSchema])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        StripEngineEnvironment(okStart);
        using (Process okProcess = Process.Start(okStart)!)
        {
            string okOut = okProcess.StandardOutput.ReadToEnd();
            string okErr = okProcess.StandardError.ReadToEnd();
            okProcess.WaitForExit(15_000);
            Assert.Equal(0, okProcess.ExitCode);
            Assert.Equal("", okErr);
            Assert.Contains("\"valid\":true", okOut, StringComparison.Ordinal);
            Assert.False(Directory.Exists(walDir));
        }

        string invalidSchema = WriteSchema("subproc-invalid.json", new { TelemetryEngine = new { JwtSymmetricKey = "too-short" } });
        ProcessStartInfo badStart = new("dotnet", [dllPath, "--validate-config", "--TelemetryEngine:SchemaFile=" + invalidSchema])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        StripEngineEnvironment(badStart);
        using Process badProcess = Process.Start(badStart)!;
        string badOut = badProcess.StandardOutput.ReadToEnd();
        string badErr = badProcess.StandardError.ReadToEnd();
        badProcess.WaitForExit(15_000);
        Assert.Equal(1, badProcess.ExitCode);
        Assert.Equal("", badOut);
        Assert.Contains("\"valid\":false", badErr, StringComparison.Ordinal);
    }

    private static void StripEngineEnvironment(ProcessStartInfo start)
    {
        foreach (string key in start.Environment.Keys
            .Where(name => name.StartsWith("TelemetryEngine", StringComparison.OrdinalIgnoreCase))
            .ToArray())
        {
            start.Environment.Remove(key);
        }
    }

    private string WriteSchema(string name, object payload) =>
        WriteSchema(name, JsonSerializer.Serialize(payload));

    private string WriteSchema(string name, string rawJson)
    {
        string path = Path.Combine(_directory, name);
        File.WriteAllText(path, rawJson);
        return path;
    }
}
