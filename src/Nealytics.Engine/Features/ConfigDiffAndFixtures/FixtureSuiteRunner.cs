namespace Nealytics.Engine.Features.ConfigDiffAndFixtures;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nealytics.Engine.Features.BatchProcessor;
using Nealytics.Engine.Features.GetBreakdown;
using Nealytics.Engine.Features.GetEventTimeSeries;
using Nealytics.Engine.Features.GetFunnel;
using Nealytics.Engine.Features.GetNamedMetric;
using Nealytics.Engine.Features.GetSavedReport;
using Nealytics.Engine.Features.IngestTelemetry;
using Nealytics.Engine.Features.UpsertReferenceTable;
using Nealytics.Engine.Features.UpsertTenantAttributes;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Query;
using Nealytics.Engine.Infrastructure.Security;
using Nealytics.Engine.Infrastructure.Serialization;
using Nealytics.Engine.Infrastructure.Storage;

internal static class FixtureSuiteRunner
{
    public const int MaxFixtureFileBytes = 4 * 1024 * 1024;
    public const int MaxFixtureCases = 64;
    public const int MaxFixtureEvents = 10_000;

    public static FixtureSuiteDocument LoadAndValidateFixture(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException("Flag --test-fixtures requires a fixture file path.");
        }
        string full = Path.GetFullPath(path);
        if (!File.Exists(full))
        {
            throw new FileNotFoundException("Configured fixture suite file does not exist.", full);
        }
        FileInfo info = new(full);
        if (info.Length > MaxFixtureFileBytes)
        {
            throw new InvalidDataException($"Fixture suite exceeds {MaxFixtureFileBytes} bytes.");
        }
        byte[] raw = File.ReadAllBytes(full);
        FixtureSuiteDocument? suite = null;
        try
        {
            suite = JsonSerializer.Deserialize(raw, TelemetryAotContext.Default.FixtureSuiteDocument);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Fixture suite JSON is malformed.", exception);
        }
        if (suite is null || suite.Cases is null || suite.Cases.Count == 0)
        {
            throw new InvalidDataException("Fixture suite must declare at least one case.");
        }
        if (suite.Cases.Count > MaxFixtureCases)
        {
            throw new InvalidDataException($"Fixture suite exceeds {MaxFixtureCases} cases.");
        }
        if ((suite.Events?.Count ?? 0) > MaxFixtureEvents)
        {
            throw new InvalidDataException($"Fixture suite exceeds {MaxFixtureEvents} events.");
        }
        HashSet<string> caseNames = new(StringComparer.Ordinal);
        for (int i = 0; i < suite.Cases.Count; i++)
        {
            FixtureCaseSpec item = suite.Cases[i]
                ?? throw new InvalidDataException($"Fixture case[{i}] is null.");
            if (string.IsNullOrWhiteSpace(item.Name) || !caseNames.Add(item.Name.Trim()))
            {
                throw new InvalidDataException($"Fixture case[{i}] requires a unique non-empty name.");
            }
            if (item.Kind is not ("metric" or "report" or "breakdown" or "timeseries" or "funnel" or "plan_metric" or "plan_report"))
            {
                throw new InvalidDataException($"Fixture case '{item.Name}' has unsupported kind '{item.Kind}'.");
            }
            if (item.Tolerance is < 0 or double.NaN)
            {
                throw new InvalidDataException($"Fixture case '{item.Name}' tolerance must be non-negative.");
            }
        }
        return suite;
    }

    public static async Task<FixtureRunResponse> RunAsync(
        TelemetryEngineOptions options,
        FixtureSuiteDocument suite,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(suite);

        ProjectCatalog catalog = new(options, ConfigDiffAnalyzer.CompileDefault(options));
        ProjectContext targetContext = ResolveTargetContext(catalog, suite.ProjectId);
        string baseProjectLabel = string.IsNullOrEmpty(targetContext.ProjectId) ? "default" : targetContext.ProjectId;
        string effectiveProjectId = "__fx_" + Guid.NewGuid().ToString("N")[..12] + "_" + SanitizePrefix(baseProjectLabel);

        TelemetryEngineOptions writerOptions = CloneForFixtureExecution(options);
        await using ClickHouseConnectionFactory connections = new(Options.Create(writerOptions));
        ClickHouseSchemaMigrator migrator = new(
            connections,
            catalog.Storage.Dimensions,
            catalog.Storage.Measures,
            catalog.Storage.Rollups,
            Options.Create(writerOptions),
            NullLogger<ClickHouseSchemaMigrator>.Instance,
            catalog.Storage.TenantAttributes,
            catalog.Storage.ReferenceTables);

        await migrator.StartAsync(cancellationToken);

        try
        {
            await SeedDataAsync(connections, writerOptions, catalog.Storage, targetContext, effectiveProjectId, suite, cancellationToken);

            AnalyticsPlanner planner = new(targetContext.Rollups, targetContext.Dimensions, Options.Create(writerOptions));
            GetNamedMetricQuery metricQuery = new(connections, planner);
            GetSavedReportQuery reportQuery = new(connections, planner);
            GetBreakdownQuery breakdownQuery = new(connections, targetContext.Rollups, NullLogger<GetBreakdownQuery>.Instance);
            GetEventTimeSeriesQuery tsQuery = new(connections, NullLogger<GetEventTimeSeriesQuery>.Instance);
            GetFunnelQuery funnelQuery = new(connections, NullLogger<GetFunnelQuery>.Instance);

            List<FixtureCaseResult> results = new(suite.Cases!.Count);
            int passedCount = 0;
            foreach (FixtureCaseSpec testCase in suite.Cases!)
            {
                FixtureCaseResult res = await ExecuteCaseAsync(
                    testCase, targetContext, effectiveProjectId, writerOptions, planner,
                    metricQuery, reportQuery, breakdownQuery, tsQuery, funnelQuery, cancellationToken);
                if (res.Passed)
                {
                    passedCount++;
                }
                results.Add(res);
            }

            return new FixtureRunResponse
            {
                AllPassed = passedCount == results.Count,
                Total = results.Count,
                Passed = passedCount,
                Failed = results.Count - passedCount,
                EffectiveProjectId = effectiveProjectId,
                Results = results,
            };
        }
        finally
        {
            await CleanupFixtureProjectAsync(connections, targetContext.Rollups, effectiveProjectId);
        }
    }

    private static async Task SeedDataAsync(
        ClickHouseConnectionFactory connections,
        TelemetryEngineOptions options,
        StorageSchema storage,
        ProjectContext target,
        string effectiveProjectId,
        FixtureSuiteDocument suite,
        CancellationToken cancellationToken)
    {
        DateTime now = DateTime.UtcNow;
        if (suite.TenantAttributes is { Count: > 0 })
        {
            ClickHouseTenantAttributeWriter tenantWriter = new(connections);
            List<TenantAttributeRow> rows = [];
            foreach (FixtureTenantAttributeSeed item in suite.TenantAttributes)
            {
                if (string.IsNullOrWhiteSpace(item.TenantId) || item.Attributes is null)
                {
                    throw new InvalidDataException("Fixture TenantAttributes entries require tenantId and attributes.");
                }
                foreach (KeyValuePair<string, string?> pair in item.Attributes)
                {
                    if (!target.TenantAttributes.IsDeclared(pair.Key))
                    {
                        throw new InvalidDataException($"Fixture references undeclared tenant attribute '{pair.Key}'.");
                    }
                    rows.Add(new TenantAttributeRow
                    {
                        TenantId = item.TenantId.Trim(),
                        Attribute = pair.Key,
                        Value = pair.Value ?? string.Empty,
                    });
                }
            }
            if (rows.Count != 0)
            {
                await tenantWriter.WriteAsync(effectiveProjectId, rows, now, cancellationToken);
            }
        }

        if (suite.ReferenceRows is { Count: > 0 })
        {
            ClickHouseReferenceAttributeWriter refWriter = new(connections);
            List<ReferenceAttributeRow> rows = [];
            foreach (FixtureReferenceRowSeed item in suite.ReferenceRows)
            {
                ReferenceTable table = target.ReferenceTables?.Find(item.Table)
                    ?? throw new InvalidDataException($"Fixture references undeclared reference table '{item.Table}'.");
                if (string.IsNullOrWhiteSpace(item.TenantId) || string.IsNullOrWhiteSpace(item.Key) || item.Attributes is null)
                {
                    throw new InvalidDataException("Fixture ReferenceRows require tenantId, key, and attributes.");
                }
                foreach (KeyValuePair<string, string?> pair in item.Attributes)
                {
                    if (!table.HasAttribute(pair.Key))
                    {
                        throw new InvalidDataException($"Fixture references undeclared attribute '{pair.Key}' on table '{table.Name}'.");
                    }
                    rows.Add(new ReferenceAttributeRow
                    {
                        TenantId = item.TenantId.Trim(),
                        TableName = table.Name,
                        Attribute = pair.Key,
                        KeyValue = item.Key.Trim(),
                        Value = pair.Value ?? string.Empty,
                    });
                }
            }
            if (rows.Count != 0)
            {
                await refWriter.WriteAsync(effectiveProjectId, rows, now, cancellationToken);
            }
        }

        if (suite.Events is { Count: > 0 })
        {
            IngestGate gate = new(options, target.Measures);
            DimensionSanitizer dimSanitizer = new(target.Dimensions, NullLogger<DimensionSanitizer>.Instance);
            MeasureSanitizer measureSanitizer = new(target.Measures, NullLogger<MeasureSanitizer>.Instance);
            IngestionKeyPolicy syntheticPolicy = new(
                IngestionKeyScope.Server, effectiveProjectId, EventTypePattern.Parse("*", "fixture"));

            List<GlobalTelemetryPayload> payloads = new(suite.Events.Count);
            for (int i = 0; i < suite.Events.Count; i++)
            {
                FixtureEventSeed ev = suite.Events[i];
                GlobalTelemetryPayload payload = new()
                {
                    EventId = ev.EventId ?? Guid.NewGuid(),
                    ProjectId = effectiveProjectId,
                    TenantId = ev.TenantId,
                    SessionId = ev.SessionId,
                    UserId = ev.UserId,
                    EventType = ev.EventType,
                    ObjectId = ev.ObjectId,
                    Timestamp = ev.Timestamp == default ? now.AddMinutes(-1) : ev.Timestamp.ToUniversalTime(),
                    Seq = ev.Seq,
                    TrafficClass = ev.TrafficClass ?? string.Empty,
                    PagePath = ev.PagePath ?? string.Empty,
                    Referrer = ev.Referrer ?? string.Empty,
                    DeviceClass = ev.DeviceClass ?? string.Empty,
                    Os = ev.Os ?? string.Empty,
                    Browser = ev.Browser ?? string.Empty,
                    Country = ev.Country ?? string.Empty,
                    MetadataJson = string.IsNullOrEmpty(ev.MetadataJson) ? "{}" : ev.MetadataJson,
                    Dimensions = ev.Dimensions,
                    Measures = ev.Measures,
                };
                IngestRejection rejection = gate.Check(syntheticPolicy, payload, now, out _);
                if (rejection != IngestRejection.None)
                {
                    throw new InvalidDataException($"Fixture event[{i}] rejected: {IngestValidation.Tag(rejection)}.");
                }
                dimSanitizer.Sanitize(payload);
                measureSanitizer.Sanitize(payload);
                payloads.Add(payload);
            }

            ClickHouseBatchWriter batchWriter = new(
                connections,
                storage.Dimensions,
                storage.Measures,
                Options.Create(options),
                NullLogger<ClickHouseBatchWriter>.Instance);
            await batchWriter.WriteAsync(payloads, payloads.Count, cancellationToken);
        }
    }

    private static async Task<FixtureCaseResult> ExecuteCaseAsync(
        FixtureCaseSpec c,
        ProjectContext project,
        string effectiveProjectId,
        TelemetryEngineOptions options,
        AnalyticsPlanner planner,
        GetNamedMetricQuery metricQuery,
        GetSavedReportQuery reportQuery,
        GetBreakdownQuery breakdownQuery,
        GetEventTimeSeriesQuery tsQuery,
        GetFunnelQuery funnelQuery,
        CancellationToken cancellationToken)
    {
        DateTime nowUtc = DateTime.UtcNow;
        ReadIdentity identity = BuildReadIdentity(effectiveProjectId, c, project.TenantAttributes);
        IReadOnlyList<string> filters = c.Filters ?? [];

        switch (c.Kind)
        {
            case "metric":
            {
                NamedMetricRequestResult req = NamedMetricRequestFactory.Create(
                    identity, c.Target ?? string.Empty, c.From, c.To, c.Traffic, filters,
                    project.NamedMetrics, project.Analytics.Value, project.Measures,
                    options.DefaultSessionQueryRangeHours, nowUtc,
                    project.EventSegments, c.Segment, execution: c.Execution, accuracy: c.Accuracy,
                    compare: c.Compare, cohorts: project.ActorCohorts, cohort: c.Cohort,
                    aliasEventType: options.AliasEventType);
                if (req.Request is null)
                {
                    return VerifyErrorOutcome(c, req.StatusCode, req.Error);
                }
                if (c.ExpectStatus != 200)
                {
                    return Fail(c, 200, $"Expected status {c.ExpectStatus}, got 200.");
                }
                NamedMetricResponse res = await metricQuery.ExecuteAsync(req.Request, cancellationToken);
                return VerifyScalarMetric(c, res.Value, res.PreviousValue, res.Source);
            }
            case "plan_metric":
            {
                NamedMetricRequestResult req = NamedMetricRequestFactory.Create(
                    identity, c.Target ?? string.Empty, c.From, c.To, c.Traffic, filters,
                    project.NamedMetrics, project.Analytics.Value, project.Measures,
                    options.DefaultSessionQueryRangeHours, nowUtc,
                    project.EventSegments, c.Segment, execution: c.Execution, accuracy: c.Accuracy,
                    compare: c.Compare, cohorts: project.ActorCohorts, cohort: c.Cohort,
                    aliasEventType: options.AliasEventType);
                if (req.Request is null)
                {
                    return VerifyErrorOutcome(c, req.StatusCode, req.Error);
                }
                if (c.ExpectStatus != 200)
                {
                    return Fail(c, 200, $"Expected status {c.ExpectStatus}, got 200.");
                }
                MetricProjection proj = new([req.Request.Definition]);
                AnalyticsPlan plan = planner.Select(proj.Components, req.Request.Scope, null, req.Request.Execution, explain: true);
                return VerifyPlan(c, plan);
            }
            case "report":
            {
                Dictionary<string, string[]>? paramMap = c.Parameters?.ToDictionary(
                    p => p.Key, p => new[] { p.Value }, StringComparer.Ordinal);
                SavedReportRequestResult req = SavedReportRequestFactory.Create(
                    identity, c.Target ?? string.Empty, c.From, c.To, c.Traffic, filters,
                    project.SavedReports, project.NamedMetrics, project.EventSegments,
                    project.Analytics.Value, project.Measures,
                    options.DefaultSessionQueryRangeHours, nowUtc, paramMap,
                    c.Execution, c.Accuracy, c.Compare, project.ActorCohorts, c.Cohort, options.AliasEventType);
                if (req.Request is null)
                {
                    return VerifyErrorOutcome(c, req.StatusCode, req.Error);
                }
                if (c.ExpectStatus != 200)
                {
                    return Fail(c, 200, $"Expected status {c.ExpectStatus}, got 200.");
                }
                SavedReportResponse res = await reportQuery.ExecuteAsync(req.Request, cancellationToken);
                return VerifySavedReport(c, res);
            }
            case "plan_report":
            {
                Dictionary<string, string[]>? paramMap = c.Parameters?.ToDictionary(
                    p => p.Key, p => new[] { p.Value }, StringComparer.Ordinal);
                SavedReportRequestResult req = SavedReportRequestFactory.Create(
                    identity, c.Target ?? string.Empty, c.From, c.To, c.Traffic, filters,
                    project.SavedReports, project.NamedMetrics, project.EventSegments,
                    project.Analytics.Value, project.Measures,
                    options.DefaultSessionQueryRangeHours, nowUtc, paramMap,
                    c.Execution, c.Accuracy, c.Compare, project.ActorCohorts, c.Cohort, options.AliasEventType);
                if (req.Request is null)
                {
                    return VerifyErrorOutcome(c, req.StatusCode, req.Error);
                }
                if (c.ExpectStatus != 200)
                {
                    return Fail(c, 200, $"Expected status {c.ExpectStatus}, got 200.");
                }
                MetricProjection proj = new(req.Request.Definition.Fields.Select(f => f.Definition));
                AnalyticsPlan plan = planner.Select(proj.Components, req.Request.Scope, req.Request.Definition, req.Request.Execution, explain: true);
                return VerifyPlan(c, plan);
            }
            case "breakdown":
            {
                if (identity.Rejected)
                {
                    int errCode = identity.Outcome == ReadIdentityOutcome.BadRequest ? 400 : 403;
                    return VerifyErrorOutcome(c, errCode, identity.ErrorMessage);
                }
                BreakdownRequestResult req = BreakdownRequestFactory.Create(
                    identity.ProjectId, identity.TenantId, c.Target, c.GroupBy, c.EventType,
                    filters, c.From, c.To, c.Limit?.ToString(CultureInfo.InvariantCulture), c.OrderBy,
                    c.Traffic, c.Accuracy == "approximate" ? "false" : null, null,
                    project.Analytics.Value, project.Measures, options.MaxQueryLimit,
                    options.DefaultSessionQueryRangeHours, nowUtc, identity.TenantSet,
                    project.ActorCohorts, c.Cohort, options.AliasEventType);
                if (!req.Success)
                {
                    return VerifyErrorOutcome(c, req.ErrorStatusCode, req.ErrorMessage);
                }
                if (c.ExpectStatus != 200)
                {
                    return Fail(c, 200, $"Expected status {c.ExpectStatus}, got 200.");
                }
                BreakdownResponse res = await breakdownQuery.ExecuteAsync(req.Request, cancellationToken);
                return VerifyBreakdown(c, res);
            }
            case "timeseries":
            {
                if (identity.Rejected)
                {
                    int errCode = identity.Outcome == ReadIdentityOutcome.BadRequest ? 400 : 403;
                    return VerifyErrorOutcome(c, errCode, identity.ErrorMessage);
                }
                EventTimeSeriesRequestResult req = EventTimeSeriesRequestFactory.Create(
                    identity.ProjectId, identity.TenantId, c.Limit?.ToString(CultureInfo.InvariantCulture),
                    c.Interval, c.From, c.To, c.EventType, c.GroupBy, c.TimeZone, c.Traffic, filters,
                    project.Analytics.Value, project.Measures, options.MaxQueryLimit,
                    options.DefaultSessionQueryRangeHours, nowUtc, identity.TenantSet,
                    c.Compare, project.ActorCohorts, c.Cohort, options.AliasEventType);
                if (!req.Success)
                {
                    return VerifyErrorOutcome(c, req.ErrorStatusCode, req.ErrorMessage);
                }
                if (c.ExpectStatus != 200)
                {
                    return Fail(c, 200, $"Expected status {c.ExpectStatus}, got 200.");
                }
                EventTimeSeriesResponse res = await tsQuery.ExecuteAsync(req.Request, cancellationToken);
                return VerifyTimeSeries(c, res);
            }
            default:
            {
                if (identity.Rejected)
                {
                    int errCode = identity.Outcome == ReadIdentityOutcome.BadRequest ? 400 : 403;
                    return VerifyErrorOutcome(c, errCode, identity.ErrorMessage);
                }
                FunnelRequestResult req = FunnelRequestFactory.Create(
                    identity.ProjectId, identity.TenantId, c.Steps ?? [], c.Grain, c.BreakdownBy,
                    c.WindowSeconds?.ToString(CultureInfo.InvariantCulture), c.From, c.To,
                    c.Limit?.ToString(CultureInfo.InvariantCulture), project.Analytics.Value, project.Measures,
                    options.MaxQueryLimit, options.DefaultSessionQueryRangeHours, nowUtc,
                    identity.TenantSet, options.AliasEventType, project.ActorCohorts, c.Cohort);
                if (!req.Success)
                {
                    return VerifyErrorOutcome(c, req.ErrorStatusCode, req.ErrorMessage);
                }
                if (c.ExpectStatus != 200)
                {
                    return Fail(c, 200, $"Expected status {c.ExpectStatus}, got 200.");
                }
                FunnelResponse res = await funnelQuery.ExecuteAsync(req.Request, cancellationToken);
                return VerifyFunnel(c, res);
            }
        }
    }

    internal static ReadIdentity BuildReadIdentity(
        string effectiveProjectId,
        FixtureCaseSpec c,
        TenantAttributeRegistry tenantAttributes)
    {
        List<Claim> claims = [new(ReadClaims.ProjectClaim, effectiveProjectId)];
        if (!string.IsNullOrEmpty(c.TenantSet))
        {
            claims.Add(new Claim(ReadClaims.TenantSetClaim, c.TenantSet));
            ClaimsPrincipal setPrincipal = new(new ClaimsIdentity(claims, "Fixture"));
            return ReadClaims.Resolve(setPrincipal, c.TenantId, tenantAttributes);
        }
        if (!string.IsNullOrEmpty(c.TenantId))
        {
            claims.Add(new Claim(ReadClaims.TenantClaim, c.TenantId));
        }
        ClaimsPrincipal principal = new(new ClaimsIdentity(claims, "Fixture"));
        return ReadClaims.Resolve(principal, null, tenantAttributes);
    }

    internal static FixtureCaseResult VerifyErrorOutcome(FixtureCaseSpec c, int actualStatus, string? error) =>
        actualStatus == c.ExpectStatus
            ? Pass(c, actualStatus)
            : Fail(c, actualStatus, $"Expected HTTP status {c.ExpectStatus}, got {actualStatus} ({error}).");

    internal static FixtureCaseResult VerifyScalarMetric(
        FixtureCaseSpec c, string? rawVal, string? prevRawVal, string source)
    {
        if (c.ExpectSource is not null && !string.Equals(c.ExpectSource, source, StringComparison.Ordinal))
        {
            return Fail(c, 200, $"Expected source '{c.ExpectSource}', got '{source}'.");
        }
        if (c.ExpectScalarValue.HasValue && !MatchesNumeric(rawVal, c.ExpectScalarValue.Value, c.Tolerance ?? 1e-6))
        {
            return Fail(c, 200, $"Expected scalar {c.ExpectScalarValue.Value}, got '{rawVal}'.");
        }
        if (c.ExpectPreviousValue.HasValue && !MatchesNumeric(prevRawVal, c.ExpectPreviousValue.Value, c.Tolerance ?? 1e-6))
        {
            return Fail(c, 200, $"Expected previous value {c.ExpectPreviousValue.Value}, got '{prevRawVal}'.");
        }
        return Pass(c, 200);
    }

    internal static FixtureCaseResult VerifySavedReport(FixtureCaseSpec c, SavedReportResponse res)
    {
        if (c.ExpectSource is not null && !string.Equals(c.ExpectSource, res.Source, StringComparison.Ordinal))
        {
            return Fail(c, 200, $"Expected source '{c.ExpectSource}', got '{res.Source}'.");
        }
        if (c.ExpectScalarValue.HasValue)
        {
            string? val = res.Fields.Count > 0 ? res.Fields[0].Value : null;
            if (!MatchesNumeric(val, c.ExpectScalarValue.Value, c.Tolerance ?? 1e-6))
            {
                return Fail(c, 200, $"Expected scalar {c.ExpectScalarValue.Value}, got '{val}'.");
            }
        }
        if (c.ExpectRowCount.HasValue && res.Rows.Count != c.ExpectRowCount.Value)
        {
            return Fail(c, 200, $"Expected {c.ExpectRowCount.Value} row(s), got {res.Rows.Count}.");
        }
        if (c.ExpectRows is { Count: > 0 })
        {
            foreach (Dictionary<string, string?> expectedRow in c.ExpectRows)
            {
                bool matched = res.Rows.Any(row => ReportRowMatches(row, expectedRow));
                if (!matched)
                {
                    return Fail(c, 200, "No report row matched expected attributes/fields.");
                }
            }
        }
        return Pass(c, 200);
    }

    internal static FixtureCaseResult VerifyBreakdown(FixtureCaseSpec c, BreakdownResponse res)
    {
        if (c.ExpectSource is not null && !string.Equals(c.ExpectSource, res.Source, StringComparison.Ordinal))
        {
            return Fail(c, 200, $"Expected source '{c.ExpectSource}', got '{res.Source}'.");
        }
        if (c.ExpectScalarValue.HasValue && Math.Abs(res.Total - c.ExpectScalarValue.Value) > (c.Tolerance ?? 1e-6))
        {
            return Fail(c, 200, $"Expected breakdown total {c.ExpectScalarValue.Value}, got {res.Total}.");
        }
        if (c.ExpectRowCount.HasValue && res.Rows.Count != c.ExpectRowCount.Value)
        {
            return Fail(c, 200, $"Expected {c.ExpectRowCount.Value} breakdown row(s), got {res.Rows.Count}.");
        }
        if (c.ExpectRows is { Count: > 0 })
        {
            foreach (Dictionary<string, string?> expectedRow in c.ExpectRows)
            {
                bool matched = res.Rows.Any(row => BreakdownRowMatches(row, expectedRow, c.Tolerance ?? 1e-6));
                if (!matched)
                {
                    return Fail(c, 200, "No breakdown row matched expected key/value.");
                }
            }
        }
        return Pass(c, 200);
    }

    internal static FixtureCaseResult VerifyTimeSeries(FixtureCaseSpec c, EventTimeSeriesResponse res)
    {
        if (c.ExpectScalarValue.HasValue && Math.Abs(res.TotalCount - c.ExpectScalarValue.Value) > (c.Tolerance ?? 1e-6))
        {
            return Fail(c, 200, $"Expected timeseries total {c.ExpectScalarValue.Value}, got {res.TotalCount}.");
        }
        if (c.ExpectPreviousValue.HasValue && (!res.PreviousTotalCount.HasValue || Math.Abs(res.PreviousTotalCount.Value - c.ExpectPreviousValue.Value) > (c.Tolerance ?? 1e-6)))
        {
            return Fail(c, 200, $"Expected timeseries previous total {c.ExpectPreviousValue.Value}, got '{res.PreviousTotalCount}'.");
        }
        if (c.ExpectRowCount.HasValue && res.Points.Count != c.ExpectRowCount.Value)
        {
            return Fail(c, 200, $"Expected {c.ExpectRowCount.Value} point(s), got {res.Points.Count}.");
        }
        return Pass(c, 200);
    }

    internal static FixtureCaseResult VerifyFunnel(FixtureCaseSpec c, FunnelResponse res)
    {
        if (c.ExpectScalarValue.HasValue && res.Steps.Count > 0 && Math.Abs(res.Steps[^1].Count - c.ExpectScalarValue.Value) > (c.Tolerance ?? 1e-6))
        {
            return Fail(c, 200, $"Expected final step count {c.ExpectScalarValue.Value}, got {res.Steps[^1].Count}.");
        }
        if (c.ExpectRowCount.HasValue && res.Steps.Count != c.ExpectRowCount.Value)
        {
            return Fail(c, 200, $"Expected {c.ExpectRowCount.Value} funnel step(s), got {res.Steps.Count}.");
        }
        return Pass(c, 200);
    }

    internal static FixtureCaseResult VerifyPlan(FixtureCaseSpec c, AnalyticsPlan plan)
    {
        if (c.ExpectSource is not null && !string.Equals(c.ExpectSource, plan.Source, StringComparison.Ordinal))
        {
            return Fail(c, 200, $"Expected planned source '{c.ExpectSource}', got '{plan.Source}'.");
        }
        if (c.ExpectSelectedRollup is not null && !string.Equals(c.ExpectSelectedRollup, plan.Rollup?.Name, StringComparison.Ordinal))
        {
            return Fail(c, 200, $"Expected rollup '{c.ExpectSelectedRollup}', got '{plan.Rollup?.Name}'.");
        }
        return Pass(c, 200);
    }

    private static bool ReportRowMatches(SavedReportRow row, Dictionary<string, string?> expected)
    {
        foreach (KeyValuePair<string, string?> pair in expected)
        {
            SavedReportGroup? g = row.Groups.FirstOrDefault(item => string.Equals(item.Name, pair.Key, StringComparison.Ordinal));
            if (g is not null)
            {
                if (!string.Equals(g.Value ?? string.Empty, pair.Value ?? string.Empty, StringComparison.Ordinal))
                {
                    return false;
                }
                continue;
            }
            SavedReportValue? f = row.Fields.FirstOrDefault(item => string.Equals(item.Name, pair.Key, StringComparison.Ordinal));
            if (f is null || !string.Equals(f.Value ?? string.Empty, pair.Value ?? string.Empty, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    private static bool BreakdownRowMatches(BreakdownRow row, Dictionary<string, string?> expected, double tolerance)
    {
        if (expected.TryGetValue("key", out string? expectedKey)
            && !string.Equals(row.Key, expectedKey ?? string.Empty, StringComparison.Ordinal))
        {
            return false;
        }
        if (expected.TryGetValue("value", out string? expectedVal)
            && (!double.TryParse(expectedVal, NumberStyles.Float, CultureInfo.InvariantCulture, out double num)
                || Math.Abs(row.Value - num) > tolerance))
        {
            return false;
        }
        return true;
    }

    private static bool MatchesNumeric(string? raw, double expected, double tolerance) =>
        raw is not null
        && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double actual)
        && Math.Abs(actual - expected) <= tolerance;

    private static FixtureCaseResult Pass(FixtureCaseSpec c, int status) =>
        new() { Name = c.Name, Kind = c.Kind, Passed = true, ActualStatus = status };

    private static FixtureCaseResult Fail(FixtureCaseSpec c, int status, string diag) =>
        new() { Name = c.Name, Kind = c.Kind, Passed = false, ActualStatus = status, Diagnostic = diag };

    private static ProjectContext ResolveTargetContext(ProjectCatalog catalog, string? projectId)
    {
        if (!string.IsNullOrWhiteSpace(projectId))
        {
            foreach (ProjectContext declared in catalog.Declared)
            {
                if (string.Equals(declared.ProjectId, projectId.Trim(), StringComparison.Ordinal))
                {
                    return declared;
                }
            }
            if (catalog.Declared.Count == 0 && string.Equals(projectId.Trim(), "default", StringComparison.Ordinal))
            {
                return catalog.Default;
            }
            throw new InvalidOperationException($"Fixture target project '{projectId}' is not declared.");
        }
        if (catalog.Declared.Count == 1)
        {
            return catalog.Declared[0];
        }
        if (catalog.Declared.Count > 1)
        {
            throw new InvalidOperationException("Fixture suite requires 'projectId' when multiple projects are configured.");
        }
        return catalog.Default;
    }

    private static TelemetryEngineOptions CloneForFixtureExecution(TelemetryEngineOptions source) => new()
    {
        ClickHouseConnectionString = source.ClickHouseConnectionString,
        ClusterName = source.ClusterName,
        WriteAheadLogDirectory = source.WriteAheadLogDirectory,
        EnableAsyncInsert = false,
        EnableWireCompression = source.EnableWireCompression,
        RetentionDays = source.RetentionDays,
        EventTypeRetention = source.EventTypeRetention,
        BackfillRollups = false,
        BackfillSessionsPerSlice = 1,
        ConnectionPoolSize = source.ConnectionPoolSize,
        UnpooledConnectionLimit = source.UnpooledConnectionLimit,
        WriteConnectionPoolSize = source.WriteConnectionPoolSize,
        ProbeConnectionPoolSize = source.ProbeConnectionPoolSize,
        MaintenanceConnectionPoolSize = source.MaintenanceConnectionPoolSize,
        ConnectionAcquireTimeoutSeconds = source.ConnectionAcquireTimeoutSeconds,
        ProbeTimeoutSeconds = source.ProbeTimeoutSeconds,
        ConnectionMaxIdleSeconds = source.ConnectionMaxIdleSeconds,
        MaxQueryLimit = source.MaxQueryLimit,
        DefaultSessionQueryRangeHours = source.DefaultSessionQueryRangeHours,
        QueryMaxExecutionSeconds = source.QueryMaxExecutionSeconds,
        QueryMaxRowsToRead = source.QueryMaxRowsToRead,
        QueryMaxBytesToRead = source.QueryMaxBytesToRead,
        EnableAnalyticsRollupPlanning = source.EnableAnalyticsRollupPlanning,
        AnalyticsRollupSourceIsAppendOnly = source.AnalyticsRollupSourceIsAppendOnly,
        AliasEventType = source.AliasEventType,
        ServerEventTypes = source.ServerEventTypes,
        PublicKeyTimestampToleranceSeconds = source.PublicKeyTimestampToleranceSeconds,
    };

    private static string SanitizePrefix(string raw)
    {
        char[] buf = raw.Select(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_' ? ch : '_').ToArray();
        string cleaned = new(buf);
        return cleaned.Length > 32 ? cleaned[..32] : cleaned;
    }

    private static async Task CleanupFixtureProjectAsync(
        ClickHouseConnectionFactory connections,
        RollupRegistry rollups,
        string effectiveProjectId)
    {
        try
        {
            await using PooledClickHouseConnection lease =
                await connections.AcquireAsync(ClickHouseWorkload.Maintenance, CancellationToken.None);
            string[] statements =
            [
                "ALTER TABLE nealytics_core.global_events DELETE WHERE project_id = {p:String} SETTINGS mutations_sync = 2",
                "ALTER TABLE nealytics_core.tenant_attributes DELETE WHERE project_id = {p:String} SETTINGS mutations_sync = 2",
                "ALTER TABLE nealytics_core.reference_attributes DELETE WHERE project_id = {p:String} SETTINGS mutations_sync = 2",
            ];
            foreach (string stmt in statements)
            {
                await ExecuteDeleteAsync(lease, stmt, effectiveProjectId);
            }
            foreach (Rollup r in rollups.Declared)
            {
                await ExecuteDeleteAsync(
                    lease,
                    $"ALTER TABLE nealytics_core.{r.TableName} DELETE WHERE project_id = {{p:String}} SETTINGS mutations_sync = 2",
                    effectiveProjectId);
            }
        }
        catch
        {
        }
    }

    private static async Task ExecuteDeleteAsync(PooledClickHouseConnection lease, string sql, string projectId)
    {
        await using Octonica.ClickHouseClient.ClickHouseCommand cmd = lease.Connection.CreateCommand(sql);
        cmd.Parameters.AddWithValue("p", projectId);
        await cmd.ExecuteNonQueryAsync(CancellationToken.None);
    }
}
