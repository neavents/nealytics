namespace Nealytics.ClickHouse.Types;

using System;
using System.Collections.Generic;
using System.Globalization;
using Nealytics.ClickHouse.Exceptions;

internal enum ClickHouseTypeKind
{
    Bool,
    UInt8,
    UInt16,
    UInt32,
    UInt64,
    Int8,
    Int16,
    Int32,
    Int64,
    Float32,
    Float64,
    String,
    FixedString,
    Uuid,
    Date,
    Date32,
    DateTime,
    DateTime64,
    Decimal32,
    Decimal64,
    Decimal128,
    IPv4,
    IPv6,
    Int128,
    UInt128,
    Enum8,
    Enum16,
    Nullable,
    LowCardinality,
    Array,
    Tuple,
    Map,
}

internal sealed class ClickHouseTypeDescriptor
{
    public ClickHouseTypeDescriptor(
        ClickHouseTypeKind kind,
        string fullTypeName,
        int sizeOrPrecision = 0,
        int scale = 0,
        string? timeZone = null,
        IReadOnlyList<ClickHouseTypeDescriptor>? children = null,
        IReadOnlyDictionary<long, string>? enumValues = null)
    {
        Kind = kind;
        FullTypeName = fullTypeName;
        SizeOrPrecision = sizeOrPrecision;
        Scale = scale;
        TimeZone = timeZone;
        Children = children ?? Array.Empty<ClickHouseTypeDescriptor>();
        EnumValues = enumValues;
    }

    public ClickHouseTypeKind Kind { get; }

    public string FullTypeName { get; }

    public int SizeOrPrecision { get; }

    public int Scale { get; }

    public string? TimeZone { get; }

    public IReadOnlyList<ClickHouseTypeDescriptor> Children { get; }

    public IReadOnlyDictionary<long, string>? EnumValues { get; }

    public static ClickHouseTypeDescriptor Parse(string rawType)
    {
        if (string.IsNullOrWhiteSpace(rawType))
        {
            throw new ClickHouseException(ClickHouseErrorCodes.ProtocolError, "Empty ClickHouse column type name.");
        }

        string trimmed = rawType.Trim();
        int openParen = trimmed.IndexOf('(');
        if (openParen < 0)
        {
            return trimmed switch
            {
                "Bool" or "Boolean" => new(ClickHouseTypeKind.Bool, trimmed),
                "UInt8" => new(ClickHouseTypeKind.UInt8, trimmed),
                "UInt16" => new(ClickHouseTypeKind.UInt16, trimmed),
                "UInt32" => new(ClickHouseTypeKind.UInt32, trimmed),
                "UInt64" => new(ClickHouseTypeKind.UInt64, trimmed),
                "Int8" => new(ClickHouseTypeKind.Int8, trimmed),
                "Int16" => new(ClickHouseTypeKind.Int16, trimmed),
                "Int32" => new(ClickHouseTypeKind.Int32, trimmed),
                "Int64" => new(ClickHouseTypeKind.Int64, trimmed),
                "Float32" => new(ClickHouseTypeKind.Float32, trimmed),
                "Float64" => new(ClickHouseTypeKind.Float64, trimmed),
                "String" => new(ClickHouseTypeKind.String, trimmed),
                "UUID" => new(ClickHouseTypeKind.Uuid, trimmed),
                "Date" => new(ClickHouseTypeKind.Date, trimmed),
                "Date32" => new(ClickHouseTypeKind.Date32, trimmed),
                "DateTime" => new(ClickHouseTypeKind.DateTime, trimmed),
                "IPv4" => new(ClickHouseTypeKind.IPv4, trimmed),
                "IPv6" => new(ClickHouseTypeKind.IPv6, trimmed),
                "Int128" => new(ClickHouseTypeKind.Int128, trimmed),
                "UInt128" => new(ClickHouseTypeKind.UInt128, trimmed),
                "Nothing" => new(ClickHouseTypeKind.Nullable, trimmed, children: [new(ClickHouseTypeKind.UInt8, "UInt8")]),
                _ => throw new ClickHouseException(ClickHouseErrorCodes.ProtocolError, $"Unsupported ClickHouse type '{trimmed}'."),
            };
        }

        if (!trimmed.EndsWith(')'))
        {
            throw new ClickHouseException(ClickHouseErrorCodes.ProtocolError, $"Malformed ClickHouse type '{trimmed}'.");
        }

        string name = trimmed.Substring(0, openParen).Trim();
        string inner = trimmed.Substring(openParen + 1, trimmed.Length - openParen - 2).Trim();

        switch (name)
        {
            case "FixedString":
            {
                int fixedSize = ParseInt(inner, trimmed);
                if (fixedSize <= 0)
                {
                    throw new ClickHouseException(ClickHouseErrorCodes.ProtocolError, $"Invalid FixedString length '{trimmed}'.");
                }
                return new(ClickHouseTypeKind.FixedString, trimmed, sizeOrPrecision: fixedSize);
            }
            case "Nullable":
                return new(ClickHouseTypeKind.Nullable, trimmed, children: [Parse(inner)]);
            case "LowCardinality":
                return new(ClickHouseTypeKind.LowCardinality, trimmed, children: [Parse(inner)]);
            case "Array":
                return new(ClickHouseTypeKind.Array, trimmed, children: [Parse(inner)]);
            case "SimpleAggregateFunction":
            {
                List<string> args = SplitTopLevelArguments(inner, trimmed);
                if (args.Count < 2)
                {
                    throw new ClickHouseException(ClickHouseErrorCodes.ProtocolError, $"Invalid SimpleAggregateFunction '{trimmed}'.");
                }
                return Parse(args[1]);
            }
            case "Tuple":
            {
                List<string> parts = SplitTopLevelArguments(inner, trimmed);
                if (parts.Count == 0)
                {
                    throw new ClickHouseException(ClickHouseErrorCodes.ProtocolError, $"Empty Tuple type '{trimmed}'.");
                }
                List<ClickHouseTypeDescriptor> children = new(parts.Count);
                foreach (string part in parts)
                {
                    string fieldType = StripTupleElementName(part);
                    children.Add(Parse(fieldType));
                }
                return new(ClickHouseTypeKind.Tuple, trimmed, children: children);
            }
            case "Map":
            {
                List<string> parts = SplitTopLevelArguments(inner, trimmed);
                if (parts.Count != 2)
                {
                    throw new ClickHouseException(ClickHouseErrorCodes.ProtocolError, $"Invalid Map type '{trimmed}'.");
                }
                return new(ClickHouseTypeKind.Map, trimmed, children: [Parse(parts[0]), Parse(parts[1])]);
            }
            case "DateTime":
                return new(ClickHouseTypeKind.DateTime, trimmed, timeZone: Unquote(inner));
            case "DateTime64":
            {
                List<string> parts = SplitTopLevelArguments(inner, trimmed);
                if (parts.Count is < 1 or > 2)
                {
                    throw new ClickHouseException(ClickHouseErrorCodes.ProtocolError, $"Invalid DateTime64 type '{trimmed}'.");
                }
                int precision = ParseInt(parts[0], trimmed);
                if (precision is < 0 or > 9)
                {
                    throw new ClickHouseException(ClickHouseErrorCodes.ProtocolError, $"Invalid DateTime64 precision '{trimmed}'.");
                }
                string? tz = parts.Count > 1 ? Unquote(parts[1]) : null;
                return new(ClickHouseTypeKind.DateTime64, trimmed, sizeOrPrecision: precision, timeZone: tz);
            }
            case "Decimal":
            {
                List<string> parts = SplitTopLevelArguments(inner, trimmed);
                if (parts.Count != 2)
                {
                    throw new ClickHouseException(ClickHouseErrorCodes.ProtocolError, $"Invalid Decimal type '{trimmed}'.");
                }
                int p = ParseInt(parts[0], trimmed);
                int s = ParseInt(parts[1], trimmed);
                if (p is < 1 or > 38 || s < 0 || s > p)
                {
                    throw new ClickHouseException(ClickHouseErrorCodes.ProtocolError, $"Invalid Decimal precision/scale '{trimmed}'.");
                }
                ClickHouseTypeKind kind = p <= 9 ? ClickHouseTypeKind.Decimal32 : p <= 18 ? ClickHouseTypeKind.Decimal64 : ClickHouseTypeKind.Decimal128;
                return new(kind, trimmed, sizeOrPrecision: p, scale: s);
            }
            case "Decimal32":
            {
                int scale32 = ParseInt(inner, trimmed);
                if (scale32 is < 0 or > 9)
                {
                    throw new ClickHouseException(ClickHouseErrorCodes.ProtocolError, $"Invalid Decimal32 scale '{trimmed}'.");
                }
                return new(ClickHouseTypeKind.Decimal32, trimmed, sizeOrPrecision: 9, scale: scale32);
            }
            case "Decimal64":
            {
                int scale64 = ParseInt(inner, trimmed);
                if (scale64 is < 0 or > 18)
                {
                    throw new ClickHouseException(ClickHouseErrorCodes.ProtocolError, $"Invalid Decimal64 scale '{trimmed}'.");
                }
                return new(ClickHouseTypeKind.Decimal64, trimmed, sizeOrPrecision: 18, scale: scale64);
            }
            case "Decimal128":
            {
                int scale128 = ParseInt(inner, trimmed);
                if (scale128 is < 0 or > 38)
                {
                    throw new ClickHouseException(ClickHouseErrorCodes.ProtocolError, $"Invalid Decimal128 scale '{trimmed}'.");
                }
                return new(ClickHouseTypeKind.Decimal128, trimmed, sizeOrPrecision: 38, scale: scale128);
            }
            case "Enum8":
                return new(ClickHouseTypeKind.Enum8, trimmed, enumValues: ParseEnumMap(inner, trimmed, sbyte.MinValue, sbyte.MaxValue));
            case "Enum16":
                return new(ClickHouseTypeKind.Enum16, trimmed, enumValues: ParseEnumMap(inner, trimmed, short.MinValue, short.MaxValue));
            default:
                throw new ClickHouseException(ClickHouseErrorCodes.ProtocolError, $"Unsupported ClickHouse type '{trimmed}'.");
        }
    }

    private static List<string> SplitTopLevelArguments(string inner, string fullType)
    {
        List<string> result = [];
        int depth = 0;
        bool inQuotes = false;
        int start = 0;

        for (int i = 0; i < inner.Length; i++)
        {
            char c = inner[i];
            if (c == '\'' && IsUnescapedQuote(inner, i))
            {
                inQuotes = !inQuotes;
            }
            else if (!inQuotes)
            {
                if (c == '(') depth++;
                else if (c == ')')
                {
                    depth--;
                    if (depth < 0)
                    {
                        throw new ClickHouseException(ClickHouseErrorCodes.ProtocolError, $"Malformed ClickHouse type '{fullType}'.");
                    }
                }
                else if (c == ',' && depth == 0)
                {
                    result.Add(inner.Substring(start, i - start).Trim());
                    start = i + 1;
                }
            }
        }

        if (inQuotes || depth != 0)
        {
            throw new ClickHouseException(ClickHouseErrorCodes.ProtocolError, $"Malformed ClickHouse type '{fullType}'.");
        }

        string tail = inner.Substring(start).Trim();
        if (tail.Length > 0)
        {
            result.Add(tail);
        }
        return result;
    }

    private static bool IsUnescapedQuote(string text, int quoteIndex)
    {
        int slashes = 0;
        int i = quoteIndex - 1;
        while (i >= 0 && text[i] == '\\')
        {
            slashes++;
            i--;
        }
        return (slashes & 1) == 0;
    }

    private static string StripTupleElementName(string element)
    {
        if (element.StartsWith("Nullable(", StringComparison.Ordinal)
            || element.StartsWith("LowCardinality(", StringComparison.Ordinal)
            || element.StartsWith("Array(", StringComparison.Ordinal)
            || element.StartsWith("Tuple(", StringComparison.Ordinal)
            || element.StartsWith("Map(", StringComparison.Ordinal))
        {
            return element;
        }

        int depth = 0;
        bool inBackticks = false;
        for (int i = 0; i < element.Length; i++)
        {
            char c = element[i];
            if (c == '`')
            {
                inBackticks = !inBackticks;
                continue;
            }
            if (inBackticks)
            {
                continue;
            }
            if (c == '(') depth++;
            else if (c == ')') depth--;
            else if (c == ' ' && depth == 0)
            {
                return element.Substring(i + 1).Trim();
            }
        }
        return element;
    }

    private static Dictionary<long, string> ParseEnumMap(string inner, string fullType, long minKey, long maxKey)
    {
        List<string> entries = SplitTopLevelArguments(inner, fullType);
        if (entries.Count == 0)
        {
            throw new ClickHouseException(ClickHouseErrorCodes.ProtocolError, $"Empty Enum definition '{fullType}'.");
        }
        Dictionary<long, string> map = new(entries.Count);
        foreach (string entry in entries)
        {
            int eq = entry.LastIndexOf('=');
            if (eq <= 0)
            {
                throw new ClickHouseException(ClickHouseErrorCodes.ProtocolError, $"Invalid Enum entry '{entry}' in '{fullType}'.");
            }
            string label = Unquote(entry.Substring(0, eq).Trim());
            string rawKey = entry.Substring(eq + 1).Trim();
            if (!long.TryParse(rawKey, NumberStyles.Integer, CultureInfo.InvariantCulture, out long key)
                || key < minKey
                || key > maxKey)
            {
                throw new ClickHouseException(ClickHouseErrorCodes.ProtocolError, $"Invalid Enum key '{entry}' in '{fullType}'.");
            }
            map[key] = label;
        }
        return map;
    }

    private static int ParseInt(string value, string fullType)
    {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            throw new ClickHouseException(ClickHouseErrorCodes.ProtocolError, $"Invalid integer parameter '{value}' in '{fullType}'.");
        }
        return parsed;
    }

    private static string Unquote(string value)
    {
        if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'')
        {
            return value.Substring(1, value.Length - 2);
        }
        return value;
    }
}
