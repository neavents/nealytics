namespace Nealytics.ClickHouse;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nealytics.ClickHouse.Exceptions;
using Nealytics.ClickHouse.IO;
using Nealytics.ClickHouse.Types;

public sealed class ClickHouseColumnWriter : IAsyncDisposable
{
    private readonly ClickHouseWireSession _session;
    private readonly ClickHouseBlock _schemaBlock;
    private readonly string _insertSql;
    private bool _ended;
    private bool _disposed;

    internal ClickHouseColumnWriter(ClickHouseWireSession session, ClickHouseBlock schemaBlock, string insertSql)
    {
        _session = session;
        _schemaBlock = schemaBlock;
        _insertSql = insertSql;
    }

    public async Task WriteTableAsync(
        IReadOnlyDictionary<string, object?> columns,
        int rowCount,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(columns);
        if (rowCount == 0)
        {
            return;
        }

        Dictionary<string, IClickHouseColumnSource> typed = new(columns.Count, StringComparer.Ordinal);
        foreach (KeyValuePair<string, object?> entry in columns)
        {
            typed[entry.Key] = ClickHouseBlockEncoder.WrapRawValue(entry.Key, entry.Value, rowCount);
        }

        await WriteColumnsAsync(typed, rowCount, cancellationToken).ConfigureAwait(false);
    }

    public async Task WriteTableAsync(
        IReadOnlyList<object?> columns,
        int rowCount,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(columns);
        if (columns.Count != _schemaBlock.Schemas.Count)
        {
            throw new ClickHouseException(
                ClickHouseErrorCodes.InvalidValue,
                $"Expected {_schemaBlock.Schemas.Count} columns, got {columns.Count}.");
        }

        if (rowCount == 0)
        {
            return;
        }

        Dictionary<string, IClickHouseColumnSource> typed = new(columns.Count, StringComparer.Ordinal);
        for (int i = 0; i < columns.Count; i++)
        {
            string name = _schemaBlock.Schemas[i].Name;
            typed[name] = ClickHouseBlockEncoder.WrapRawValue(name, columns[i], rowCount);
        }

        await WriteColumnsAsync(typed, rowCount, cancellationToken).ConfigureAwait(false);
    }

    public async Task WriteColumnsAsync(
        IReadOnlyDictionary<string, IClickHouseColumnSource> columns,
        int rowCount,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_ended)
        {
            throw new ClickHouseException(
                ClickHouseErrorCodes.InvalidConnectionState,
                "Cannot write blocks after EndWriteAsync has been called.");
        }

        if (rowCount <= 0)
        {
            return;
        }

        try
        {
            await _session.SendDataBlockAsync(_schemaBlock.Schemas, columns, rowCount, cancellationToken).ConfigureAwait(false);
        }
        catch (ClickHouseServerException)
        {
            throw;
        }
        catch
        {
            _session.MarkBroken();
            throw;
        }
    }

    public async Task EndWriteAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_ended)
        {
            return;
        }

        _ended = true;
        try
        {
            await _session.SendEmptyDataPacketAsync(cancellationToken).ConfigureAwait(false);

            while (true)
            {
                ClickHouseBlock? responseBlock = await _session.ReadNextBlockAsync(_insertSql, cancellationToken).ConfigureAwait(false);
                if (responseBlock is null)
                {
                    break;
                }
                responseBlock.Dispose();
            }
        }
        catch (ClickHouseServerException)
        {
            throw;
        }
        catch
        {
            _session.MarkBroken();
            throw;
        }
    }

    public ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _disposed = true;
            if (!_ended)
            {
                _session.MarkBroken();
            }
            _schemaBlock.Dispose();
        }
        return ValueTask.CompletedTask;
    }
}
