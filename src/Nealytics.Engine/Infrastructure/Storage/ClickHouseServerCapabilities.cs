namespace Nealytics.Engine.Infrastructure.Storage;

using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nealytics.ClickHouse;
using Nealytics.ClickHouse.Exceptions;

public sealed record ClickHouseServerVersion(int Major, int Minor, int Patch)
{
    public static readonly ClickHouseServerVersion Unknown = new(0, 0, 0);

    public bool IsAtLeast(int major, int minor, int patch = 0)
    {
        if (Major != major)
        {
            return Major > major;
        }
        if (Minor != minor)
        {
            return Minor > minor;
        }
        return Patch >= patch;
    }

    public static ClickHouseServerVersion Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return Unknown;
        }

        string trimmed = raw.Trim();
        int majorEnd = ReadLeadingDigits(trimmed, 0, out int major);
        if (majorEnd <= 0)
        {
            return Unknown;
        }

        int minor = 0;
        int patch = 0;
        if (majorEnd < trimmed.Length && trimmed[majorEnd] == '.')
        {
            int minorEnd = ReadLeadingDigits(trimmed, majorEnd + 1, out int parsedMinor);
            if (minorEnd > majorEnd + 1)
            {
                minor = parsedMinor;
                if (minorEnd < trimmed.Length && trimmed[minorEnd] == '.')
                {
                    int patchEnd = ReadLeadingDigits(trimmed, minorEnd + 1, out int parsedPatch);
                    if (patchEnd > minorEnd + 1)
                    {
                        patch = parsedPatch;
                    }
                }
            }
        }

        return new ClickHouseServerVersion(major, minor, patch);
    }

    private static int ReadLeadingDigits(string text, int startIndex, out int value)
    {
        value = 0;
        int index = startIndex;
        while (index < text.Length && char.IsAsciiDigit(text[index]))
        {
            int digit = text[index] - '0';
            if (value > (int.MaxValue - digit) / 10)
            {
                return startIndex;
            }
            value = value * 10 + digit;
            index++;
        }
        return index;
    }
}

public sealed class ClickHouseServerCapabilities
{
    public static ClickHouseServerCapabilities ModernDefault { get; } =
        new(new ClickHouseServerVersion(25, 3, 0), true, true, true, true, true);

    public ClickHouseServerCapabilities(
        ClickHouseServerVersion version,
        bool supportsInsertDeduplicationToken,
        bool supportsDependentMvDeduplication,
        bool supportsAsyncInsert,
        bool supportsWaitForAsyncInsert,
        bool supportsNonReplicatedDeduplicationWindow)
    {
        Version = version ?? throw new ArgumentNullException(nameof(version));
        SupportsInsertDeduplicationToken = supportsInsertDeduplicationToken;
        SupportsDependentMvDeduplication = supportsDependentMvDeduplication;
        SupportsAsyncInsert = supportsAsyncInsert;
        SupportsWaitForAsyncInsert = supportsWaitForAsyncInsert;
        SupportsNonReplicatedDeduplicationWindow = supportsNonReplicatedDeduplicationWindow;
    }

    public ClickHouseServerVersion Version { get; }

    public bool SupportsInsertDeduplicationToken { get; }

    public bool SupportsDependentMvDeduplication { get; }

    public bool SupportsAsyncInsert { get; }

    public bool SupportsWaitForAsyncInsert { get; }

    public bool SupportsNonReplicatedDeduplicationWindow { get; }

    public bool SupportsAtomicTokenDeduplication =>
        SupportsInsertDeduplicationToken && SupportsDependentMvDeduplication;

    public static async Task<ClickHouseServerCapabilities> DetectAsync(
        ClickHouseConnection connection,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);

        ClickHouseServerVersion version = ClickHouseServerVersion.Parse(connection.ServerVersion);
        if (version == ClickHouseServerVersion.Unknown)
        {
            await using ClickHouseCommand versionCommand = connection.CreateCommand("SELECT version()");
            object? versionResult = await versionCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            version = ClickHouseServerVersion.Parse(versionResult as string);
        }

        HashSet<string> settings = new(StringComparer.Ordinal);
        await using (ClickHouseCommand settingsCommand = connection.CreateCommand(
            "SELECT name FROM system.settings WHERE name IN ("
            + "'insert_deduplication_token', "
            + "'deduplicate_blocks_in_dependent_materialized_views', "
            + "'async_insert', "
            + "'wait_for_async_insert')"))
        {
            await using DbDataReader reader =
                await settingsCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!reader.IsDBNull(0))
                {
                    settings.Add(reader.GetString(0));
                }
            }
        }

        bool supportsWindow;
        try
        {
            await using ClickHouseCommand mergeTreeCommand = connection.CreateCommand(
                "SELECT count() FROM system.merge_tree_settings WHERE name = 'non_replicated_deduplication_window'");
            object? countResult = await mergeTreeCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            supportsWindow = countResult is not null
                && countResult != DBNull.Value
                && Convert.ToInt64(countResult, CultureInfo.InvariantCulture) > 0L;
        }
        catch (ClickHouseServerException)
        {
            supportsWindow = version.IsAtLeast(22, 7);
        }

        return new ClickHouseServerCapabilities(
            version,
            settings.Contains("insert_deduplication_token"),
            settings.Contains("deduplicate_blocks_in_dependent_materialized_views"),
            settings.Contains("async_insert"),
            settings.Contains("wait_for_async_insert"),
            supportsWindow);
    }

    public string BuildRegularInsertSql(string insertColumns, bool enableAsyncInsert)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(insertColumns);

        if (!enableAsyncInsert || !SupportsAsyncInsert)
        {
            return insertColumns + " VALUES";
        }

        return SupportsWaitForAsyncInsert
            ? insertColumns + " SETTINGS async_insert=1, wait_for_async_insert=1 VALUES"
            : insertColumns + " SETTINGS async_insert=1 VALUES";
    }

    public string BuildReplayInsertSql(string insertColumns, Guid unitId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(insertColumns);

        string token = unitId.ToString("N", CultureInfo.InvariantCulture);
        if (SupportsAtomicTokenDeduplication)
        {
            return insertColumns
                + " SETTINGS async_insert=0, insert_deduplicate=1, deduplicate_blocks_in_dependent_materialized_views=1, "
                + "max_insert_block_size=1000000, min_insert_block_size_rows=0, min_insert_block_size_bytes=0, "
                + "insert_deduplication_token='" + token + "' VALUES";
        }

        StringBuilder builder = new(insertColumns.Length + 192);
        builder.Append(insertColumns);
        builder.Append(" SETTINGS ");
        if (SupportsAsyncInsert)
        {
            builder.Append("async_insert=0, ");
        }
        builder.Append("insert_deduplicate=1, max_insert_block_size=1000000, min_insert_block_size_rows=0, min_insert_block_size_bytes=0");
        if (SupportsInsertDeduplicationToken)
        {
            builder.Append(", insert_deduplication_token='").Append(token).Append('\'');
        }
        builder.Append(" VALUES");
        return builder.ToString();
    }
}
