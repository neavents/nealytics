namespace Nealytics.ClickHouse.Protocol;

using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using Nealytics.ClickHouse.Exceptions;

internal static class ClickHouseSqlParameters
{
    internal const string WirePrefix = "__np_";

    public static string PrepareSql(
        string sql,
        IReadOnlyList<ClickHouseParameter>? parameters,
        ulong effectiveRevision,
        out bool useWireParameters)
    {
        if (parameters is null || parameters.Count == 0)
        {
            useWireParameters = true;
            return sql;
        }

        if (effectiveRevision < ClickHouseProtocolRevision.WithParameters)
        {
            useWireParameters = false;
            return RewritePlaceholders(sql, parameters, inlineValues: true);
        }

        useWireParameters = true;
        if (!sql.Contains('{', StringComparison.Ordinal))
        {
            return sql;
        }

        return RewritePlaceholders(sql, parameters, inlineValues: false);
    }

    public static string GetWireParameterName(string name) =>
        name.StartsWith(WirePrefix, StringComparison.Ordinal) ? name : WirePrefix + name;

    private static string RewritePlaceholders(
        string sql,
        IReadOnlyList<ClickHouseParameter> parameters,
        bool inlineValues)
    {
        StringBuilder? sb = null;
        int lastCopied = 0;
        int len = sql.Length;
        int i = 0;

        while (i < len)
        {
            char c = sql[i];

            if (c == '\'')
            {
                i = SkipQuoted(sql, i, '\'');
                continue;
            }

            if (c == '"')
            {
                i = SkipQuoted(sql, i, '"');
                continue;
            }

            if (c == '`')
            {
                i = SkipQuoted(sql, i, '`');
                continue;
            }

            if (c == '-' && i + 1 < len && sql[i + 1] == '-')
            {
                i += 2;
                while (i < len && sql[i] != '\n')
                {
                    i++;
                }
                continue;
            }

            if (c == '/' && i + 1 < len && sql[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < len && !(sql[i] == '*' && sql[i + 1] == '/'))
                {
                    i++;
                }
                i = Math.Min(i + 2, len);
                continue;
            }

            if (c == '{' && TryParsePlaceholder(sql, i, out int nameStart, out int nameEnd, out int colonIdx, out int closeIdx))
            {
                ReadOnlySpan<char> nameSpan = sql.AsSpan(nameStart, nameEnd - nameStart);
                if (TryFindParameter(parameters, nameSpan, out ClickHouseParameter? matched))
                {
                    sb ??= new StringBuilder(len + 64);
                    if (inlineValues)
                    {
                        sb.Append(sql, lastCopied, i - lastCopied);
                        AppendInlineCast(sb, matched!, sql.AsSpan(colonIdx + 1, closeIdx - colonIdx - 1));
                        lastCopied = closeIdx + 1;
                    }
                    else
                    {
                        string aliased = GetWireParameterName(matched!.ParameterName);
                        sb.Append(sql, lastCopied, nameStart - lastCopied);
                        sb.Append(aliased);
                        lastCopied = nameEnd;
                    }

                    i = closeIdx + 1;
                    continue;
                }
            }

            i++;
        }

        if (sb is null)
        {
            return sql;
        }

        if (lastCopied < len)
        {
            sb.Append(sql, lastCopied, len - lastCopied);
        }

        return sb.ToString();
    }

    private static bool TryParsePlaceholder(
        string sql,
        int openBraceIndex,
        out int nameStart,
        out int nameEnd,
        out int colonIndex,
        out int closeBraceIndex)
    {
        int len = sql.Length;
        int pos = openBraceIndex + 1;
        while (pos < len && char.IsWhiteSpace(sql[pos]))
        {
            pos++;
        }

        nameStart = pos;
        if (pos >= len || !(char.IsLetter(sql[pos]) || sql[pos] == '_'))
        {
            nameEnd = colonIndex = closeBraceIndex = 0;
            return false;
        }

        while (pos < len && (char.IsLetterOrDigit(sql[pos]) || sql[pos] == '_'))
        {
            pos++;
        }
        nameEnd = pos;

        while (pos < len && char.IsWhiteSpace(sql[pos]))
        {
            pos++;
        }

        if (pos >= len || sql[pos] != ':')
        {
            colonIndex = closeBraceIndex = 0;
            return false;
        }

        colonIndex = pos;
        pos++;
        int depth = 1;
        while (pos < len && depth > 0)
        {
            char ch = sql[pos];
            if (ch == '\'' || ch == '"' || ch == '`')
            {
                pos = SkipQuoted(sql, pos, ch);
                continue;
            }
            if (ch == '{')
            {
                depth++;
            }
            else if (ch == '}')
            {
                depth--;
                if (depth == 0)
                {
                    closeBraceIndex = pos;
                    return true;
                }
            }
            pos++;
        }

        closeBraceIndex = 0;
        return false;
    }

    private static int SkipQuoted(string sql, int start, char quoteChar)
    {
        int len = sql.Length;
        int i = start + 1;
        while (i < len)
        {
            char c = sql[i];
            if (c == '\\' && i + 1 < len)
            {
                i += 2;
                continue;
            }
            if (c == quoteChar)
            {
                if (i + 1 < len && sql[i + 1] == quoteChar)
                {
                    i += 2;
                    continue;
                }
                return i + 1;
            }
            i++;
        }
        return len;
    }

    private static bool TryFindParameter(
        IReadOnlyList<ClickHouseParameter> parameters,
        ReadOnlySpan<char> name,
        out ClickHouseParameter? matched)
    {
        for (int i = 0; i < parameters.Count; i++)
        {
            ClickHouseParameter param = parameters[i];
            if (name.Equals(param.ParameterName.AsSpan(), StringComparison.Ordinal))
            {
                matched = param;
                return true;
            }
        }
        matched = null;
        return false;
    }

    private static void AppendInlineCast(StringBuilder sb, ClickHouseParameter parameter, ReadOnlySpan<char> clickHouseType)
    {
        ReadOnlySpan<char> trimmedType = clickHouseType.Trim();
        if (parameter.Value is null || parameter.Value is DBNull)
        {
            sb.Append("CAST(NULL AS ");
            sb.Append(trimmedType);
            sb.Append(')');
            return;
        }

        if (parameter.Value is not (string or bool or byte or sbyte or ushort or short or uint or int or ulong or long or Int128 or UInt128 or float or double or decimal or Guid or DateOnly or DateTime or DateTimeOffset or IPAddress or byte[]))
        {
            throw new ClickHouseException(
                ClickHouseErrorCodes.QueryParameterError,
                $"Unsupported ClickHouse parameter value type '{parameter.Value.GetType().Name}'.");
        }

        string formatted = ClickHouseParameterFormatter.FormatCustomWireValue(parameter.Value);
        if (trimmedType.Equals("String", StringComparison.Ordinal))
        {
            sb.Append(formatted);
            return;
        }

        sb.Append("CAST(");
        sb.Append(formatted);
        sb.Append(" AS ");
        sb.Append(trimmedType);
        sb.Append(')');
    }
}
