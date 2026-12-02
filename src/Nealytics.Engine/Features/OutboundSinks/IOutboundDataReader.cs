namespace Nealytics.Engine.Features.OutboundSinks;

using System.Threading;
using System.Threading.Tasks;
using Nealytics.Engine.Infrastructure.Serialization;

internal interface IOutboundDataReader
{
    Task<TabularTable> ReadAsync(
        string projectId,
        OutboundExportCreateRequest request,
        int maxRows,
        CancellationToken cancellationToken);
}
