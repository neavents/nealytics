namespace Nealytics.Engine.Infrastructure.Networking.PostgresWire;

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

internal enum PgOutputTupleValueKind : byte
{
    Null = 0,
    UnchangedToast = 1,
    Text = 2,
}

internal readonly record struct PgOutputTupleValue(PgOutputTupleValueKind Kind, string? Value);

internal sealed record PgOutputRelationColumn(byte Flags, string Name, uint TypeOid, int TypeModifier);

internal sealed record PgOutputRelation(
    uint RelationId,
    string Schema,
    string Table,
    byte ReplicaIdentity,
    PgOutputRelationColumn[] Columns);

internal abstract record PgOutputMessage;

internal sealed record PgOutputBegin(PostgresLsn FinalLsn, DateTime CommitTimestampUtc, uint TransactionId) : PgOutputMessage;

internal sealed record PgOutputRelationMessage(PgOutputRelation Relation) : PgOutputMessage;

internal sealed record PgOutputChange(
    string Operation,
    PgOutputRelation Relation,
    PgOutputTupleValue[]? OldTuple,
    PgOutputTupleValue[]? NewTuple) : PgOutputMessage;

internal sealed record PgOutputCommit(
    byte Flags,
    PostgresLsn CommitLsn,
    PostgresLsn EndLsn,
    DateTime CommitTimestampUtc) : PgOutputMessage;

internal sealed record PgOutputSkipped(byte Tag) : PgOutputMessage;

internal sealed class PgOutputDecoder
{
    public const int MaxCachedRelations = 1_024;
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);
    private readonly Dictionary<uint, PgOutputRelation> _relations = [];

    public int RelationCount => _relations.Count;

    public PgOutputMessage Decode(ReadOnlySpan<byte> payload)
    {
        if (payload.Length == 0)
        {
            throw new InvalidDataException("Empty pgoutput message.");
        }
        byte tag = payload[0];
        ReadOnlySpan<byte> body = payload[1..];
        return tag switch
        {
            (byte)'B' => DecodeBegin(body),
            (byte)'R' => DecodeRelation(body),
            (byte)'I' => DecodeInsert(body),
            (byte)'U' => DecodeUpdate(body),
            (byte)'D' => DecodeDelete(body),
            (byte)'C' => DecodeCommit(body),
            (byte)'T' or (byte)'O' or (byte)'Y' or (byte)'M' => new PgOutputSkipped(tag),
            _ => throw new InvalidDataException($"Unsupported pgoutput message tag '{(char)tag}'."),
        };
    }

    private static PgOutputBegin DecodeBegin(ReadOnlySpan<byte> body)
    {
        if (body.Length < 20)
        {
            throw new InvalidDataException("Truncated pgoutput Begin message.");
        }
        ulong finalLsn = BinaryPrimitives.ReadUInt64BigEndian(body[..8]);
        long micros = BinaryPrimitives.ReadInt64BigEndian(body.Slice(8, 8));
        uint xid = BinaryPrimitives.ReadUInt32BigEndian(body.Slice(16, 4));
        return new PgOutputBegin(new PostgresLsn(finalLsn), PostgresLsn.FromPostgresMicroseconds(micros), xid);
    }

    private PgOutputRelationMessage DecodeRelation(ReadOnlySpan<byte> body)
    {
        int pos = 0;
        uint relId = ReadUInt32(body, ref pos);
        string schema = ReadCString(body, ref pos);
        string table = ReadCString(body, ref pos);
        byte replicaIdentity = ReadByte(body, ref pos);
        ushort colCount = ReadUInt16(body, ref pos);
        if (colCount > 1_024)
        {
            throw new InvalidDataException("pgoutput relation column count exceeds limit.");
        }
        PgOutputRelationColumn[] cols = new PgOutputRelationColumn[colCount];
        for (int i = 0; i < colCount; i++)
        {
            byte flags = ReadByte(body, ref pos);
            string name = ReadCString(body, ref pos);
            uint typeOid = ReadUInt32(body, ref pos);
            int typeMod = ReadInt32(body, ref pos);
            cols[i] = new PgOutputRelationColumn(flags, name, typeOid, typeMod);
        }
        PgOutputRelation rel = new(relId, schema, table, replicaIdentity, cols);
        if (!_relations.ContainsKey(relId) && _relations.Count >= MaxCachedRelations)
        {
            _relations.Clear();
        }
        _relations[relId] = rel;
        return new PgOutputRelationMessage(rel);
    }

    private PgOutputChange DecodeInsert(ReadOnlySpan<byte> body)
    {
        int pos = 0;
        PgOutputRelation relation = LookupRelation(ReadUInt32(body, ref pos));
        byte sub = ReadByte(body, ref pos);
        if (sub != (byte)'N')
        {
            throw new InvalidDataException("Expected 'N' tuple in pgoutput Insert message.");
        }
        PgOutputTupleValue[] tuple = ReadTupleData(body, ref pos, relation.Columns.Length);
        return new PgOutputChange("insert", relation, null, tuple);
    }

    private PgOutputChange DecodeUpdate(ReadOnlySpan<byte> body)
    {
        int pos = 0;
        PgOutputRelation relation = LookupRelation(ReadUInt32(body, ref pos));
        byte marker = ReadByte(body, ref pos);
        PgOutputTupleValue[]? oldTuple = null;
        if (marker is (byte)'K' or (byte)'O')
        {
            oldTuple = ReadTupleData(body, ref pos, relation.Columns.Length);
            marker = ReadByte(body, ref pos);
        }
        if (marker != (byte)'N')
        {
            throw new InvalidDataException("Expected 'N' tuple in pgoutput Update message.");
        }
        PgOutputTupleValue[] newTuple = ReadTupleData(body, ref pos, relation.Columns.Length);
        return new PgOutputChange("update", relation, oldTuple, newTuple);
    }

    private PgOutputChange DecodeDelete(ReadOnlySpan<byte> body)
    {
        int pos = 0;
        PgOutputRelation relation = LookupRelation(ReadUInt32(body, ref pos));
        byte marker = ReadByte(body, ref pos);
        if (marker is not ((byte)'K' or (byte)'O'))
        {
            throw new InvalidDataException("Expected 'K' or 'O' tuple in pgoutput Delete message.");
        }
        PgOutputTupleValue[] oldTuple = ReadTupleData(body, ref pos, relation.Columns.Length);
        return new PgOutputChange("delete", relation, oldTuple, null);
    }

    private static PgOutputCommit DecodeCommit(ReadOnlySpan<byte> body)
    {
        if (body.Length < 25)
        {
            throw new InvalidDataException("Truncated pgoutput Commit message.");
        }
        byte flags = body[0];
        ulong commitLsn = BinaryPrimitives.ReadUInt64BigEndian(body.Slice(1, 8));
        ulong endLsn = BinaryPrimitives.ReadUInt64BigEndian(body.Slice(9, 8));
        long micros = BinaryPrimitives.ReadInt64BigEndian(body.Slice(17, 8));
        return new PgOutputCommit(
            flags,
            new PostgresLsn(commitLsn),
            new PostgresLsn(endLsn),
            PostgresLsn.FromPostgresMicroseconds(micros));
    }

    private PgOutputRelation LookupRelation(uint relationId)
    {
        if (!_relations.TryGetValue(relationId, out PgOutputRelation? relation))
        {
            throw new InvalidDataException($"Unknown pgoutput relation id {relationId}.");
        }
        return relation;
    }

    private static PgOutputTupleValue[] ReadTupleData(ReadOnlySpan<byte> body, ref int pos, int expectedColumns)
    {
        ushort count = ReadUInt16(body, ref pos);
        if (count != expectedColumns)
        {
            throw new InvalidDataException("pgoutput tuple column count mismatch.");
        }
        PgOutputTupleValue[] values = new PgOutputTupleValue[count];
        for (int i = 0; i < count; i++)
        {
            byte kind = ReadByte(body, ref pos);
            switch (kind)
            {
                case (byte)'n':
                    values[i] = new PgOutputTupleValue(PgOutputTupleValueKind.Null, null);
                    break;
                case (byte)'u':
                    values[i] = new PgOutputTupleValue(PgOutputTupleValueKind.UnchangedToast, null);
                    break;
                case (byte)'t':
                    int len = ReadInt32(body, ref pos);
                    if (len < 0 || pos + len > body.Length)
                    {
                        throw new InvalidDataException("Invalid pgoutput text column length.");
                    }
                    string text = StrictUtf8.GetString(body.Slice(pos, len));
                    pos += len;
                    values[i] = new PgOutputTupleValue(PgOutputTupleValueKind.Text, text);
                    break;
                default:
                    throw new InvalidDataException($"Unsupported pgoutput tuple column kind '{(char)kind}'.");
            }
        }
        return values;
    }

    private static byte ReadByte(ReadOnlySpan<byte> body, ref int pos)
    {
        if (pos >= body.Length)
        {
            throw new InvalidDataException("Unexpected end of pgoutput message.");
        }
        return body[pos++];
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> body, ref int pos)
    {
        if (pos + 2 > body.Length)
        {
            throw new InvalidDataException("Unexpected end of pgoutput message.");
        }
        ushort value = BinaryPrimitives.ReadUInt16BigEndian(body.Slice(pos, 2));
        pos += 2;
        return value;
    }

    private static uint ReadUInt32(ReadOnlySpan<byte> body, ref int pos)
    {
        if (pos + 4 > body.Length)
        {
            throw new InvalidDataException("Unexpected end of pgoutput message.");
        }
        uint value = BinaryPrimitives.ReadUInt32BigEndian(body.Slice(pos, 4));
        pos += 4;
        return value;
    }

    private static int ReadInt32(ReadOnlySpan<byte> body, ref int pos)
    {
        if (pos + 4 > body.Length)
        {
            throw new InvalidDataException("Unexpected end of pgoutput message.");
        }
        int value = BinaryPrimitives.ReadInt32BigEndian(body.Slice(pos, 4));
        pos += 4;
        return value;
    }

    private static string ReadCString(ReadOnlySpan<byte> body, ref int pos)
    {
        int nul = body[pos..].IndexOf((byte)0);
        if (nul < 0)
        {
            throw new InvalidDataException("Unterminated C-string in pgoutput message.");
        }
        string result = StrictUtf8.GetString(body.Slice(pos, nul));
        pos += nul + 1;
        return result;
    }
}
