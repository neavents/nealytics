namespace Nealytics.Engine.Infrastructure.Configuration;

using Nealytics.Engine.Infrastructure.Query;

public sealed record ProjectContext(
    string? ProjectId,
    DimensionRegistry Dimensions,
    MeasureRegistry Measures,
    TenantAttributeRegistry TenantAttributes,
    ComputedDimensionRegistry ComputedDimensions,
    QueryColumns Columns,
    AnalyticsColumns Analytics,
    NamedMetricRegistry NamedMetrics,
    EventSegmentRegistry EventSegments,
    SavedReportRegistry SavedReports,
    RollupRegistry Rollups,
    ActorCohortRegistry? ActorCohorts = null,
    ReferenceTableRegistry? ReferenceTables = null)
{
    internal static ProjectContext Compile(string projectId, TelemetryEngineOptions options)
    {
        DimensionRegistry dimensions = new(options);
        MeasureRegistry measures = new(options, dimensions);
        TenantAttributeRegistry attributes = new(options);
        ComputedDimensionRegistry computed = new(options, dimensions, measures);
        ReferenceTableRegistry references = new(options, dimensions);
        QueryColumns columns = new(dimensions, attributes, null, references);
        AnalyticsColumns analytics = new(new QueryColumns(dimensions, attributes, computed, references));
        NamedMetricRegistry metrics = new(options, measures, analytics.Value);
        EventSegmentRegistry segments = new(options, analytics.Value, measures);
        ActorCohortRegistry cohorts = new(options, analytics.Value, measures);
        SavedReportRegistry reports = new(options, metrics, segments, cohorts);
        RollupRegistry rollups = new(options, dimensions, measures, attributes);
        return new ProjectContext(projectId, dimensions, measures, attributes, computed, columns, analytics,
            metrics, segments, reports, rollups, cohorts, references);
    }
}

public sealed record StorageSchema(
    DimensionRegistry Dimensions,
    MeasureRegistry Measures,
    TenantAttributeRegistry TenantAttributes,
    RollupRegistry Rollups,
    ReferenceTableRegistry? ReferenceTables = null);
