namespace Nealytics.Engine.Features.ImportCsv;

using System;

internal static class CsvChunkBoundary
{
    public static bool HasValidNonFinalBoundary(ReadOnlySpan<byte> bytes, bool isFirstChunk, int recordLimit)
    {
        if (bytes.IsEmpty || bytes[^1] != (byte)'\n')
        {
            return false;
        }
        CsvFramer framer = new(recordLimit, isFirstChunk);
        int consumed = 0;
        while (consumed < bytes.Length)
        {
            consumed += framer.Scan(bytes[consumed..]);
            if (framer.Error is not null)
            {
                return true;
            }
            if (!framer.Complete)
            {
                return false;
            }
            if (consumed < bytes.Length)
            {
                framer.Reset();
            }
        }
        return true;
    }

    public static int Length(
        ReadOnlySpan<byte> bytes, bool final, bool includeHeaderRow, int recordLimit, int maxRecords)
    {
        CsvFramer framer = new(recordLimit, includeHeaderRow);
        int consumed = 0;
        int boundary = 0;
        int dataRecords = 0;
        bool headerConsumed = !includeHeaderRow;
        while (consumed < bytes.Length)
        {
            consumed += framer.Scan(bytes[consumed..]);
            if (framer.Error is not null)
            {
                int newline = bytes[consumed..].IndexOf((byte)'\n');
                return newline >= 0 ? consumed + newline + 1 : bytes.Length;
            }
            if (framer.Complete)
            {
                boundary = consumed;
                if (!headerConsumed)
                {
                    headerConsumed = true;
                }
                else if (++dataRecords == maxRecords)
                {
                    return boundary;
                }
                framer.Reset();
            }
        }
        return final ? bytes.Length : boundary;
    }
}
