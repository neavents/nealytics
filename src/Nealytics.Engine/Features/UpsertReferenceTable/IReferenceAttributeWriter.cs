namespace Nealytics.Engine.Features.UpsertReferenceTable;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

public interface IReferenceAttributeWriter
{
    Task WriteAsync(
        string projectId,
        IReadOnlyList<ReferenceAttributeRow> rows,
        DateTime updatedAt,
        CancellationToken cancellationToken);
}
