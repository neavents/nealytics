namespace Nealytics.Engine.Infrastructure.Storage.Wal;

using System;
using System.Collections.Generic;
using System.Threading.Tasks;

internal interface IBatchWalFile : IWalFile
{
    ValueTask WriteAndFlushAsync(IReadOnlyList<ReadOnlyMemory<byte>> segments, int totalBytes);
}
