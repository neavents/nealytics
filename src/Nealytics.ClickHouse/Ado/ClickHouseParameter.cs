namespace Nealytics.ClickHouse;

using System;
using System.Collections;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

public sealed class ClickHouseParameter : DbParameter
{
    private string _parameterName = string.Empty;

    public override DbType DbType { get; set; } = DbType.Object;

    public ClickHouseDbType ClickHouseDbType { get; set; } = ClickHouseDbType.String;

    public override ParameterDirection Direction { get; set; } = ParameterDirection.Input;

    public override bool IsNullable { get; set; }

    [AllowNull]
    public override string ParameterName
    {
        get => _parameterName;
        set => _parameterName = value ?? string.Empty;
    }

    public override int Size { get; set; }

    [AllowNull]
    public override string SourceColumn { get; set; } = string.Empty;

    public override bool SourceColumnNullMapping { get; set; }

    public override object? Value { get; set; }

    public override void ResetDbType()
    {
        DbType = DbType.Object;
        ClickHouseDbType = ClickHouseDbType.String;
    }
}

public sealed class ClickHouseParameterCollection : DbParameterCollection
{
    private readonly List<ClickHouseParameter> _items = [];

    public override int Count => _items.Count;

    public override object SyncRoot => ((ICollection)_items).SyncRoot;

    public ClickHouseParameter Add(ClickHouseParameter parameter)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        _items.Add(parameter);
        return parameter;
    }

    public ClickHouseParameter AddWithValue(string parameterName, object? value)
    {
        ArgumentException.ThrowIfNullOrEmpty(parameterName);
        ClickHouseParameter parameter = new()
        {
            ParameterName = parameterName,
            Value = value,
        };
        _items.Add(parameter);
        return parameter;
    }

    public ClickHouseParameter AddWithValue(string parameterName, ClickHouseDbType dbType, object? value)
    {
        ArgumentException.ThrowIfNullOrEmpty(parameterName);
        ClickHouseParameter parameter = new()
        {
            ParameterName = parameterName,
            ClickHouseDbType = dbType,
            Value = value,
        };
        _items.Add(parameter);
        return parameter;
    }

    public override int Add(object value)
    {
        if (value is not ClickHouseParameter p)
        {
            throw new ArgumentException("Value must be a ClickHouseParameter.", nameof(value));
        }
        _items.Add(p);
        return _items.Count - 1;
    }

    public override void AddRange(Array values)
    {
        ArgumentNullException.ThrowIfNull(values);
        foreach (object? item in values)
        {
            if (item is not ClickHouseParameter p)
            {
                throw new ArgumentException("All elements must be ClickHouseParameter instances.", nameof(values));
            }
            _items.Add(p);
        }
    }

    public override void Clear() => _items.Clear();

    public override bool Contains(object value) => value is ClickHouseParameter p && _items.Contains(p);

    public override bool Contains(string value) => IndexOf(value) >= 0;

    public override void CopyTo(Array array, int index) => ((ICollection)_items).CopyTo(array, index);

    public override IEnumerator GetEnumerator() => _items.GetEnumerator();

    internal IReadOnlyList<ClickHouseParameter> Items => _items;

    protected override DbParameter GetParameter(int index) => _items[index];

    protected override DbParameter GetParameter(string parameterName)
    {
        int idx = IndexOf(parameterName);
        if (idx < 0)
        {
            throw new KeyNotFoundException($"ClickHouse parameter '{parameterName}' not found.");
        }
        return _items[idx];
    }

    public override int IndexOf(object value) => value is ClickHouseParameter p ? _items.IndexOf(p) : -1;

    public override int IndexOf(string parameterName)
    {
        for (int i = 0; i < _items.Count; i++)
        {
            if (string.Equals(_items[i].ParameterName, parameterName, StringComparison.Ordinal))
            {
                return i;
            }
        }
        return -1;
    }

    public override void Insert(int index, object value)
    {
        if (value is not ClickHouseParameter p)
        {
            throw new ArgumentException("Value must be a ClickHouseParameter.", nameof(value));
        }
        _items.Insert(index, p);
    }

    public override void Remove(object value)
    {
        if (value is ClickHouseParameter p)
        {
            _items.Remove(p);
        }
    }

    public override void RemoveAt(int index) => _items.RemoveAt(index);

    public override void RemoveAt(string parameterName)
    {
        int idx = IndexOf(parameterName);
        if (idx >= 0)
        {
            _items.RemoveAt(idx);
        }
    }

    protected override void SetParameter(int index, DbParameter value)
    {
        if (value is not ClickHouseParameter p)
        {
            throw new ArgumentException("Value must be a ClickHouseParameter.", nameof(value));
        }
        _items[index] = p;
    }

    protected override void SetParameter(string parameterName, DbParameter value)
    {
        int idx = IndexOf(parameterName);
        if (idx < 0)
        {
            throw new KeyNotFoundException($"ClickHouse parameter '{parameterName}' not found.");
        }
        SetParameter(idx, value);
    }
}
