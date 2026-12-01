namespace Nealytics.Engine.Features.OpenApiAndSdk;

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using Nealytics.Engine.Features.ValidateConfiguration;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Serialization;

public static class OpenApiAndSdkCliRunner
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
        bool exportOpenApi = Array.Exists(args, arg => arg == "--export-openapi");
        bool generateSdk = Array.Exists(args, arg => arg == "--generate-sdk");
        if (!exportOpenApi && !generateSdk)
        {
            exitCode = 0;
            return false;
        }
        if (exportOpenApi && generateSdk)
        {
            WriteError(standardError, "Specify only one of --export-openapi or --generate-sdk.");
            exitCode = 1;
            return true;
        }

        try
        {
            string? lang = null;
            string? projectFlag = null;
            string? outputFlag = null;
            List<string> remainingArgs = [];
            for (int i = 0; i < args.Length; i++)
            {
                string current = args[i];
                if (current is "--export-openapi" or "--generate-sdk")
                {
                    continue;
                }
                if (current == "--lang")
                {
                    lang = ReadFlagValue(args, ref i, "--lang");
                    continue;
                }
                if (current == "--project")
                {
                    projectFlag = ReadFlagValue(args, ref i, "--project");
                    continue;
                }
                if (current == "--output")
                {
                    outputFlag = ReadFlagValue(args, ref i, "--output");
                    continue;
                }
                remainingArgs.Add(current);
            }

            if (generateSdk && !SdkCodeGenerator.IsSupportedLanguage(lang))
            {
                throw new InvalidOperationException("--generate-sdk requires --lang ts, csharp, or browser-js.");
            }
            if (exportOpenApi && lang is not null)
            {
                throw new InvalidOperationException("--lang is valid only with --generate-sdk.");
            }

            TelemetryEngineOptions options = ConfigurationValidationRunner.LoadOptions(
                basePath, environmentOverrides, remainingArgs.ToArray());
            ConfigurationValidationRunner.ValidateOptions(options);
            ProjectContext baseline = CompileDefaultProject(options);
            ProjectCatalog catalog = new(options, baseline);
            ProjectContext selected = ResolveTargetProject(catalog, projectFlag);

            string content = exportOpenApi
                ? JsonSerializer.Serialize(
                    ProjectOpenApiBuilder.Build(selected, options, catalog.Revision),
                    TelemetryAotContext.Default.OpenApiDocumentResponse)
                : SdkCodeGenerator.Generate(selected, lang!);

            if (!string.IsNullOrEmpty(outputFlag))
            {
                WriteFileAtomic(outputFlag, content);
            }
            else
            {
                standardOutput.WriteLine(content);
            }
            exitCode = 0;
            return true;
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or FormatException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            WriteError(standardError, error.Message);
            exitCode = 1;
            return true;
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

    private static ProjectContext CompileDefaultProject(TelemetryEngineOptions options)
    {
        DimensionRegistry dims = new(options);
        MeasureRegistry measures = new(options, dims);
        TenantAttributeRegistry attrs = new(options);
        ComputedDimensionRegistry computed = new(options, dims, measures);
        ReferenceTableRegistry refs = new(options, dims);
        Infrastructure.Query.QueryColumns legacyCols = new(dims, attrs, null, refs);
        Infrastructure.Query.AnalyticsColumns analyticsCols = new(new Infrastructure.Query.QueryColumns(dims, attrs, computed, refs));
        NamedMetricRegistry metrics = new(options, measures, analyticsCols.Value);
        EventSegmentRegistry segments = new(options, analyticsCols.Value, measures);
        ActorCohortRegistry cohorts = new(options, analyticsCols.Value, measures);
        SavedReportRegistry reports = new(options, metrics, segments, cohorts);
        RollupRegistry rollups = new(options, dims, measures, attrs);
        return new ProjectContext(
            null, dims, measures, attrs, computed, legacyCols, analyticsCols, metrics, segments, reports, rollups, cohorts, refs);
    }

    private static ProjectContext ResolveTargetProject(ProjectCatalog catalog, string? requestedProject)
    {
        if (!string.IsNullOrWhiteSpace(requestedProject))
        {
            string trimmed = requestedProject.Trim();
            foreach (ProjectContext declared in catalog.Declared)
            {
                if (string.Equals(declared.ProjectId, trimmed, StringComparison.Ordinal))
                {
                    return declared;
                }
            }
            if (catalog.Declared.Count == 0 && string.Equals(trimmed, "default", StringComparison.Ordinal))
            {
                return catalog.Default;
            }
            throw new InvalidOperationException($"Configured project '{trimmed}' was not found.");
        }
        if (catalog.Declared.Count == 1)
        {
            return catalog.Declared[0];
        }
        if (catalog.Declared.Count > 1)
        {
            throw new InvalidOperationException("Multiple projects are configured; specify --project <id>.");
        }
        return catalog.Default;
    }

    private static void WriteFileAtomic(string path, string content)
    {
        string full = Path.GetFullPath(path);
        string? parent = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }
        string temp = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(temp, full, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    private static void WriteError(TextWriter standardError, string message)
    {
        DeveloperCliErrorResponse err = new() { Success = false, Error = message };
        standardError.WriteLine(JsonSerializer.Serialize(err, TelemetryAotContext.Default.DeveloperCliErrorResponse));
    }
}
