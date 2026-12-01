namespace Nealytics.Engine.Features.PostgresCdc;

using System;
using System.Collections.Generic;

public sealed record PostgresCdcTableProgress(
    string Schema,
    string Table,
    string SnapshotStatus,
    string[] LastKeys);

public sealed record PostgresCdcSourceCheckpoint(
    string Name,
    ulong ConfirmedFlushLsn,
    List<PostgresCdcTableProgress> Tables,
    DateTime UpdatedAtUtc);

public sealed record PostgresCdcCheckpointState(int Version, List<PostgresCdcSourceCheckpoint> Sources);

public sealed record PostgresCdcCheckpointEnvelope(int Version, string Checksum, PostgresCdcCheckpointState State);

public sealed record PostgresCdcSourceHealthResponse(
    string Name,
    string ProjectId,
    string State,
    string ConfirmedFlushLsn,
    long SnapshotRowsProcessed,
    long LogicalTransactionsCommitted,
    string? Issue,
    DateTime ChangedAtUtc);

public sealed record PostgresCdcSourceListResponse(PostgresCdcSourceHealthResponse[] Sources);
