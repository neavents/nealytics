namespace Nealytics.Engine.Infrastructure.Networking;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

internal sealed record ListedObjectItem(string Key, long Bytes, string? ETag);

internal sealed record ListedObjectsPage(
    IReadOnlyList<ListedObjectItem> Items,
    string? NextContinuationToken,
    bool IsTruncated);

internal static class ListObjectsXmlParser
{
    public const int MaxXmlResponseBytes = 4_194_304;

    public static string BuildCanonicalListQuery(
        string prefix,
        int maxKeys,
        string? continuationToken,
        string? startAfter)
    {
        List<string> parts = new(5);
        if (!string.IsNullOrEmpty(continuationToken))
        {
            parts.Add("continuation-token=" + ObjectPathEncoding.Encode(continuationToken, false));
        }
        parts.Add("list-type=2");
        parts.Add("max-keys=" + maxKeys.ToString(CultureInfo.InvariantCulture));
        parts.Add("prefix=" + ObjectPathEncoding.Encode(prefix, false));
        if (!string.IsNullOrEmpty(startAfter))
        {
            parts.Add("start-after=" + ObjectPathEncoding.Encode(startAfter, false));
        }
        return string.Join('&', parts);
    }

    public static async Task<ListedObjectsPage> ParseAsync(Stream stream, CancellationToken cancellationToken)
    {
        byte[]? payload = await ReadBoundedAsync(stream, cancellationToken);
        if (payload is null)
        {
            throw new InvalidDataException("ListObjects response exceeded maximum XML size.");
        }
        using MemoryStream memory = new(payload, writable: false);
        XmlReaderSettings settings = new()
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxXmlResponseBytes,
            MaxCharactersFromEntities = 1_024,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            IgnoreWhitespace = true,
        };
        using XmlReader reader = XmlReader.Create(memory, settings);
        try
        {
            if (!MoveToRoot(reader))
            {
                throw new InvalidDataException("ListObjects XML missing ListBucketResult root.");
            }
            bool isTruncated = false;
            string? nextToken = null;
            List<ListedObjectItem> items = [];
            ReadRootChildren(reader, items, ref isTruncated, ref nextToken);
            items.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
            return new ListedObjectsPage(items, nextToken, isTruncated);
        }
        catch (XmlException exception)
        {
            throw new InvalidDataException("ListObjects XML is malformed.", exception);
        }
    }

    private static async Task<byte[]?> ReadBoundedAsync(Stream stream, CancellationToken cancellationToken)
    {
        using MemoryStream buffer = new();
        byte[] scratch = new byte[16_384];
        while (true)
        {
            int read = await stream.ReadAsync(scratch.AsMemory(), cancellationToken);
            if (read == 0)
            {
                return buffer.ToArray();
            }
            if (buffer.Length + read > MaxXmlResponseBytes)
            {
                return null;
            }
            buffer.Write(scratch, 0, read);
        }
    }

    private static bool MoveToRoot(XmlReader reader)
    {
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element)
            {
                return reader.LocalName == "ListBucketResult";
            }
        }
        return false;
    }

    private static void ReadRootChildren(
        XmlReader reader,
        List<ListedObjectItem> items,
        ref bool isTruncated,
        ref string? nextToken)
    {
        if (reader.IsEmptyElement)
        {
            reader.Skip();
            while (reader.Read())
            {
            }
            return;
        }
        reader.ReadStartElement();
        while (!reader.EOF && reader.NodeType != XmlNodeType.EndElement)
        {
            if (reader.NodeType != XmlNodeType.Element)
            {
                reader.Read();
                continue;
            }
            switch (reader.LocalName)
            {
                case "IsTruncated":
                    isTruncated = string.Equals(reader.ReadElementContentAsString().Trim(), "true", StringComparison.OrdinalIgnoreCase);
                    break;
                case "NextContinuationToken":
                    string tokenValue = reader.ReadElementContentAsString();
                    nextToken = tokenValue.Length == 0 ? null : tokenValue;
                    break;
                case "Contents":
                    ListedObjectItem? parsed = ReadContentsElement(reader);
                    if (parsed is not null)
                    {
                        items.Add(parsed);
                    }
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }
        if (reader.NodeType != XmlNodeType.EndElement || reader.LocalName != "ListBucketResult")
        {
            throw new InvalidDataException("ListBucketResult element was not closed cleanly.");
        }
        reader.ReadEndElement();
        while (reader.Read())
        {
        }
    }

    private static ListedObjectItem? ReadContentsElement(XmlReader reader)
    {
        if (reader.IsEmptyElement)
        {
            reader.Skip();
            return null;
        }
        reader.ReadStartElement();
        string? key = null;
        long? size = null;
        string? etag = null;
        while (!reader.EOF && reader.NodeType != XmlNodeType.EndElement)
        {
            if (reader.NodeType != XmlNodeType.Element)
            {
                reader.Read();
                continue;
            }
            switch (reader.LocalName)
            {
                case "Key":
                    key = reader.ReadElementContentAsString();
                    break;
                case "Size":
                    string rawSize = reader.ReadElementContentAsString().Trim();
                    if (!long.TryParse(rawSize, NumberStyles.None, CultureInfo.InvariantCulture, out long parsedSize) || parsedSize < 0)
                    {
                        throw new InvalidDataException("ListObjects entry contained invalid Size.");
                    }
                    size = parsedSize;
                    break;
                case "ETag":
                    etag = reader.ReadElementContentAsString().Trim();
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }
        if (reader.NodeType != XmlNodeType.EndElement || reader.LocalName != "Contents")
        {
            throw new InvalidDataException("Contents element was not closed cleanly.");
        }
        reader.ReadEndElement();
        return key is null || size is null ? null : new ListedObjectItem(key, size.Value, etag);
    }
}
