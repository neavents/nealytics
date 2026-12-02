namespace Nealytics.ClickHouse.Types;

using System;
using System.Collections.Generic;

internal sealed record ClickHouseColumnSchema(string Name, string RawType, ClickHouseTypeDescriptor Descriptor);

internal sealed class ClickHouseBlock : IDisposable
{
    public ClickHouseBlock(
        int rowCount,
        IReadOnlyList<ClickHouseColumnSchema> schemas,
        IReadOnlyList<IClickHouseColumn> columns)
    {
        RowCount = rowCount;
        Schemas = schemas;
        Columns = columns;
    }

    public int RowCount { get; }

    public IReadOnlyList<ClickHouseColumnSchema> Schemas { get; }

    public IReadOnlyList<IClickHouseColumn> Columns { get; }

    public static ClickHouseBlock Empty { get; } = new(0, Array.Empty<ClickHouseColumnSchema>(), Array.Empty<IClickHouseColumn>());

    public void Dispose()
    {
        for (int i = 0; i < Columns.Count; i++)
        {
            Columns[i].Dispose();
        }
    }
}
