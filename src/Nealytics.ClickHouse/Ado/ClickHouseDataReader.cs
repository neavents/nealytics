namespace Nealytics.ClickHouse;

using System;
using System.Collections;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Nealytics.ClickHouse.IO;
using Nealytics.ClickHouse.Types;

public sealed class ClickHouseDataReader : DbDataReader
{
    private readonly ClickHouseWireSession _session;
    private readonly string _queryText;
    private readonly CancellationTokenSource? _linkedCts;
    private readonly CancellationTokenSource? _timeoutCts;
    private ClickHouseBlock? _currentBlock;
    private ClickHouseBlock? _pendingBlock;
    private IReadOnlyList<ClickHouseColumnSchema> _schemas = Array.Empty<ClickHouseColumnSchema>();
    private int _rowIndex = -1;
    private bool _endOfStream;
    private bool _closed;

    internal ClickHouseDataReader(
        ClickHouseWireSession session,
        string queryText,
        CancellationTokenSource? linkedCts,
        CancellationTokenSource? timeoutCts)
    {
        _session = session;
        _queryText = queryText;
        _linkedCts = linkedCts;
        _timeoutCts = timeoutCts;
    }

    internal async ValueTask InitializeSchemaAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                ClickHouseBlock? block = await _session.ReadNextBlockAsync(_queryText, cancellationToken).ConfigureAwait(false);
                if (block is null)
                {
                    _endOfStream = true;
                    return;
                }

                if (block.RowCount > 0)
                {
                    _schemas = block.Schemas;
                    _pendingBlock = block;
                    return;
                }

                if (_schemas.Count == 0 && block.Schemas.Count > 0)
                {
                    _schemas = block.Schemas;
                }
                block.Dispose();
            }
        }
        catch (Nealytics.ClickHouse.Exceptions.ClickHouseServerException)
        {
            _endOfStream = true;
            throw;
        }
    }

    public override int FieldCount => _schemas.Count;

    public override bool HasRows => _pendingBlock is { RowCount: > 0 } || _currentBlock is { RowCount: > 0 };

    public override bool IsClosed => _closed;

    public override int Depth => 0;

    public override int RecordsAffected => -1;

    public override object this[int ordinal] => GetValue(ordinal);

    public override object this[string name] => GetValue(GetOrdinal(name));

    public override string GetName(int ordinal) => _schemas[ordinal].Name;

    public override string GetDataTypeName(int ordinal) => _schemas[ordinal].RawType;

    [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicFields)]
    public override Type GetFieldType(int ordinal) => _schemas[ordinal].Descriptor.Kind switch
    {
        ClickHouseTypeKind.Bool => typeof(bool),
        ClickHouseTypeKind.UInt8 => typeof(byte),
        ClickHouseTypeKind.Int8 => typeof(sbyte),
        ClickHouseTypeKind.UInt16 => typeof(ushort),
        ClickHouseTypeKind.Int16 => typeof(short),
        ClickHouseTypeKind.UInt32 => typeof(uint),
        ClickHouseTypeKind.Int32 => typeof(int),
        ClickHouseTypeKind.UInt64 => typeof(ulong),
        ClickHouseTypeKind.Int64 => typeof(long),
        ClickHouseTypeKind.Int128 => typeof(Int128),
        ClickHouseTypeKind.UInt128 => typeof(UInt128),
        ClickHouseTypeKind.Float32 => typeof(float),
        ClickHouseTypeKind.Float64 => typeof(double),
        ClickHouseTypeKind.Uuid => typeof(Guid),
        ClickHouseTypeKind.IPv4 or ClickHouseTypeKind.IPv6 => typeof(IPAddress),
        ClickHouseTypeKind.Date or ClickHouseTypeKind.Date32 or ClickHouseTypeKind.DateTime or ClickHouseTypeKind.DateTime64 => typeof(DateTime),
        ClickHouseTypeKind.Decimal32 or ClickHouseTypeKind.Decimal64 or ClickHouseTypeKind.Decimal128 => typeof(decimal),
        ClickHouseTypeKind.Array or ClickHouseTypeKind.Map or ClickHouseTypeKind.Tuple => typeof(object[]),
        _ => typeof(string),
    };

    public override int GetOrdinal(string name)
    {
        for (int i = 0; i < _schemas.Count; i++)
        {
            if (string.Equals(_schemas[i].Name, name, StringComparison.Ordinal))
            {
                return i;
            }
        }
        throw new IndexOutOfRangeException($"Column '{name}' does not exist in ClickHouse result.");
    }

    public override bool Read() => ReadAsync(CancellationToken.None).GetAwaiter().GetResult();

    public override async Task<bool> ReadAsync(CancellationToken cancellationToken)
    {
        if (_closed)
        {
            return false;
        }

        if (_currentBlock is not null && _rowIndex + 1 < _currentBlock.RowCount)
        {
            _rowIndex++;
            return true;
        }

        _currentBlock?.Dispose();
        _currentBlock = null;
        _rowIndex = -1;

        if (_pendingBlock is not null)
        {
            _currentBlock = _pendingBlock;
            _pendingBlock = null;
            _rowIndex = 0;
            return true;
        }

        if (_endOfStream)
        {
            return false;
        }

        while (true)
        {
            ClickHouseBlock? next = await _session.ReadNextBlockAsync(_queryText, cancellationToken).ConfigureAwait(false);
            if (next is null)
            {
                _endOfStream = true;
                return false;
            }

            if (next.RowCount > 0)
            {
                if (_schemas.Count == 0)
                {
                    _schemas = next.Schemas;
                }
                _currentBlock = next;
                _rowIndex = 0;
                return true;
            }

            next.Dispose();
        }
    }

    public override bool NextResult() => false;

    private IClickHouseColumn Col(int ordinal)
    {
        ClickHouseBlock? block = _currentBlock;
        if (block is null || _rowIndex < 0 || _rowIndex >= block.RowCount)
        {
            throw new InvalidOperationException("No current row in ClickHouseDataReader.");
        }
        return block.Columns[ordinal];
    }

    public override bool IsDBNull(int ordinal) => Col(ordinal).IsNull(_rowIndex);

    public ReadOnlySpan<byte> GetUtf8Span(int ordinal) => Col(ordinal).GetUtf8Span(_rowIndex);

    public override bool GetBoolean(int ordinal) => Col(ordinal).GetBoolean(_rowIndex);
    public override byte GetByte(int ordinal) => checked((byte)Col(ordinal).GetUInt64(_rowIndex));
    public override char GetChar(int ordinal) => throw new NotSupportedException();
    public override DateTime GetDateTime(int ordinal) => Col(ordinal).GetDateTime(_rowIndex);
    public DateTimeOffset GetDateTimeOffset(int ordinal) => Col(ordinal).GetDateTimeOffset(_rowIndex);
    public DateOnly GetDateOnly(int ordinal) => Col(ordinal).GetDateOnly(_rowIndex);
    public IPAddress GetIpAddress(int ordinal) => Col(ordinal).GetIpAddress(_rowIndex);
    public Int128 GetInt128(int ordinal) => Col(ordinal).GetInt128(_rowIndex);
    public UInt128 GetUInt128(int ordinal) => Col(ordinal).GetUInt128(_rowIndex);
    public override decimal GetDecimal(int ordinal) => Col(ordinal).GetDecimal(_rowIndex);
    public override double GetDouble(int ordinal) => Col(ordinal).GetDouble(_rowIndex);
    public override float GetFloat(int ordinal) => (float)Col(ordinal).GetDouble(_rowIndex);
    public override Guid GetGuid(int ordinal) => Col(ordinal).GetGuid(_rowIndex);
    public override short GetInt16(int ordinal) => checked((short)Col(ordinal).GetInt64(_rowIndex));
    public override int GetInt32(int ordinal) => checked((int)Col(ordinal).GetInt64(_rowIndex));
    public override long GetInt64(int ordinal) => Col(ordinal).GetInt64(_rowIndex);
    public override string GetString(int ordinal) => Col(ordinal).GetString(_rowIndex);
    public override object GetValue(int ordinal) => Col(ordinal).GetValue(_rowIndex);

    public override T GetFieldValue<T>(int ordinal)
    {
        if (typeof(T) == typeof(DateOnly))
        {
            return (T)(object)GetDateOnly(ordinal);
        }
        if (typeof(T) == typeof(DateTimeOffset))
        {
            return (T)(object)GetDateTimeOffset(ordinal);
        }
        if (typeof(T) == typeof(IPAddress))
        {
            return (T)(object)GetIpAddress(ordinal);
        }
        if (typeof(T) == typeof(Int128))
        {
            return (T)(object)GetInt128(ordinal);
        }
        if (typeof(T) == typeof(UInt128))
        {
            return (T)(object)GetUInt128(ordinal);
        }
        return (T)GetValue(ordinal);
    }

    public override int GetValues(object[] values)
    {
        int count = Math.Min(values.Length, FieldCount);
        for (int i = 0; i < count; i++)
        {
            values[i] = GetValue(i);
        }
        return count;
    }

    public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) =>
        throw new NotSupportedException();

    public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) =>
        throw new NotSupportedException();

    public override IEnumerator GetEnumerator() => new DbEnumerator(this, closeReader: false);

    public override void Close() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (_closed)
        {
            return;
        }
        _closed = true;

        _currentBlock?.Dispose();
        _currentBlock = null;
        _pendingBlock?.Dispose();
        _pendingBlock = null;

        if (!_endOfStream && !_session.IsBroken)
        {
            try
            {
                using CancellationTokenSource drainCts = new(TimeSpan.FromSeconds(5));
                while (true)
                {
                    ClickHouseBlock? trailing = await _session.ReadNextBlockAsync(_queryText, drainCts.Token).ConfigureAwait(false);
                    if (trailing is null)
                    {
                        _endOfStream = true;
                        break;
                    }
                    trailing.Dispose();
                }
            }
            catch (Nealytics.ClickHouse.Exceptions.ClickHouseServerException)
            {
                _endOfStream = true;
            }
            catch
            {
                _session.MarkBroken();
            }
        }

        _linkedCts?.Dispose();
        _timeoutCts?.Dispose();
    }
}
