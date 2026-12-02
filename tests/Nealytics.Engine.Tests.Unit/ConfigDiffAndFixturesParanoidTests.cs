using System.Collections.Frozen;
using System.Text.Json;
using Nealytics.Engine.Features.ConfigDiffAndFixtures;
using Nealytics.Engine.Features.GetBreakdown;
using Nealytics.Engine.Features.GetEventTimeSeries;
using Nealytics.Engine.Features.GetFunnel;
using Nealytics.Engine.Features.GetSavedReport;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Query;
using Nealytics.Engine.Infrastructure.Security;
using Nealytics.Engine.Infrastructure.Serialization;

namespace Nealytics.Engine.Tests.Unit;

public sealed class ConfigDiffAndFixturesParanoidTests
{
    private const string JwtSecret = "unit-test-jwt-signing-key-at-least-32-bytes!!";

    private static TelemetryEngineOptions ValidOptions(string walDir) => new()
    {
        WriteAheadLogDirectory = walDir,
        JwtSymmetricKey = JwtSecret,
        AdminReloadKey = "valid-reload-key-16-chars",
        ProjectSchemas =
        [
            new()
            {
                ProjectId = "p1",
                Dimensions = [new() { Name = "region", Type = "LowCardinality" }],
                Measures = [new() { Name = "amount", Type = "Float64", Aggregations = "sum,avg,count" }],
                TenantAttributes = [new() { Name = "plan" }],
                NamedMetrics = [new() { Name = "total_amount", Aggregation = "sum", Measure = "amount" }],
                EventSegments = [new() { Name = "paid", Filters = ["event_type:purchase"] }],
                ActorCohorts =
                [
                    new()
                    {
                        Name = "buyers",
                        Include = [new() { EventType = "purchase", Aggregation = "count", Threshold = 1 }],
                    },
                ],
                SavedReports =
                [
                    new()
                    {
                        Name = "rev_report",
                        Fields = [new() { Name = "sum_amt", Metric = "total_amount" }],
                    },
                ],
            },
        ],
    };

    private static void WriteWrappedConfig(string path, TelemetryEngineOptions opts) =>
        File.WriteAllText(path, JsonSerializer.Serialize(new Dictionary<string, TelemetryEngineOptions>
        {
            ["TelemetryEngine"] = opts,
        }));

    [Fact]
    public void DiffConfigCliEnforcesExitCodesAndClassifiesSafeAdditiveAndBreakingChangesAccurately()
    {
        string dir = Path.Combine(Path.GetTempPath(), "nealytics-d11-diff-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // Normal startup bypasses CLI runner cleanly.
            Assert.False(ConfigDiffAndFixturesCliRunner.TryRun(["--urls", "http://127.0.0.1:5000"], dir, null, new StringWriter(), new StringWriter(), out int bypassCode));
            Assert.Equal(0, bypassCode);

            string basePath = Path.Combine(dir, "base.json");
            WriteWrappedConfig(basePath, ValidOptions(dir));

            // Error matrix -> exit 2.
            string badJsonPath = Path.Combine(dir, "bad.json");
            File.WriteAllText(badJsonPath, "{bad json");
            string arrJsonPath = Path.Combine(dir, "arr.json");
            File.WriteAllText(arrJsonPath, "[]");
            string invalidOptsPath = Path.Combine(dir, "invalid.json");
            File.WriteAllText(invalidOptsPath, """{"TelemetryEngine":{"RateLimitPermitCount":0}}""");

            string[][] errCases =
            [
                ["--diff-config", "--test-fixtures", "fx.json"],
                ["--diff-config", "--baseline", basePath],
                ["--diff-config", "--candidate", basePath],
                ["--diff-config", "--baseline", basePath, "--candidate"],
                ["--diff-config", "--baseline", basePath, "--candidate", basePath, "--extra"],
                ["--diff-config", "--baseline", Path.Combine(dir, "missing.json"), "--candidate", basePath],
                ["--diff-config", "--baseline", badJsonPath, "--candidate", basePath],
                ["--diff-config", "--baseline", arrJsonPath, "--candidate", basePath],
                ["--diff-config", "--baseline", invalidOptsPath, "--candidate", basePath],
            ];
            foreach (string[] args in errCases)
            {
                StringWriter err = new();
                Assert.True(ConfigDiffAndFixturesCliRunner.TryRun(args, dir, null, new StringWriter(), err, out int errCode));
                Assert.Equal(2, errCode);
                Assert.Contains("false", err.ToString(), StringComparison.Ordinal);
            }

            // 1. Safe live reload (modify metric/segment/cohort/report/keys, add/remove project) -> exit 0, RequiresStorageMigration = false.
            TelemetryEngineOptions safeCand = ValidOptions(dir);
            safeCand.EnableAnalyticsRollupPlanning = true;
            safeCand.MaxQueryLimit = 500;
            safeCand.IngestionKeys.Add(new() { Key = "k-new", Scope = "server", ProjectId = "p1" });
            safeCand.ProjectSchemas[0].NamedMetrics.Add(new() { Name = "ev_count", Aggregation = "count" });
            safeCand.ProjectSchemas[0].NamedMetrics[0].Unit = "USD";
            safeCand.ProjectSchemas[0].EventSegments.Add(new() { Name = "extra_seg", Filters = ["event_type:click"] });
            safeCand.ProjectSchemas[0].ActorCohorts[0].Include[0].Threshold = 2;
            safeCand.ProjectSchemas[0].SavedReports.Add(new()
            {
                Name = "count_report",
                Fields = [new() { Name = "cnt", Metric = "ev_count" }],
            });
            safeCand.ProjectSchemas.Add(new() { ProjectId = "p2" });
            string safePath = Path.Combine(dir, "safe.json");
            WriteWrappedConfig(safePath, safeCand);

            StringWriter safeOut = new();
            Assert.True(ConfigDiffAndFixturesCliRunner.TryRun(
                ["--diff-config", "--baseline", basePath, "--candidate", safePath],
                dir, null, safeOut, new StringWriter(), out int safeCode));
            Assert.Equal(0, safeCode);
            ConfigDiffResponse safeDiff = JsonSerializer.Deserialize(safeOut.ToString().Trim(), TelemetryAotContext.Default.ConfigDiffResponse)!;
            Assert.True(safeDiff.CompatibleWithLiveReload);
            Assert.False(safeDiff.RequiresStorageMigration);
            Assert.False(safeDiff.RequiresRestart);
            Assert.Contains(safeDiff.Changes, c => c.Severity == "safe_live_reload" && c.Category == "metrics");
            Assert.Contains(safeDiff.Changes, c => c.Severity == "safe_live_reload" && c.Category == "project");

            // 2. Additive migration (new dimension, new measure, retention days change) -> exit 0, RequiresStorageMigration = true.
            TelemetryEngineOptions addCand = ValidOptions(dir);
            addCand.RetentionDays = 180;
            addCand.ProjectSchemas[0].Dimensions.Add(new() { Name = "channel", Type = "LowCardinality" });
            addCand.ProjectSchemas[0].Measures.Add(new() { Name = "tax", Type = "Float64", Aggregations = "sum" });
            string addPath = Path.Combine(dir, "additive.json");
            WriteWrappedConfig(addPath, addCand);

            StringWriter addOut = new();
            Assert.True(ConfigDiffAndFixturesCliRunner.TryRun(
                ["--diff-config", "--baseline", basePath, "--candidate", addPath],
                dir, null, addOut, new StringWriter(), out int addCode));
            Assert.Equal(0, addCode);
            ConfigDiffResponse addDiff = JsonSerializer.Deserialize(addOut.ToString().Trim(), TelemetryAotContext.Default.ConfigDiffResponse)!;
            Assert.True(addDiff.CompatibleWithLiveReload);
            Assert.True(addDiff.RequiresStorageMigration);
            Assert.Contains(addDiff.Changes, c => c.Severity == "additive_migration" && c.Path == "Dimensions.channel");
            Assert.Contains(addDiff.Changes, c => c.Severity == "additive_migration" && c.Path == "Measures.tax");

            // 3. Breaking / restart-required (retype dimension + change topology) -> exit 1.
            TelemetryEngineOptions breakCand = ValidOptions(dir);
            breakCand.MaxConcurrentConnections = 256;
            breakCand.ProjectSchemas[0].Dimensions[0].Type = "String";
            string breakPath = Path.Combine(dir, "breaking.json");
            WriteWrappedConfig(breakPath, breakCand);

            StringWriter breakOut = new();
            Assert.True(ConfigDiffAndFixturesCliRunner.TryRun(
                ["--diff-config", "--baseline", basePath, "--candidate", breakPath],
                dir, null, breakOut, new StringWriter(), out int breakCode));
            Assert.Equal(1, breakCode);
            ConfigDiffResponse breakDiff = JsonSerializer.Deserialize(breakOut.ToString().Trim(), TelemetryAotContext.Default.ConfigDiffResponse)!;
            Assert.False(breakDiff.CompatibleWithLiveReload);
            Assert.True(breakDiff.RequiresRestart);
            Assert.NotEmpty(breakDiff.BlockingReasons);

            // 4. SchemaFile merge inside config loads cleanly.
            string schemaOverridePath = Path.Combine(dir, "schema-extra.json");
            File.WriteAllText(schemaOverridePath, """{"TelemetryEngine":{"MaxQueryLimit":777}}""");
            string withSchemaFile = Path.Combine(dir, "with-schema-file.json");
            TelemetryEngineOptions refOpts = ValidOptions(dir);
            refOpts.SchemaFile = "schema-extra.json";
            WriteWrappedConfig(withSchemaFile, refOpts);
            Assert.Equal(777, ConfigDiffAnalyzer.LoadValidatedConfig(withSchemaFile, "withSchema").MaxQueryLimit);

            TelemetryEngineOptions missingSchemaOpts = ValidOptions(dir);
            missingSchemaOpts.SchemaFile = "missing-schema.json";
            string missingSchemaFile = Path.Combine(dir, "missing-schema-wrapper.json");
            WriteWrappedConfig(missingSchemaFile, missingSchemaOpts);
            Assert.Throws<InvalidOperationException>(() => ConfigDiffAnalyzer.LoadValidatedConfig(missingSchemaFile, "badSchema"));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void FixtureValidationAndResultVerifiersCoverBoundsMismatchDiagnosticsAndTenantScopes()
    {
        string dir = Path.Combine(Path.GetTempPath(), "nealytics-d11-fxunit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // Invalid fixture runner CLI flags -> exit 2.
            Assert.True(ConfigDiffAndFixturesCliRunner.TryRun(
                ["--test-fixtures", Path.Combine(dir, "nonexistent.json")],
                dir, null, new StringWriter(), new StringWriter(), out int missingFxCode));
            Assert.Equal(2, missingFxCode);

            // Validation failures on fixture file -> InvalidDataException.
            string badJsonFx = Path.Combine(dir, "bad.json");
            File.WriteAllText(badJsonFx, "{not-json");
            Assert.Throws<InvalidDataException>(() => FixtureSuiteRunner.LoadAndValidateFixture(badJsonFx));

            string emptyCasesFx = Path.Combine(dir, "empty.json");
            File.WriteAllText(emptyCasesFx, """{"cases":[]}""");
            Assert.Throws<InvalidDataException>(() => FixtureSuiteRunner.LoadAndValidateFixture(emptyCasesFx));

            string dupCasesFx = Path.Combine(dir, "dup.json");
            File.WriteAllText(dupCasesFx, """
                {
                  "cases":[
                    {"name":"c1","kind":"metric","tenantId":"t1","target":"m"},
                    {"name":"c1","kind":"metric","tenantId":"t1","target":"m"}
                  ]
                }
                """);
            Assert.Throws<InvalidDataException>(() => FixtureSuiteRunner.LoadAndValidateFixture(dupCasesFx));

            string badKindFx = Path.Combine(dir, "kind.json");
            File.WriteAllText(badKindFx, """{"cases":[{"name":"c1","kind":"sql_raw","tenantId":"t1"}]}""");
            Assert.Throws<InvalidDataException>(() => FixtureSuiteRunner.LoadAndValidateFixture(badKindFx));

            string tooManyCasesFx = Path.Combine(dir, "many-cases.json");
            File.WriteAllText(tooManyCasesFx, JsonSerializer.Serialize(new FixtureSuiteDocument
            {
                Cases = Enumerable.Range(1, FixtureSuiteRunner.MaxFixtureCases + 1)
                    .Select(i => new FixtureCaseSpec { Name = "c" + i, Kind = "metric", TenantId = "t1", Target = "m" })
                    .ToList(),
            }, TelemetryAotContext.Default.FixtureSuiteDocument));
            Assert.Throws<InvalidDataException>(() => FixtureSuiteRunner.LoadAndValidateFixture(tooManyCasesFx));

            string tooManyEventsFx = Path.Combine(dir, "many-events.json");
            File.WriteAllText(tooManyEventsFx, JsonSerializer.Serialize(new FixtureSuiteDocument
            {
                Events = Enumerable.Range(0, FixtureSuiteRunner.MaxFixtureEvents + 1)
                    .Select(_ => new FixtureEventSeed { TenantId = "t1", SessionId = "s", EventType = "e" })
                    .ToList(),
                Cases = [new FixtureCaseSpec { Name = "c1", Kind = "metric", TenantId = "t1", Target = "m" }],
            }, TelemetryAotContext.Default.FixtureSuiteDocument));
            Assert.Throws<InvalidDataException>(() => FixtureSuiteRunner.LoadAndValidateFixture(tooManyEventsFx));

            string negTolFx = Path.Combine(dir, "negtol.json");
            File.WriteAllText(negTolFx, """{"cases":[{"name":"c1","kind":"metric","tenantId":"t1","tolerance":-0.1}]}""");
            Assert.Throws<InvalidDataException>(() => FixtureSuiteRunner.LoadAndValidateFixture(negTolFx));

            // Identity builder checks tenant_id and tenant_set.
            TenantAttributeRegistry tenantAttrs = new(new TelemetryEngineOptions
            {
                TenantAttributes = [new() { Name = "plan" }],
            });
            ReadIdentity setId = FixtureSuiteRunner.BuildReadIdentity(
                "p1", new FixtureCaseSpec { Name = "s", Kind = "metric", TenantSet = "plan:pro", TenantId = "t1" }, tenantAttrs);
            Assert.False(setId.Rejected);
            Assert.Equal("pro", setId.TenantSet?.Value);
            Assert.Equal("t1", setId.TenantId);

            // Result verifiers: pass & fail diagnostics across scalar, report, breakdown, timeseries, funnel, plan, and errors.
            FixtureCaseSpec metricSpec = new() { Name = "m", Kind = "metric", ExpectScalarValue = 10, ExpectPreviousValue = 5, Tolerance = 0.5, ExpectSource = "rollup" };
            Assert.True(FixtureSuiteRunner.VerifyScalarMetric(metricSpec, "10.2", "5.0", "rollup").Passed);
            Assert.False(FixtureSuiteRunner.VerifyScalarMetric(metricSpec, "10.2", "5.0", "raw").Passed);
            Assert.False(FixtureSuiteRunner.VerifyScalarMetric(metricSpec, "12.0", "5.0", "rollup").Passed);
            Assert.False(FixtureSuiteRunner.VerifyScalarMetric(metricSpec, "10.0", "8.0", "rollup").Passed);

            SavedReportResponse repResp = new()
            {
                Source = "raw",
                Fields = [new() { Name = "total", Value = "42" }],
                Rows = [new() { Groups = [new() { Name = "region", Value = "eu" }], Fields = [new() { Name = "total", Value = "42" }] }],
            };
            Assert.True(FixtureSuiteRunner.VerifySavedReport(new FixtureCaseSpec
            {
                Name = "r", Kind = "report", ExpectRowCount = 1,
                ExpectRows = [new() { ["region"] = "eu", ["total"] = "42" }],
            }, repResp).Passed);
            Assert.False(FixtureSuiteRunner.VerifySavedReport(new FixtureCaseSpec { Name = "r", Kind = "report", ExpectRowCount = 2 }, repResp).Passed);
            Assert.False(FixtureSuiteRunner.VerifySavedReport(new FixtureCaseSpec
            {
                Name = "r", Kind = "report", ExpectRows = [new() { ["region"] = "us" }],
            }, repResp).Passed);

            BreakdownResponse bdResp = new()
            {
                Total = 15,
                Rows = [new() { Key = "eu", Value = 15 }],
            };
            Assert.True(FixtureSuiteRunner.VerifyBreakdown(new FixtureCaseSpec
            {
                Name = "b", Kind = "breakdown", ExpectScalarValue = 15, ExpectRowCount = 1,
                ExpectRows = [new() { ["key"] = "eu", ["value"] = "15" }],
            }, bdResp).Passed);
            Assert.False(FixtureSuiteRunner.VerifyBreakdown(new FixtureCaseSpec { Name = "b", Kind = "breakdown", ExpectScalarValue = 99 }, bdResp).Passed);
            Assert.False(FixtureSuiteRunner.VerifyBreakdown(new FixtureCaseSpec
            {
                Name = "b", Kind = "breakdown", ExpectRows = [new() { ["key"] = "us" }],
            }, bdResp).Passed);

            EventTimeSeriesResponse tsResp = new() { TotalCount = 4, PreviousTotalCount = 2, Points = [new() { Count = 4 }] };
            Assert.True(FixtureSuiteRunner.VerifyTimeSeries(new FixtureCaseSpec { Name = "ts", Kind = "timeseries", ExpectScalarValue = 4, ExpectPreviousValue = 2, ExpectRowCount = 1 }, tsResp).Passed);
            Assert.False(FixtureSuiteRunner.VerifyTimeSeries(new FixtureCaseSpec { Name = "ts", Kind = "timeseries", ExpectPreviousValue = 9 }, tsResp).Passed);

            FunnelResponse fnResp = new() { Steps = [new() { Step = 1, Count = 5 }, new() { Step = 2, Count = 3 }] };
            Assert.True(FixtureSuiteRunner.VerifyFunnel(new FixtureCaseSpec { Name = "fn", Kind = "funnel", ExpectScalarValue = 3, ExpectRowCount = 2 }, fnResp).Passed);
            Assert.False(FixtureSuiteRunner.VerifyFunnel(new FixtureCaseSpec { Name = "fn", Kind = "funnel", ExpectScalarValue = 1 }, fnResp).Passed);

            AnalyticsPlan plan = new("rollup", new Rollup("hourly", "t", "v", RollupGrain.Hour, "toStartOfHour(timestamp)", new[] { "p" }.ToFrozenSet(), [], []), [], []);
            Assert.True(FixtureSuiteRunner.VerifyPlan(new FixtureCaseSpec { Name = "p", Kind = "plan_metric", ExpectSource = "rollup", ExpectSelectedRollup = "hourly" }, plan).Passed);
            Assert.False(FixtureSuiteRunner.VerifyPlan(new FixtureCaseSpec { Name = "p", Kind = "plan_metric", ExpectSelectedRollup = "other" }, plan).Passed);

            Assert.True(FixtureSuiteRunner.VerifyErrorOutcome(new FixtureCaseSpec { Name = "e", ExpectStatus = 403 }, 403, "forbidden").Passed);
            Assert.False(FixtureSuiteRunner.VerifyErrorOutcome(new FixtureCaseSpec { Name = "e", ExpectStatus = 200 }, 403, "forbidden").Passed);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
