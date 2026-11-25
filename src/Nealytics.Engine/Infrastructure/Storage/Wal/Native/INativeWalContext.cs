namespace Nealytics.Engine.Infrastructure.Storage.Wal.Native;

using System;

internal interface INativeWalContext : IDisposable
{
    bool IsFileRegistered { get; }

    bool IsBufferRegistered { get; }

    void Append(ReadOnlyMemory<byte> record);

    bool TryGetStagingBuffer(int requiredBytes, out Span<byte> buffer);

    void CommitFlush(int stagedBytes);

    void Flush();

    void Truncate();
}
