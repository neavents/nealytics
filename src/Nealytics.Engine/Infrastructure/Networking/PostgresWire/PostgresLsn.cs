namespace Nealytics.Engine.Infrastructure.Networking.PostgresWire;

using System;
using System.Globalization;

public readonly record struct PostgresLsn(ulong Value) : IComparable<PostgresLsn>
{
    private static readonly DateTime PostgresEpochUtc = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public static PostgresLsn Zero => new(0);

    public int CompareTo(PostgresLsn other) => Value.CompareTo(other.Value);

    public override string ToString()
    {
        uint hi = (uint)(Value >> 32);
        uint lo = (uint)(Value & 0xFFFF_FFFFUL);
        return hi.ToString("X", CultureInfo.InvariantCulture) + "/" + lo.ToString("X", CultureInfo.InvariantCulture);
    }

    public static PostgresLsn Parse(string text)
    {
        if (!TryParse(text, out PostgresLsn result))
        {
            throw new FormatException("Invalid PostgreSQL LSN format.");
        }
        return result;
    }

    public static bool TryParse(string? text, out PostgresLsn result)
    {
        result = Zero;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }
        int slash = text.IndexOf('/');
        if (slash <= 0 || slash >= text.Length - 1 || text.IndexOf('/', slash + 1) >= 0)
        {
            return false;
        }
        ReadOnlySpan<char> span = text.AsSpan().Trim();
        slash = span.IndexOf('/');
        if (!uint.TryParse(span[..slash], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint hi)
            || !uint.TryParse(span[(slash + 1)..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint lo))
        {
            return false;
        }
        result = new PostgresLsn(((ulong)hi << 32) | lo);
        return true;
    }

    public static DateTime FromPostgresMicroseconds(long microseconds) =>
        PostgresEpochUtc.AddTicks(microseconds * 10L);

    public static long ToPostgresMicroseconds(DateTime utcTimestamp) =>
        (utcTimestamp.ToUniversalTime() - PostgresEpochUtc).Ticks / 10L;
}
