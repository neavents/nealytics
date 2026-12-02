namespace Nealytics.Engine.Features.GetSchema;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Nealytics.Engine.Infrastructure.Query;
using Nealytics.Engine.Infrastructure.Storage;
using Nealytics.ClickHouse;

public sealed class GetEventTypesQuery
{
    internal const int MaxEventTypes = 200;
    internal const int LookbackDays = 30;

    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(5);

    private readonly ClickHouseConnectionFactory _connectionFactory;
    private readonly ConcurrentDictionary<string, (DateTime ExpiresAt, IReadOnlyList<SchemaEventType> Types)> _cache =
        new(StringComparer.Ordinal);

    public GetEventTypesQuery(ClickHouseConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    internal const string Sql =
        "SELECT event_type, count() AS event_count FROM nealytics_core.global_events "
        + "WHERE project_id = {projectId:String} AND tenant_id = {tenantId:String} "
        + "AND timestamp >= {fromTimestamp:DateTime64} "
        + "GROUP BY event_type ORDER BY event_count DESC LIMIT {limit:Int32}";

    internal static string SqlFor(TenantSet? set) =>
        set is null
            ? Sql
            : Sql.Replace("tenant_id = {tenantId:String}", "tenant_id IN (" + ScopeClause.TenantMembers + ")", StringComparison.Ordinal);

    public Task<IReadOnlyList<SchemaEventType>> ExecuteAsync(
        string projectId, string tenantId, DateTime nowUtc, CancellationToken cancellationToken) =>
        ExecuteAsync(projectId, tenantId, null, nowUtc, cancellationToken);

    public async Task<IReadOnlyList<SchemaEventType>> ExecuteAsync(
        string projectId, string tenantId, TenantSet? set, DateTime nowUtc, CancellationToken cancellationToken)
    {
        string key = projectId + "\0" + (set is TenantSet members ? "set\0" + members.Describe() : tenantId);

        if (_cache.TryGetValue(key, out (DateTime ExpiresAt, IReadOnlyList<SchemaEventType> Types) cached)
            && cached.ExpiresAt > nowUtc)
        {
            return cached.Types;
        }

        List<SchemaEventType> types = [];

        await using PooledClickHouseConnection lease =
            await _connectionFactory.AcquireAsync(cancellationToken);

        await using ClickHouseCommand command = lease.Connection.CreateCommand();
        command.CommandText = SqlFor(set);
        command.Parameters.Add(new ClickHouseParameter { ParameterName = "projectId", Value = projectId });
        command.Parameters.Add(new ClickHouseParameter { ParameterName = "tenantId", Value = tenantId });

        if (set is TenantSet scoped)
        {
            command.Parameters.Add(new ClickHouseParameter { ParameterName = "tenantSetAttribute", Value = scoped.Attribute });
            command.Parameters.Add(new ClickHouseParameter { ParameterName = "tenantSetValue", Value = scoped.Value });
        }
        command.Parameters.Add(new ClickHouseParameter
        {
            ParameterName = "fromTimestamp",
            Value = nowUtc.AddDays(-LookbackDays),
        });
        command.Parameters.Add(new ClickHouseParameter { ParameterName = "limit", Value = MaxEventTypes });

        await using DbDataReader reader = await command.ExecuteReaderAsync(cancellationToken);

        while (await reader.ReadAsync(cancellationToken))
        {
            types.Add(new SchemaEventType
            {
                Name = reader.GetString(0),
                Count = Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture),
            });
        }

        _cache[key] = (nowUtc.Add(CacheLifetime), types);
        return types;
    }
}
