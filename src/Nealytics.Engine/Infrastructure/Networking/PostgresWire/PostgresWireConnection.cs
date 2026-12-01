namespace Nealytics.Engine.Infrastructure.Networking.PostgresWire;

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

internal sealed record PostgresQueryResult(string[] Columns, List<string?[]> Rows);

internal sealed record PostgresReplicationCopyMessage(
    bool IsXLogData,
    PostgresLsn WalStart,
    PostgresLsn WalEnd,
    DateTime TimestampUtc,
    bool ReplyRequested,
    byte[] Payload);

internal sealed class PostgresWireConnection : IAsyncDisposable
{
    public const int MaxWireMessageBytes = 33_554_432;
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);

    private readonly Socket _socket;
    private Stream _stream;
    private bool _disposed;

    private PostgresWireConnection(Socket socket, Stream stream)
    {
        _socket = socket;
        _stream = stream;
    }

    public static async Task<PostgresWireConnection> ConnectAsync(
        string host,
        int port,
        string database,
        string username,
        string password,
        string sslMode,
        string? sslCaLocation,
        bool replication,
        CancellationToken cancellationToken)
    {
        Socket socket = new(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        PostgresWireConnection? conn = null;
        try
        {
            await socket.ConnectAsync(host, port, cancellationToken);
            NetworkStream net = new(socket, ownsSocket: false);
            conn = new PostgresWireConnection(socket, net);

            if (sslMode != "disable")
            {
                await conn.UpgradeTlsAsync(host, sslMode, sslCaLocation, cancellationToken);
            }

            await conn.SendStartupAsync(username, database, replication, cancellationToken);
            await conn.AuthenticateAsync(username, password, cancellationToken);
            return conn;
        }
        catch
        {
            if (conn is not null)
            {
                await conn.DisposeAsync();
            }
            else
            {
                socket.Dispose();
            }
            throw;
        }
    }

    private async Task UpgradeTlsAsync(
        string host,
        string sslMode,
        string? sslCaLocation,
        CancellationToken cancellationToken)
    {
        byte[] sslReq = new byte[8];
        BinaryPrimitives.WriteInt32BigEndian(sslReq.AsSpan(0, 4), 8);
        BinaryPrimitives.WriteInt32BigEndian(sslReq.AsSpan(4, 4), 80_877_103);
        await _stream.WriteAsync(sslReq, cancellationToken);
        await _stream.FlushAsync(cancellationToken);

        byte[] reply = new byte[1];
        await ReadExactAsync(_stream, reply, cancellationToken);
        if (reply[0] != (byte)'S')
        {
            throw new AuthenticationException("PostgreSQL server refused SSLRequest negotiation.");
        }

        X509Certificate2Collection? customRoots = null;
        if (!string.IsNullOrWhiteSpace(sslCaLocation))
        {
            customRoots = [];
            customRoots.ImportFromPemFile(sslCaLocation);
        }

        SslStream tls = new(
            _stream,
            leaveInnerStreamOpen: false,
            (_, cert, _, errors) => ValidateServerCertificate(sslMode, customRoots, cert, errors));
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = host,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
        }, cancellationToken);
        _stream = tls;
    }

    private static bool ValidateServerCertificate(
        string sslMode,
        X509Certificate2Collection? customRoots,
        X509Certificate? certificate,
        SslPolicyErrors errors)
    {
        if (sslMode == "require")
        {
            return true;
        }
        if (customRoots is null || customRoots.Count == 0)
        {
            return errors == SslPolicyErrors.None;
        }
        if ((errors & SslPolicyErrors.RemoteCertificateNotAvailable) != 0
            || (errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0
            || certificate is null)
        {
            return false;
        }
        using X509Chain chain = new();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.CustomTrustStore.AddRange(customRoots);
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        using X509Certificate2 cert2 = new(certificate);
        return chain.Build(cert2);
    }

    private async Task SendStartupAsync(string username, string database, bool replication, CancellationToken cancellationToken)
    {
        using MemoryStream ms = new();
        byte[] header = new byte[8];
        ms.Write(header);
        WriteCStringPair(ms, "user", username);
        WriteCStringPair(ms, "database", database);
        WriteCStringPair(ms, "client_encoding", "UTF8");
        if (replication)
        {
            WriteCStringPair(ms, "replication", "database");
        }
        ms.WriteByte(0);
        byte[] buffer = ms.ToArray();
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(0, 4), buffer.Length);
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(4, 4), 196_608);
        await _stream.WriteAsync(buffer, cancellationToken);
        await _stream.FlushAsync(cancellationToken);
    }

    private async Task AuthenticateAsync(string username, string password, CancellationToken cancellationToken)
    {
        string? clientNonce = null;
        string? clientFirstBare = null;
        byte[]? expectedServerSignature = null;
        bool saslCompleted = false;

        while (true)
        {
            (byte tag, byte[] payload) = await ReadBackendFrameAsync(cancellationToken);
            switch (tag)
            {
                case (byte)'R':
                    if (payload.Length < 4)
                    {
                        throw new InvalidDataException("Malformed PostgreSQL Authentication frame.");
                    }
                    int authKind = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(0, 4));
                    switch (authKind)
                    {
                        case 0:
                            break;
                        case 3:
                            await SendPasswordFrameAsync(StrictUtf8.GetBytes(password), cancellationToken);
                            break;
                        case 5:
                            if (payload.Length < 8)
                            {
                                throw new InvalidDataException("Malformed PostgreSQL MD5 salt frame.");
                            }
                            string md5 = ComputeMd5Auth(username, password, payload.AsSpan(4, 4));
                            await SendPasswordFrameAsync(Encoding.ASCII.GetBytes(md5), cancellationToken);
                            break;
                        case 10:
                            ValidateScramMechanismOffered(payload.AsSpan(4));
                            (clientNonce, clientFirstBare) = await SendScramInitialAsync(cancellationToken);
                            break;
                        case 11:
                            if (clientNonce is null || clientFirstBare is null)
                            {
                                throw new AuthenticationException("Unexpected SASLContinue before SASLInitial.");
                            }
                            expectedServerSignature = await HandleScramContinueAsync(
                                StrictUtf8.GetString(payload.AsSpan(4)), password, clientNonce, clientFirstBare, cancellationToken);
                            break;
                        case 12:
                            VerifyScramServerFinal(payload.AsSpan(4), expectedServerSignature);
                            saslCompleted = true;
                            break;
                        default:
                            throw new AuthenticationException($"Unsupported PostgreSQL authentication method {authKind}.");
                    }
                    break;
                case (byte)'S':
                case (byte)'K':
                case (byte)'N':
                    break;
                case (byte)'E':
                    throw new IOException("PostgreSQL startup error: " + ParseErrorMessage(payload));
                case (byte)'Z':
                    if (expectedServerSignature is not null && !saslCompleted)
                    {
                        throw new AuthenticationException("PostgreSQL server skipped SCRAM final verification.");
                    }
                    return;
                default:
                    throw new InvalidDataException($"Unexpected PostgreSQL startup message tag '{(char)tag}'.");
            }
        }
    }

    private static void ValidateScramMechanismOffered(ReadOnlySpan<byte> payload)
    {
        int pos = 0;
        while (pos < payload.Length)
        {
            int nul = payload[pos..].IndexOf((byte)0);
            if (nul <= 0)
            {
                break;
            }
            string mech = Encoding.ASCII.GetString(payload.Slice(pos, nul));
            if (mech == "SCRAM-SHA-256")
            {
                return;
            }
            pos += nul + 1;
        }
        throw new AuthenticationException("PostgreSQL server did not offer SCRAM-SHA-256.");
    }

    private async Task<(string Nonce, string Bare)> SendScramInitialAsync(CancellationToken cancellationToken)
    {
        byte[] nonceBytes = RandomNumberGenerator.GetBytes(18);
        string nonce = Convert.ToBase64String(nonceBytes);
        string bare = "n=,r=" + nonce;
        string clientFirst = "n,," + bare;
        byte[] firstBytes = StrictUtf8.GetBytes(clientFirst);
        byte[] mechBytes = "SCRAM-SHA-256\0"u8.ToArray();
        using MemoryStream ms = new();
        ms.Write(mechBytes);
        byte[] lenBuf = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBuf, firstBytes.Length);
        ms.Write(lenBuf);
        ms.Write(firstBytes);
        await SendFrontendMessageAsync((byte)'p', ms.ToArray(), cancellationToken);
        return (nonce, bare);
    }

    private async Task<byte[]> HandleScramContinueAsync(
        string serverFirst,
        string password,
        string clientNonce,
        string clientFirstBare,
        CancellationToken cancellationToken)
    {
        string? fullNonce = null;
        string? saltB64 = null;
        int iterations = 0;
        foreach (string part in serverFirst.Split(','))
        {
            if (part.StartsWith("r=", StringComparison.Ordinal))
            {
                fullNonce = part[2..];
            }
            else if (part.StartsWith("s=", StringComparison.Ordinal))
            {
                saltB64 = part[2..];
            }
            else if (part.StartsWith("i=", StringComparison.Ordinal))
            {
                _ = int.TryParse(part[2..], NumberStyles.None, CultureInfo.InvariantCulture, out iterations);
            }
        }
        if (string.IsNullOrEmpty(fullNonce)
            || !fullNonce.StartsWith(clientNonce, StringComparison.Ordinal)
            || fullNonce.Length == clientNonce.Length
            || string.IsNullOrEmpty(saltB64)
            || iterations is < 1 or > 1_000_000)
        {
            throw new AuthenticationException("Invalid SCRAM-SHA-256 server-first challenge.");
        }

        byte[] salt = Convert.FromBase64String(saltB64);
        byte[] saltedPassword = Rfc2898DeriveBytes.Pbkdf2(
            StrictUtf8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, 32);
        byte[] clientKey = HMACSHA256.HashData(saltedPassword, "Client Key"u8);
        byte[] storedKey = SHA256.HashData(clientKey);
        byte[] serverKey = HMACSHA256.HashData(saltedPassword, "Server Key"u8);
        string clientFinalNoProof = "c=biws,r=" + fullNonce;
        string authMessage = clientFirstBare + "," + serverFirst + "," + clientFinalNoProof;
        byte[] authBytes = StrictUtf8.GetBytes(authMessage);
        byte[] clientSig = HMACSHA256.HashData(storedKey, authBytes);
        byte[] clientProof = new byte[32];
        for (int i = 0; i < 32; i++)
        {
            clientProof[i] = (byte)(clientKey[i] ^ clientSig[i]);
        }
        byte[] serverSignature = HMACSHA256.HashData(serverKey, authBytes);
        CryptographicOperations.ZeroMemory(saltedPassword);
        CryptographicOperations.ZeroMemory(clientKey);

        string clientFinal = clientFinalNoProof + ",p=" + Convert.ToBase64String(clientProof);
        await SendFrontendMessageAsync((byte)'p', StrictUtf8.GetBytes(clientFinal), cancellationToken);
        return serverSignature;
    }

    private static void VerifyScramServerFinal(ReadOnlySpan<byte> payload, byte[]? expectedServerSignature)
    {
        if (expectedServerSignature is null)
        {
            throw new AuthenticationException("Unexpected SCRAM-SHA-256 final message.");
        }
        string serverFinal = StrictUtf8.GetString(payload);
        if (!serverFinal.StartsWith("v=", StringComparison.Ordinal))
        {
            throw new AuthenticationException("Missing SCRAM-SHA-256 server signature.");
        }
        byte[] actual = Convert.FromBase64String(serverFinal[2..]);
        if (!CryptographicOperations.FixedTimeEquals(actual, expectedServerSignature))
        {
            throw new AuthenticationException("PostgreSQL SCRAM-SHA-256 server signature mismatch.");
        }
    }

    private static string ComputeMd5Auth(string username, string password, ReadOnlySpan<byte> salt)
    {
        byte[] innerInput = StrictUtf8.GetBytes(password + username);
        byte[] innerHash = MD5.HashData(innerInput);
        string innerHex = Convert.ToHexStringLower(innerHash);
        byte[] outerInput = new byte[innerHex.Length + 4];
        Encoding.ASCII.GetBytes(innerHex, outerInput.AsSpan(0, innerHex.Length));
        salt.CopyTo(outerInput.AsSpan(innerHex.Length, 4));
        return "md5" + Convert.ToHexStringLower(MD5.HashData(outerInput));
    }

    public async Task<PostgresQueryResult> QueryAsync(
        string sql,
        int maxRows,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        byte[] sqlBytes = StrictUtf8.GetBytes(sql + "\0");
        await SendFrontendMessageAsync((byte)'Q', sqlBytes, cancellationToken);

        string[] columns = [];
        List<string?[]> rows = [];
        string? pendingError = null;
        while (true)
        {
            (byte tag, byte[] payload) = await ReadBackendFrameAsync(cancellationToken);
            switch (tag)
            {
                case (byte)'T':
                    columns = ParseRowDescription(payload);
                    break;
                case (byte)'D':
                    if (rows.Count >= maxRows)
                    {
                        throw new InvalidDataException("PostgreSQL query response exceeded MaxRows.");
                    }
                    rows.Add(ParseDataRow(payload, columns.Length));
                    break;
                case (byte)'C':
                case (byte)'I':
                case (byte)'N':
                case (byte)'S':
                    break;
                case (byte)'E':
                    pendingError = ParseErrorMessage(payload);
                    break;
                case (byte)'Z':
                    if (pendingError is not null)
                    {
                        throw new IOException("PostgreSQL query failed: " + pendingError);
                    }
                    return new PostgresQueryResult(columns, rows);
                default:
                    throw new InvalidDataException($"Unexpected PostgreSQL query message tag '{(char)tag}'.");
            }
        }
    }

    public async Task<(string SystemId, PostgresLsn XLogPos)> IdentifySystemAsync(CancellationToken cancellationToken)
    {
        PostgresQueryResult res = await QueryAsync("IDENTIFY_SYSTEM", 4, cancellationToken);
        if (res.Rows.Count == 0 || res.Rows[0].Length < 3)
        {
            throw new InvalidDataException("PostgreSQL IDENTIFY_SYSTEM returned no rows.");
        }
        string sysId = res.Rows[0][0] ?? string.Empty;
        PostgresLsn lsn = PostgresLsn.Parse(res.Rows[0][2] ?? "0/0");
        return (sysId, lsn);
    }

    public async Task<PostgresLsn?> EnsureLogicalSlotAsync(
        string slotName,
        bool autoCreateSlot,
        CancellationToken cancellationToken)
    {
        string literal = EscapeSqlLiteral(slotName);
        PostgresQueryResult existing = await QueryAsync(
            $"SELECT confirmed_flush_lsn FROM pg_replication_slots WHERE slot_name = '{literal}' AND plugin = 'pgoutput'",
            4,
            cancellationToken);
        if (existing.Rows.Count != 0)
        {
            string? lsnText = existing.Rows[0][0];
            return PostgresLsn.TryParse(lsnText, out PostgresLsn parsed) ? parsed : null;
        }
        if (!autoCreateSlot)
        {
            throw new InvalidOperationException($"PostgreSQL replication slot '{slotName}' does not exist.");
        }
        PostgresQueryResult created = await QueryAsync(
            $"CREATE_REPLICATION_SLOT \"{slotName}\" LOGICAL pgoutput NOEXPORT_SNAPSHOT",
            4,
            cancellationToken);
        if (created.Rows.Count != 0 && created.Rows[0].Length >= 2 && PostgresLsn.TryParse(created.Rows[0][1], out PostgresLsn consistent))
        {
            return consistent;
        }
        return null;
    }

    public async Task StartReplicationAsync(
        string slotName,
        PostgresLsn startLsn,
        string publicationName,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string cmd = $"START_REPLICATION SLOT \"{slotName}\" LOGICAL {startLsn} (proto_version '1', publication_names '{publicationName}')\0";
        await SendFrontendMessageAsync((byte)'Q', StrictUtf8.GetBytes(cmd), cancellationToken);
        while (true)
        {
            (byte tag, byte[] payload) = await ReadBackendFrameAsync(cancellationToken);
            if (tag == (byte)'W')
            {
                return;
            }
            if (tag == (byte)'N' || tag == (byte)'S')
            {
                continue;
            }
            if (tag == (byte)'E')
            {
                throw new IOException("PostgreSQL START_REPLICATION failed: " + ParseErrorMessage(payload));
            }
            throw new InvalidDataException($"Unexpected response to START_REPLICATION '{(char)tag}'.");
        }
    }

    public async Task<PostgresReplicationCopyMessage?> ReadCopyMessageAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        while (true)
        {
            (byte tag, byte[] payload) = await ReadBackendFrameAsync(cancellationToken);
            if (tag == (byte)'N' || tag == (byte)'S')
            {
                continue;
            }
            if (tag == (byte)'c' || tag == (byte)'Z')
            {
                return null;
            }
            if (tag == (byte)'E')
            {
                throw new IOException("PostgreSQL replication stream error: " + ParseErrorMessage(payload));
            }
            if (tag != (byte)'d' || payload.Length == 0)
            {
                throw new InvalidDataException($"Unexpected PostgreSQL replication frame '{(char)tag}'.");
            }
            byte sub = payload[0];
            if (sub == (byte)'w')
            {
                if (payload.Length < 25)
                {
                    throw new InvalidDataException("Truncated XLogData replication frame.");
                }
                ulong walStart = BinaryPrimitives.ReadUInt64BigEndian(payload.AsSpan(1, 8));
                ulong walEnd = BinaryPrimitives.ReadUInt64BigEndian(payload.AsSpan(9, 8));
                long micros = BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(17, 8));
                return new PostgresReplicationCopyMessage(
                    true,
                    new PostgresLsn(walStart),
                    new PostgresLsn(walEnd),
                    PostgresLsn.FromPostgresMicroseconds(micros),
                    false,
                    payload[25..]);
            }
            if (sub == (byte)'k')
            {
                if (payload.Length < 18)
                {
                    throw new InvalidDataException("Truncated PrimaryKeepalive replication frame.");
                }
                ulong walEnd = BinaryPrimitives.ReadUInt64BigEndian(payload.AsSpan(1, 8));
                long micros = BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(9, 8));
                bool replyRequested = payload[17] != 0;
                return new PostgresReplicationCopyMessage(
                    false,
                    PostgresLsn.Zero,
                    new PostgresLsn(walEnd),
                    PostgresLsn.FromPostgresMicroseconds(micros),
                    replyRequested,
                    []);
            }
            throw new InvalidDataException($"Unsupported CopyData message tag '{(char)sub}'.");
        }
    }

    public async Task SendStandbyStatusUpdateAsync(
        PostgresLsn writeLsn,
        PostgresLsn flushLsn,
        PostgresLsn applyLsn,
        DateTime utcNow,
        bool replyRequested,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        byte[] body = new byte[34];
        body[0] = (byte)'r';
        BinaryPrimitives.WriteUInt64BigEndian(body.AsSpan(1, 8), writeLsn.Value);
        BinaryPrimitives.WriteUInt64BigEndian(body.AsSpan(9, 8), flushLsn.Value);
        BinaryPrimitives.WriteUInt64BigEndian(body.AsSpan(17, 8), applyLsn.Value);
        BinaryPrimitives.WriteInt64BigEndian(body.AsSpan(25, 8), PostgresLsn.ToPostgresMicroseconds(utcNow));
        body[33] = replyRequested ? (byte)1 : (byte)0;
        await SendFrontendMessageAsync((byte)'d', body, cancellationToken);
    }

    public async Task SendCopyDoneAndTerminateAsync(CancellationToken cancellationToken)
    {
        if (_disposed)
        {
            return;
        }
        try
        {
            await SendFrontendMessageAsync((byte)'c', [], cancellationToken);
            await SendFrontendMessageAsync((byte)'X', [], cancellationToken);
        }
        catch
        {
        }
    }

    private async Task SendPasswordFrameAsync(byte[] passwordBytes, CancellationToken cancellationToken)
    {
        byte[] frame = new byte[passwordBytes.Length + 1];
        passwordBytes.CopyTo(frame, 0);
        await SendFrontendMessageAsync((byte)'p', frame, cancellationToken);
    }

    private async Task SendFrontendMessageAsync(byte tag, byte[] payload, CancellationToken cancellationToken)
    {
        byte[] frame = new byte[5 + payload.Length];
        frame[0] = tag;
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1, 4), 4 + payload.Length);
        payload.CopyTo(frame.AsSpan(5));
        await _stream.WriteAsync(frame, cancellationToken);
        await _stream.FlushAsync(cancellationToken);
    }

    private async Task<(byte Tag, byte[] Payload)> ReadBackendFrameAsync(CancellationToken cancellationToken)
    {
        byte[] header = new byte[5];
        await ReadExactAsync(_stream, header, cancellationToken);
        byte tag = header[0];
        int length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1, 4));
        if (length is < 4 or > MaxWireMessageBytes)
        {
            throw new InvalidDataException($"PostgreSQL frame length {length} is out of bounds.");
        }
        int bodyLen = length - 4;
        byte[] body = bodyLen == 0 ? [] : new byte[bodyLen];
        if (bodyLen > 0)
        {
            await ReadExactAsync(_stream, body, cancellationToken);
        }
        return (tag, body);
    }

    private static async Task ReadExactAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset), cancellationToken);
            if (read == 0)
            {
                throw new EndOfStreamException("PostgreSQL connection closed unexpectedly.");
            }
            offset += read;
        }
    }

    private static string[] ParseRowDescription(byte[] payload)
    {
        if (payload.Length < 2)
        {
            throw new InvalidDataException("Malformed PostgreSQL RowDescription.");
        }
        ushort count = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(0, 2));
        if (count > 1_024)
        {
            throw new InvalidDataException("PostgreSQL RowDescription column count exceeds limit.");
        }
        string[] cols = new string[count];
        int pos = 2;
        for (int i = 0; i < count; i++)
        {
            int nul = payload.AsSpan(pos).IndexOf((byte)0);
            if (nul < 0 || pos + nul + 19 > payload.Length)
            {
                throw new InvalidDataException("Malformed PostgreSQL RowDescription column entry.");
            }
            cols[i] = StrictUtf8.GetString(payload.AsSpan(pos, nul));
            pos += nul + 1 + 18;
        }
        return cols;
    }

    private static string?[] ParseDataRow(byte[] payload, int expectedColumns)
    {
        if (payload.Length < 2)
        {
            throw new InvalidDataException("Malformed PostgreSQL DataRow.");
        }
        ushort count = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(0, 2));
        if (count != expectedColumns)
        {
            throw new InvalidDataException("PostgreSQL DataRow column count mismatch.");
        }
        string?[] row = new string?[count];
        int pos = 2;
        for (int i = 0; i < count; i++)
        {
            if (pos + 4 > payload.Length)
            {
                throw new InvalidDataException("Truncated PostgreSQL DataRow field length.");
            }
            int len = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(pos, 4));
            pos += 4;
            if (len == -1)
            {
                row[i] = null;
            }
            else
            {
                if (len < 0 || pos + len > payload.Length)
                {
                    throw new InvalidDataException("Invalid PostgreSQL DataRow field length.");
                }
                row[i] = StrictUtf8.GetString(payload.AsSpan(pos, len));
                pos += len;
            }
        }
        return row;
    }

    private static string ParseErrorMessage(byte[] payload)
    {
        string? code = null;
        string? msg = null;
        int pos = 0;
        while (pos < payload.Length)
        {
            byte field = payload[pos++];
            if (field == 0)
            {
                break;
            }
            int nul = payload.AsSpan(pos).IndexOf((byte)0);
            if (nul < 0)
            {
                break;
            }
            string val = StrictUtf8.GetString(payload.AsSpan(pos, nul));
            pos += nul + 1;
            if (field == (byte)'C')
            {
                code = val;
            }
            else if (field == (byte)'M')
            {
                msg = val;
            }
        }
        return (code ?? "unknown") + ": " + (msg ?? "error");
    }

    private static void WriteCStringPair(MemoryStream ms, string key, string value)
    {
        byte[] k = StrictUtf8.GetBytes(key);
        byte[] v = StrictUtf8.GetBytes(value);
        ms.Write(k);
        ms.WriteByte(0);
        ms.Write(v);
        ms.WriteByte(0);
    }

    public static string EscapeSqlLiteral(string value) => value.Replace("'", "''", StringComparison.Ordinal);

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        try
        {
            await _stream.DisposeAsync();
        }
        catch
        {
        }
        try
        {
            _socket.Dispose();
        }
        catch
        {
        }
    }
}
