namespace Nealytics.ClickHouse.Protocol;

using System;
using System.Globalization;
using System.Net;
using System.Text;
using Nealytics.ClickHouse.Exceptions;

internal static class ClickHouseParameterFormatter
{
    public static string FormatCustomWireValue(object? value)
    {
        if (value is null || value is DBNull)
        {
            return @"\N";
        }

        return value switch
        {
            string s => QuoteAndEscape(s),
            bool b => b ? "'1'" : "'0'",
            byte u8 => QuoteAscii(u8.ToString(CultureInfo.InvariantCulture)),
            sbyte i8 => QuoteAscii(i8.ToString(CultureInfo.InvariantCulture)),
            ushort u16 => QuoteAscii(u16.ToString(CultureInfo.InvariantCulture)),
            short i16 => QuoteAscii(i16.ToString(CultureInfo.InvariantCulture)),
            uint u32 => QuoteAscii(u32.ToString(CultureInfo.InvariantCulture)),
            int i32 => QuoteAscii(i32.ToString(CultureInfo.InvariantCulture)),
            ulong u64 => QuoteAscii(u64.ToString(CultureInfo.InvariantCulture)),
            long i64 => QuoteAscii(i64.ToString(CultureInfo.InvariantCulture)),
            Int128 i128 => QuoteAscii(i128.ToString(CultureInfo.InvariantCulture)),
            UInt128 u128 => QuoteAscii(u128.ToString(CultureInfo.InvariantCulture)),
            float f32 => QuoteAscii(FormatFloat(f32)),
            double f64 => QuoteAscii(FormatDouble(f64)),
            decimal dec => QuoteAscii(dec.ToString(CultureInfo.InvariantCulture)),
            Guid g => $"'{g:D}'",
            DateOnly d => QuoteAscii(d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            DateTime dt => QuoteDateTime(dt),
            DateTimeOffset dto => QuoteDateTime(dto.UtcDateTime),
            IPAddress ip => QuoteAscii(ip.ToString()),
            byte[] bytes => QuoteHexBytes(bytes),
            _ => throw new ClickHouseException(
                ClickHouseErrorCodes.QueryParameterError,
                $"Unsupported ClickHouse parameter value type '{value.GetType().Name}'."),
        };
    }

    private static string QuoteAscii(string value) => $"'{value}'";

    private static string FormatFloat(float value)
    {
        if (!float.IsFinite(value))
        {
            throw new ClickHouseException(ClickHouseErrorCodes.QueryParameterError, "Non-finite Float32 query parameter is not supported.");
        }
        return value.ToString("R", CultureInfo.InvariantCulture);
    }

    private static string FormatDouble(double value)
    {
        if (!double.IsFinite(value))
        {
            throw new ClickHouseException(ClickHouseErrorCodes.QueryParameterError, "Non-finite Float64 query parameter is not supported.");
        }
        return value.ToString("R", CultureInfo.InvariantCulture);
    }

    private static string QuoteDateTime(DateTime value)
    {
        DateTime utc = value.Kind == DateTimeKind.Utc ? value : value.ToUniversalTime();
        long ticksInSecond = utc.Ticks % TimeSpan.TicksPerSecond;
        string text = ticksInSecond == 0
            ? utc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
            : utc.ToString("yyyy-MM-dd HH:mm:ss.fffffff", CultureInfo.InvariantCulture).TrimEnd('0').TrimEnd('.');
        return $"'{text}'";
    }

    private static string QuoteAndEscape(string input)
    {
        StringBuilder sb = new(input.Length + 4);
        sb.Append('\'');
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '\'': sb.Append("\\'"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\0': sb.Append("\\0"); break;
                default: sb.Append(c); break;
            }
        }
        sb.Append('\'');
        return sb.ToString();
    }

    private static string QuoteHexBytes(byte[] bytes)
    {
        StringBuilder sb = new(bytes.Length * 4 + 2);
        sb.Append('\'');
        for (int i = 0; i < bytes.Length; i++)
        {
            sb.Append("\\x");
            sb.Append(bytes[i].ToString("X2", CultureInfo.InvariantCulture));
        }
        sb.Append('\'');
        return sb.ToString();
    }
}
