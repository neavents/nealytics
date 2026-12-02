namespace Nealytics.Engine.Features.ConfigDiffAndFixtures;

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using Nealytics.Engine.Features.OpenApiAndSdk;
using Nealytics.Engine.Features.ValidateConfiguration;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Serialization;

public static class ConfigDiffAndFixturesCliRunner
{
    public static bool TryRun(string[] args, TextWriter standardOutput, TextWriter standardError, out int exitCode) =>
        TryRun(args, AppContext.BaseDirectory, null, standardOutput, standardError, out exitCode);

    internal static bool TryRun(
        string[] args,
        string basePath,
        IReadOnlyDictionary<string, string?>? environmentOverrides,
        TextWriter standardOutput,
        TextWriter standardError,
        out int exitCode)
    {
        bool diffMode = Array.Exists(args, arg => arg == "--diff-config");
        bool fixtureMode = Array.Exists(args, arg => arg == "--test-fixtures");
        if (!diffMode && !fixtureMode)
        {
            exitCode = 0;
            return false;
        }
        if (diffMode && fixtureMode)
        {
            WriteError(standardError, "Specify only one of --diff-config or --test-fixtures.");
            exitCode = 2;
            return true;
        }

        if (diffMode)
        {
            exitCode = RunDiff(args, standardOutput, standardError);
            return true;
        }

        exitCode = RunFixtures(args, basePath, environmentOverrides, standardOutput, standardError);
        return true;
    }

    private static int RunDiff(string[] args, TextWriter standardOutput, TextWriter standardError)
    {
        try
        {
            string? baseline = null;
            string? candidate = null;
            for (int i = 0; i < args.Length; i++)
            {
                string current = args[i];
                if (current == "--diff-config")
                {
                    continue;
                }
                if (current == "--baseline")
                {
                    baseline = ReadFlagValue(args, ref i, "--baseline");
                    continue;
                }
                if (current == "--candidate")
                {
                    candidate = ReadFlagValue(args, ref i, "--candidate");
                    continue;
                }
                throw new InvalidOperationException($"Unsupported --diff-config argument '{current}'.");
            }
            if (baseline is null || candidate is null)
            {
                throw new InvalidOperationException("Flag --diff-config requires both --baseline <path> and --candidate <path>.");
            }
            ConfigDiffResponse diff = ConfigDiffAnalyzer.AnalyzeFiles(baseline, candidate);
            standardOutput.WriteLine(JsonSerializer.Serialize(diff, TelemetryAotContext.Default.ConfigDiffResponse));
            return diff.RequiresRestart ? 1 : 0;
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or FormatException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            WriteError(standardError, error.Message);
            return 2;
        }
    }

    private static int RunFixtures(
        string[] args,
        string basePath,
        IReadOnlyDictionary<string, string?>? environmentOverrides,
        TextWriter standardOutput,
        TextWriter standardError)
    {
        try
        {
            string? fixturePath = null;
            List<string> remaining = [];
            for (int i = 0; i < args.Length; i++)
            {
                string current = args[i];
                if (current == "--test-fixtures")
                {
                    fixturePath = ReadFlagValue(args, ref i, "--test-fixtures");
                    continue;
                }
                remaining.Add(current);
            }
            TelemetryEngineOptions options = ConfigurationValidationRunner.LoadOptions(
                basePath, environmentOverrides, remaining.ToArray());
            ConfigurationValidationRunner.ValidateOptions(options);
            FixtureSuiteDocument suite = FixtureSuiteRunner.LoadAndValidateFixture(fixturePath ?? string.Empty);
            FixtureRunResponse result = FixtureSuiteRunner
                .RunAsync(options, suite, CancellationToken.None)
                .GetAwaiter()
                .GetResult();
            standardOutput.WriteLine(JsonSerializer.Serialize(result, TelemetryAotContext.Default.FixtureRunResponse));
            return result.AllPassed ? 0 : 1;
        }
        catch (Exception error)
        {
            WriteError(standardError, error.Message);
            return 2;
        }
    }

    private static string ReadFlagValue(string[] args, ref int index, string flagName)
    {
        if (index + 1 >= args.Length || string.IsNullOrWhiteSpace(args[index + 1]))
        {
            throw new InvalidOperationException($"Flag {flagName} requires a non-empty value.");
        }
        index++;
        return args[index];
    }

    private static void WriteError(TextWriter standardError, string message)
    {
        DeveloperCliErrorResponse err = new() { Success = false, Error = message };
        standardError.WriteLine(JsonSerializer.Serialize(err, TelemetryAotContext.Default.DeveloperCliErrorResponse));
    }
}
