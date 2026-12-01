namespace Nealytics.Engine.Features.PostgresCdc;

using System;
using System.Threading;
using System.Threading.Tasks;
using Nealytics.Engine.Infrastructure.Networking.PostgresWire;

internal interface IPostgresQuerySession : IAsyncDisposable
{
    Task<PostgresQueryResult> QueryAsync(string sql, int maxRows, CancellationToken cancellationToken);
}

internal interface IPostgresReplicationSession : IAsyncDisposable
{
    Task<(string SystemId, PostgresLsn XLogPos)> IdentifySystemAsync(CancellationToken cancellationToken);
    Task<PostgresLsn?> EnsureLogicalSlotAsync(string slotName, bool autoCreateSlot, CancellationToken cancellationToken);
    Task StartReplicationAsync(string slotName, PostgresLsn startLsn, string publicationName, CancellationToken cancellationToken);
    Task<PostgresReplicationCopyMessage?> ReadCopyMessageAsync(CancellationToken cancellationToken);
    Task SendStandbyStatusUpdateAsync(PostgresLsn writeLsn, PostgresLsn flushLsn, PostgresLsn applyLsn, DateTime utcNow, bool replyRequested, CancellationToken cancellationToken);
    Task SendCopyDoneAndTerminateAsync(CancellationToken cancellationToken);
}

internal interface IPostgresCdcSessionFactory
{
    Task<IPostgresQuerySession> ConnectQueryAsync(CompiledPostgresCdcSource source, CancellationToken cancellationToken);
    Task<IPostgresReplicationSession> ConnectReplicationAsync(CompiledPostgresCdcSource source, CancellationToken cancellationToken);
}

internal sealed class WirePostgresCdcSessionFactory : IPostgresCdcSessionFactory
{
    public async Task<IPostgresQuerySession> ConnectQueryAsync(
        CompiledPostgresCdcSource source,
        CancellationToken cancellationToken)
    {
        PostgresWireConnection conn = await PostgresWireConnection.ConnectAsync(
            source.Host,
            source.Port,
            source.Database,
            source.Username,
            source.Password,
            source.SslMode,
            source.SslCaLocation,
            replication: false,
            cancellationToken);
        return new WireQuerySession(conn);
    }

    public async Task<IPostgresReplicationSession> ConnectReplicationAsync(
        CompiledPostgresCdcSource source,
        CancellationToken cancellationToken)
    {
        PostgresWireConnection conn = await PostgresWireConnection.ConnectAsync(
            source.Host,
            source.Port,
            source.Database,
            source.Username,
            source.Password,
            source.SslMode,
            source.SslCaLocation,
            replication: true,
            cancellationToken);
        return new WireReplicationSession(conn);
    }

    private sealed class WireQuerySession(PostgresWireConnection conn) : IPostgresQuerySession
    {
        public Task<PostgresQueryResult> QueryAsync(string sql, int maxRows, CancellationToken cancellationToken) =>
            conn.QueryAsync(sql, maxRows, cancellationToken);

        public ValueTask DisposeAsync() => conn.DisposeAsync();
    }

    private sealed class WireReplicationSession(PostgresWireConnection conn) : IPostgresReplicationSession
    {
        public Task<(string SystemId, PostgresLsn XLogPos)> IdentifySystemAsync(CancellationToken cancellationToken) =>
            conn.IdentifySystemAsync(cancellationToken);

        public Task<PostgresLsn?> EnsureLogicalSlotAsync(string slotName, bool autoCreateSlot, CancellationToken cancellationToken) =>
            conn.EnsureLogicalSlotAsync(slotName, autoCreateSlot, cancellationToken);

        public Task StartReplicationAsync(string slotName, PostgresLsn startLsn, string publicationName, CancellationToken cancellationToken) =>
            conn.StartReplicationAsync(slotName, startLsn, publicationName, cancellationToken);

        public Task<PostgresReplicationCopyMessage?> ReadCopyMessageAsync(CancellationToken cancellationToken) =>
            conn.ReadCopyMessageAsync(cancellationToken);

        public Task SendStandbyStatusUpdateAsync(PostgresLsn writeLsn, PostgresLsn flushLsn, PostgresLsn applyLsn, DateTime utcNow, bool replyRequested, CancellationToken cancellationToken) =>
            conn.SendStandbyStatusUpdateAsync(writeLsn, flushLsn, applyLsn, utcNow, replyRequested, cancellationToken);

        public Task SendCopyDoneAndTerminateAsync(CancellationToken cancellationToken) =>
            conn.SendCopyDoneAndTerminateAsync(cancellationToken);

        public ValueTask DisposeAsync() => conn.DisposeAsync();
    }
}
