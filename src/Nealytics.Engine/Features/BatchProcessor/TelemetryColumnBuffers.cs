namespace Nealytics.Engine.Features.BatchProcessor;

using System;
using System.Buffers;
using System.Collections.Generic;
using Nealytics.ClickHouse.Types;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Serialization;

internal sealed class TelemetryColumnBuffers : IDisposable
{
    private readonly int _count;
    private readonly TelemetryColumnLayout _layout;
    private readonly DimensionColumnBuffer[] _dimensionBuffers;
    private readonly MeasureColumnBuffer[] _measureBuffers;
    private bool _disposed;

    internal readonly Guid[] EventIds;
    internal readonly string[] ProjectIds;
    internal readonly string[] TenantIds;
    internal readonly string[] SessionIds;
    internal readonly string?[] UserIds;
    internal readonly string[] EventTypes;
    internal readonly string?[] ObjectIds;
    internal readonly uint[] Seqs;
    internal readonly string[] TrafficClasses;
    internal readonly string[] PagePaths;
    internal readonly string[] Referrers;
    internal readonly DateTimeOffset[] IngestedAts;
    internal readonly string[] DeviceClasses;
    internal readonly string[] OperatingSystems;
    internal readonly string[] Browsers;
    internal readonly string[] Countries;
    internal readonly string[] MetadataJsons;
    internal readonly DateTimeOffset[] Timestamps;

    internal TelemetryColumnBuffers(int count, TelemetryColumnLayout layout)
    {
        _count = count;
        _layout = layout;

        EventIds = ArrayPool<Guid>.Shared.Rent(count);
        ProjectIds = ArrayPool<string>.Shared.Rent(count);
        TenantIds = ArrayPool<string>.Shared.Rent(count);
        SessionIds = ArrayPool<string>.Shared.Rent(count);
        UserIds = ArrayPool<string?>.Shared.Rent(count);
        EventTypes = ArrayPool<string>.Shared.Rent(count);
        ObjectIds = ArrayPool<string?>.Shared.Rent(count);
        Seqs = ArrayPool<uint>.Shared.Rent(count);
        TrafficClasses = ArrayPool<string>.Shared.Rent(count);
        PagePaths = ArrayPool<string>.Shared.Rent(count);
        Referrers = ArrayPool<string>.Shared.Rent(count);
        IngestedAts = ArrayPool<DateTimeOffset>.Shared.Rent(count);
        DeviceClasses = ArrayPool<string>.Shared.Rent(count);
        OperatingSystems = ArrayPool<string>.Shared.Rent(count);
        Browsers = ArrayPool<string>.Shared.Rent(count);
        Countries = ArrayPool<string>.Shared.Rent(count);
        MetadataJsons = ArrayPool<string>.Shared.Rent(count);
        Timestamps = ArrayPool<DateTimeOffset>.Shared.Rent(count);

        _dimensionBuffers = new DimensionColumnBuffer[layout.Dimensions.Count];
        for (int i = 0; i < layout.Dimensions.Count; i++)
        {
            _dimensionBuffers[i] = DimensionColumnBuffer.Create(layout.Dimensions[i], count);
        }

        _measureBuffers = new MeasureColumnBuffer[layout.Measures.Count];
        for (int i = 0; i < layout.Measures.Count; i++)
        {
            _measureBuffers[i] = MeasureColumnBuffer.Create(layout.Measures[i], count);
        }
    }

    internal IReadOnlyList<DimensionColumnBuffer> DimensionBuffers => _dimensionBuffers;

    internal IReadOnlyList<MeasureColumnBuffer> MeasureBuffers => _measureBuffers;

    internal void Fill(IReadOnlyList<GlobalTelemetryPayload> batch, DateTimeOffset? frozenIngestedAt = null)
    {
        DateTimeOffset ingestedAt = frozenIngestedAt ?? DateTimeOffset.UtcNow;

        for (int i = 0; i < _count; i++)
        {
            GlobalTelemetryPayload payload = batch[i];

            EventIds[i] = payload.EventId;
            ProjectIds[i] = payload.ProjectId;
            TenantIds[i] = payload.TenantId;
            SessionIds[i] = payload.SessionId ?? string.Empty;
            UserIds[i] = payload.UserId;
            EventTypes[i] = payload.EventType;
            ObjectIds[i] = payload.ObjectId;
            Seqs[i] = payload.Seq;

            TrafficClasses[i] = string.IsNullOrEmpty(payload.TrafficClass) ? "normal" : payload.TrafficClass;
            PagePaths[i] = payload.PagePath ?? string.Empty;
            Referrers[i] = payload.Referrer ?? string.Empty;

            IngestedAts[i] = ingestedAt;

            DeviceClasses[i] = payload.DeviceClass ?? string.Empty;
            OperatingSystems[i] = payload.Os ?? string.Empty;
            Browsers[i] = payload.Browser ?? string.Empty;
            Countries[i] = payload.Country ?? string.Empty;

            MetadataJsons[i] = payload.MetadataJson;
            Timestamps[i] = TelemetryInsertMath.ToClickHouseTimestamp(payload.Timestamp);

            Dictionary<string, string>? dimensions = payload.Dimensions;
            for (int d = 0; d < _dimensionBuffers.Length; d++)
            {
                DimensionColumnBuffer buffer = _dimensionBuffers[d];
                string? value = null;
                dimensions?.TryGetValue(buffer.Dimension.Name, out value);
                buffer.Set(i, value);
            }

            Dictionary<string, string>? measures = payload.Measures;
            for (int m = 0; m < _measureBuffers.Length; m++)
            {
                MeasureColumnBuffer buffer = _measureBuffers[m];
                string? value = null;
                measures?.TryGetValue(buffer.Measure.Name, out value);
                buffer.Set(i, value);
            }
        }
    }

    internal Dictionary<string, IClickHouseColumnSource> BuildColumnSources()
    {
        Dictionary<string, IClickHouseColumnSource> columns = new(_layout.ColumnNames.Count, StringComparer.Ordinal)
        {
            ["event_id"] = ClickHouseColumnSources.Uuid("event_id", EventIds.AsMemory(0, _count)),
            ["project_id"] = ClickHouseColumnSources.String("project_id", ProjectIds.AsMemory(0, _count)),
            ["tenant_id"] = ClickHouseColumnSources.String("tenant_id", TenantIds.AsMemory(0, _count)),
            ["session_id"] = ClickHouseColumnSources.String("session_id", SessionIds.AsMemory(0, _count)),
            ["user_id"] = ClickHouseColumnSources.NullableString("user_id", UserIds.AsMemory(0, _count)),
            ["event_type"] = ClickHouseColumnSources.String("event_type", EventTypes.AsMemory(0, _count)),
            ["object_id"] = ClickHouseColumnSources.NullableString("object_id", ObjectIds.AsMemory(0, _count)),
            ["seq"] = ClickHouseColumnSources.UInt32("seq", Seqs.AsMemory(0, _count)),
            ["traffic_class"] = ClickHouseColumnSources.String("traffic_class", TrafficClasses.AsMemory(0, _count)),
            ["page_path"] = ClickHouseColumnSources.String("page_path", PagePaths.AsMemory(0, _count)),
            ["referrer"] = ClickHouseColumnSources.String("referrer", Referrers.AsMemory(0, _count)),
            ["ingested_at"] = ClickHouseColumnSources.DateTimeOffset("ingested_at", IngestedAts.AsMemory(0, _count)),
            ["device_class"] = ClickHouseColumnSources.String("device_class", DeviceClasses.AsMemory(0, _count)),
            ["os"] = ClickHouseColumnSources.String("os", OperatingSystems.AsMemory(0, _count)),
            ["browser"] = ClickHouseColumnSources.String("browser", Browsers.AsMemory(0, _count)),
            ["country"] = ClickHouseColumnSources.String("country", Countries.AsMemory(0, _count)),
            ["metadata_json"] = ClickHouseColumnSources.String("metadata_json", MetadataJsons.AsMemory(0, _count)),
            ["timestamp"] = ClickHouseColumnSources.DateTimeOffset("timestamp", Timestamps.AsMemory(0, _count)),
        };

        for (int i = 0; i < _dimensionBuffers.Length; i++)
        {
            DimensionColumnBuffer buffer = _dimensionBuffers[i];
            columns[buffer.Dimension.Name] = buffer.BuildColumnSource(_count);
        }

        for (int i = 0; i < _measureBuffers.Length; i++)
        {
            MeasureColumnBuffer buffer = _measureBuffers[i];
            columns[buffer.Measure.Name] = buffer.BuildColumnSource(_count);
        }

        return columns;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        ArrayPool<Guid>.Shared.Return(EventIds);
        ArrayPool<string>.Shared.Return(ProjectIds, true);
        ArrayPool<string>.Shared.Return(TenantIds, true);
        ArrayPool<string>.Shared.Return(SessionIds, true);
        ArrayPool<string?>.Shared.Return(UserIds, true);
        ArrayPool<string>.Shared.Return(EventTypes, true);
        ArrayPool<string?>.Shared.Return(ObjectIds, true);
        ArrayPool<uint>.Shared.Return(Seqs);
        ArrayPool<string>.Shared.Return(TrafficClasses, true);
        ArrayPool<string>.Shared.Return(PagePaths, true);
        ArrayPool<string>.Shared.Return(Referrers, true);
        ArrayPool<DateTimeOffset>.Shared.Return(IngestedAts);
        ArrayPool<string>.Shared.Return(DeviceClasses, true);
        ArrayPool<string>.Shared.Return(OperatingSystems, true);
        ArrayPool<string>.Shared.Return(Browsers, true);
        ArrayPool<string>.Shared.Return(Countries, true);
        ArrayPool<string>.Shared.Return(MetadataJsons, true);
        ArrayPool<DateTimeOffset>.Shared.Return(Timestamps);

        for (int i = 0; i < _dimensionBuffers.Length; i++)
        {
            _dimensionBuffers[i].Dispose();
        }

        for (int i = 0; i < _measureBuffers.Length; i++)
        {
            _measureBuffers[i].Dispose();
        }
    }
}
