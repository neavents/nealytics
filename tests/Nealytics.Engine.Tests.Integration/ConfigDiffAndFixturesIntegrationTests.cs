using System.Diagnostics;
using System.Text.Json;
using Nealytics.Engine.Features.ConfigDiffAndFixtures;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Serialization;

namespace Nealytics.Engine.Tests.Integration;

[Collection("ClickHouse")]
public sealed class ConfigDiffAndFixturesIntegrationTests
{
    [Fact]
    public async Task RealClickHouseDeclarativeFixtureRunnerVerifiesRollupsCohortsReferencesIdentityStitchingAndIdempotentIsolation()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "nealytics-d11-int-" + Guid.NewGuid().ToString("N"));
        string walDir = Path.Combine(tempDir, "wal");
        Directory.CreateDirectory(walDir);

        DateTime now = DateTime.UtcNow;
        DateTime currentHour = new(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc);
        DateTime evTime = currentHour.AddHours(-3).AddMinutes(15);
        DateTime prevTime = currentHour.AddHours(-5).AddMinutes(15);
        DateTime winFrom = currentHour.AddHours(-4);
        DateTime winTo = currentHour.AddHours(-2);

        string projId = "d11_shop_" + Guid.NewGuid().ToString("N")[..6];
        TelemetryEngineOptions opts = new()
        {
            ClickHouseConnectionString = ClickHouseTestSupport.ConnectionString,
            WriteAheadLogDirectory = walDir,
            JwtSymmetricKey = "this-is-a-test-jwt-key-at-least-32-bytes-long!!",
            AliasEventType = "identify",
            EnableAnalyticsRollupPlanning = true,
            AnalyticsRollupSourceIsAppendOnly = true,
            ProjectSchemas =
            [
                new()
                {
                    ProjectId = projId,
                    Dimensions = [new() { Name = "channel", Type = "LowCardinality" }],
                    Measures = [new() { Name = "amount", Type = "Float64", Aggregations = "sum,count" }],
                    TenantAttributes = [new() { Name = "plan" }],
                    ReferenceTables =
                    [
                        new() { Name = "accounts", JoinColumn = "user_id", Attributes = [new() { Name = "tier" }] },
                    ],
                    NamedMetrics =
                    [
                        new() { Name = "rev_sum", Aggregation = "sum", Measure = "amount", EventType = "purchase" },
                    ],
                    ActorCohorts =
                    [
                        new()
                        {
                            Name = "big_buyers",
                            Include = [new() { EventType = "purchase", WindowDays = 7, Aggregation = "sum", Measure = "amount", Operator = ">=", Threshold = 50 }],
                        },
                    ],
                    SavedReports =
                    [
                        new()
                        {
                            Name = "tier_revenue",
                            Fields = [new() { Name = "rev", Metric = "rev_sum" }],
                            GroupBy = ["ref.accounts.tier"],
                            Parameters = [new() { Name = "channel_param", Column = "channel", Type = "string", Comparison = "eq", Required = false }],
                        },
                    ],
                    Rollups =
                    [
                        new()
                        {
                            Name = "hourly_purchase",
                            Grain = "hour",
                            EventTypes = "purchase",
                            Dimensions = "channel",
                            Measures = "amount:sum",
                        },
                    ],
                },
            ],
        };

        string schemaFile = Path.Combine(tempDir, "schema.json");
        await File.WriteAllTextAsync(schemaFile, JsonSerializer.Serialize(new Dictionary<string, TelemetryEngineOptions>
        {
            ["TelemetryEngine"] = opts,
        }));

        FixtureSuiteDocument passSuite = new()
        {
            ProjectId = projId,
            TenantAttributes =
            [
                new() { TenantId = "t1", Attributes = new() { ["plan"] = "enterprise" } },
            ],
            ReferenceRows =
            [
                new() { TenantId = "t1", Table = "accounts", Key = "u-acct-1", Attributes = new() { ["tier"] = "gold" } },
            ],
            Events =
            [
                // Previous window event for comparison delta verification.
                new() { TenantId = "t1", SessionId = "s0", UserId = "u-acct-1", EventType = "purchase", Timestamp = prevTime, Dimensions = new() { ["channel"] = "web" }, Measures = new() { ["amount"] = "25" } },
                // Stitch anon session s1 -> u-acct-1 + purchases in target window (40 + 60 = 100!).
                new() { TenantId = "t1", SessionId = "s1", UserId = "u-acct-1", EventType = "identify", Timestamp = evTime.AddMinutes(-1), Dimensions = new() { ["channel"] = "web" } },
                new() { TenantId = "t1", SessionId = "s1", EventType = "purchase", Timestamp = evTime, Dimensions = new() { ["channel"] = "web" }, Measures = new() { ["amount"] = "40" } },
                new() { TenantId = "t1", SessionId = "s2", UserId = "u-acct-1", EventType = "purchase", Timestamp = evTime.AddMinutes(5), Dimensions = new() { ["channel"] = "web" }, Measures = new() { ["amount"] = "60" } },
            ],
            Cases =
            [
                new()
                {
                    Name = "rev_metric_rollup_and_compare",
                    Kind = "metric",
                    TenantId = "t1",
                    Target = "rev_sum",
                    From = winFrom.ToString("O"),
                    To = winTo.ToString("O"),
                    Compare = "previous_period",
                    ExpectStatus = 200,
                    ExpectScalarValue = 100,
                    ExpectPreviousValue = 25,
                    Tolerance = 0.01,
                    ExpectSource = "rollup",
                },
                new()
                {
                    Name = "plan_selects_hourly_rollup",
                    Kind = "plan_metric",
                    TenantId = "t1",
                    Target = "rev_sum",
                    From = winFrom.ToString("O"),
                    To = winTo.ToString("O"),
                    ExpectStatus = 200,
                    ExpectSource = "rollup",
                    ExpectSelectedRollup = "hourly_purchase",
                },
                new()
                {
                    Name = "report_reference_join_param",
                    Kind = "report",
                    TenantId = "t1",
                    Target = "tier_revenue",
                    Parameters = new() { ["channel_param"] = "web" },
                    From = winFrom.ToString("O"),
                    To = winTo.ToString("O"),
                    ExpectStatus = 200,
                    ExpectRowCount = 2,
                    ExpectRows = [new() { ["ref.accounts.tier"] = "gold", ["rev"] = "60" }],
                },
                new()
                {
                    Name = "breakdown_cohort_and_tenant_set",
                    Kind = "breakdown",
                    TenantSet = "plan:enterprise",
                    Target = "sum(amount)",
                    GroupBy = "channel",
                    Cohort = "big_buyers",
                    From = winFrom.ToString("O"),
                    To = winTo.ToString("O"),
                    ExpectStatus = 200,
                    ExpectScalarValue = 100,
                    ExpectRows = [new() { ["key"] = "web", ["value"] = "100" }],
                },
                new()
                {
                    Name = "timeseries_hourly",
                    Kind = "timeseries",
                    TenantId = "t1",
                    Interval = "hour",
                    EventType = "purchase",
                    From = winFrom.ToString("O"),
                    To = winTo.ToString("O"),
                    ExpectStatus = 200,
                    ExpectScalarValue = 2,
                },
                new()
                {
                    Name = "funnel_stitch",
                    Kind = "funnel",
                    TenantId = "t1",
                    Steps = ["identify", "purchase"],
                    Grain = "identities",
                    WindowSeconds = 3600,
                    From = winFrom.ToString("O"),
                    To = winTo.ToString("O"),
                    ExpectStatus = 200,
                    ExpectScalarValue = 1,
                },
                new()
                {
                    Name = "unknown_metric_returns_404",
                    Kind = "metric",
                    TenantId = "t1",
                    Target = "missing_metric",
                    ExpectStatus = 404,
                },
            ],
        };

        string passPath = Path.Combine(tempDir, "pass-fixtures.json");
        await File.WriteAllTextAsync(passPath, JsonSerializer.Serialize(passSuite, TelemetryAotContext.Default.FixtureSuiteDocument));

        string engineDll = typeof(ConfigDiffAndFixturesCliRunner).Assembly.Location;
        try
        {
            // Run 1 out-of-process against live ClickHouse 25.3 -> exit 0!
            (int code1, string out1, string err1) = await RunCliProcessAsync(
                engineDll, walDir, schemaFile, ClickHouseTestSupport.ConnectionString, ["--test-fixtures", passPath]);
            Assert.True(code1 == 0, $"Run 1 failed ({code1}): out={out1} err={err1}");
            FixtureRunResponse res1 = JsonSerializer.Deserialize(out1.Trim(), TelemetryAotContext.Default.FixtureRunResponse)!;
            Assert.True(res1.AllPassed, JsonSerializer.Serialize(res1, TelemetryAotContext.Default.FixtureRunResponse));
            Assert.Equal(7, res1.Passed);

            // Run 2 IMMEDIATELY back-to-back with the IDENTICAL fixture file proves zero count doubling!
            (int code2, string out2, string err2) = await RunCliProcessAsync(
                engineDll, walDir, schemaFile, ClickHouseTestSupport.ConnectionString, ["--test-fixtures", passPath]);
            Assert.True(code2 == 0, $"Run 2 failed ({code2}): out={out2} err={err2}");
            FixtureRunResponse res2 = JsonSerializer.Deserialize(out2.Trim(), TelemetryAotContext.Default.FixtureRunResponse)!;
            Assert.True(res2.AllPassed);
            Assert.NotEqual(res1.EffectiveProjectId, res2.EffectiveProjectId);

            // Run 3 with intentional scalar mismatch -> exit 1 with diagnostic!
            FixtureSuiteDocument failSuite = new()
            {
                ProjectId = projId,
                Events = [new() { TenantId = "t1", SessionId = "s1", EventType = "purchase", Timestamp = evTime, Dimensions = new() { ["channel"] = "web" }, Measures = new() { ["amount"] = "10" } }],
                Cases = [new() { Name = "wrong_expectation", Kind = "metric", TenantId = "t1", Target = "rev_sum", From = winFrom.ToString("O"), To = winTo.ToString("O"), ExpectStatus = 200, ExpectScalarValue = 999 }],
            };
            string failPath = Path.Combine(tempDir, "fail-fixtures.json");
            await File.WriteAllTextAsync(failPath, JsonSerializer.Serialize(failSuite, TelemetryAotContext.Default.FixtureSuiteDocument));
            (int codeFail, string outFail, _) = await RunCliProcessAsync(
                engineDll, walDir, schemaFile, ClickHouseTestSupport.ConnectionString, ["--test-fixtures", failPath]);
            Assert.Equal(1, codeFail);
            FixtureRunResponse failRes = JsonSerializer.Deserialize(outFail.Trim(), TelemetryAotContext.Default.FixtureRunResponse)!;
            Assert.False(failRes.AllPassed);
            Assert.Equal(1, failRes.Failed);
            Assert.Contains("999", failRes.Results[0].Diagnostic, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunCliProcessAsync(
        string engineDll, string walDir, string schemaFile, string connString, string[] cliArgs)
    {
        string testAsmDir = Path.GetDirectoryName(typeof(ConfigDiffAndFixturesIntegrationTests).Assembly.Location)!;
        ProcessStartInfo psi = new("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("exec");
        psi.ArgumentList.Add("--runtimeconfig");
        psi.ArgumentList.Add(Path.Combine(testAsmDir, "Nealytics.Engine.Tests.Integration.runtimeconfig.json"));
        psi.ArgumentList.Add("--depsfile");
        psi.ArgumentList.Add(Path.Combine(testAsmDir, "Nealytics.Engine.Tests.Integration.deps.json"));
        psi.ArgumentList.Add(engineDll);
        foreach (string a in cliArgs) psi.ArgumentList.Add(a);
        psi.Environment["TelemetryEngine__WriteAheadLogDirectory"] = walDir;
        psi.Environment["TelemetryEngine__SchemaFile"] = schemaFile;
        psi.Environment["TelemetryEngine__ClickHouseConnectionString"] = connString;
        psi.Environment["TelemetryEngine__JwtSymmetricKey"] = "this-is-a-test-jwt-key-at-least-32-bytes-long!!";
        using Process proc = Process.Start(psi)!;
        string stdout = await proc.StandardOutput.ReadToEndAsync();
        string stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        return (proc.ExitCode, stdout, stderr);
    }
}
