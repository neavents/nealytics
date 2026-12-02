namespace Nealytics.ClickHouse.IO;

using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Nealytics.ClickHouse.Exceptions;
using Nealytics.ClickHouse.Protocol;
using Nealytics.ClickHouse.Types;

internal sealed record ClickHouseServerInfo(
    string ServerName,
    ulong MajorVersion,
    ulong MinorVersion,
    ulong ProtocolRevision,
    string TimeZone,
    string DisplayName,
    ulong PatchVersion);

internal sealed class ClickHouseWireSession : IAsyncDisposable
{
    private readonly Socket _socket;
    private readonly Stream _stream;
    private readonly ClickHouseWireReader _reader;
    private readonly ClickHouseWireWriter _writer;
    private readonly ClickHouseConnectionStringBuilder _settings;
    private bool _broken;

    private ClickHouseWireSession(
        Socket socket,
        Stream stream,
        ClickHouseConnectionStringBuilder settings,
        ClickHouseServerInfo serverInfo,
        ulong effectiveRevision)
    {
        _socket = socket;
        _stream = stream;
        _settings = settings;
        ServerInfo = serverInfo;
        EffectiveRevision = effectiveRevision;
        _reader = new ClickHouseWireReader(stream, settings.BufferSize);
        _writer = new ClickHouseWireWriter(settings.BufferSize);
    }

    public ClickHouseServerInfo ServerInfo { get; }

    public ulong EffectiveRevision { get; }

    public bool IsBroken => _broken;

    public void MarkBroken() => _broken = true;

    public static async Task<ClickHouseWireSession> ConnectAsync(
        ClickHouseConnectionStringBuilder settings,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<ClickHouseEndpoint> endpoints = settings.ResolveEndpoints();
        Exception? lastFailure = null;

        for (int i = 0; i < endpoints.Count; i++)
        {
            ClickHouseEndpoint endpoint = endpoints[i];
            try
            {
                return await ConnectSingleEndpointAsync(endpoint, settings, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is SocketException or IOException or TimeoutException or ClickHouseException { ErrorCode: ClickHouseErrorCodes.NetworkError or ClickHouseErrorCodes.ConnectionClosed })
            {
                lastFailure = error;
            }
        }

        throw new ClickHouseException(
            ClickHouseErrorCodes.NetworkError,
            $"Failed to connect to ClickHouse ({lastFailure?.Message ?? "no endpoints available"}).",
            lastFailure);
    }

    private static async Task<ClickHouseWireSession> ConnectSingleEndpointAsync(
        ClickHouseEndpoint endpoint,
        ClickHouseConnectionStringBuilder settings,
        CancellationToken cancellationToken)
    {
        Socket socket = new(SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true,
            ReceiveBufferSize = settings.BufferSize,
            SendBufferSize = settings.BufferSize,
        };

        Stream? stream = null;
        try
        {
            using CancellationTokenSource connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connectCts.CancelAfter(settings.ConnectTimeout);
            try
            {
                await socket.ConnectAsync(endpoint.Host, endpoint.Port, connectCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException canceled) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"Timed out connecting to ClickHouse at {endpoint.Host}:{endpoint.Port}.", canceled);
            }

            stream = new NetworkStream(socket, ownsSocket: true);
            if (settings.Tls)
            {
                stream = await AuthenticateTlsAsync(stream, endpoint.Host, settings, connectCts.Token).ConfigureAwait(false);
            }

            ClickHouseWireReader helloReader = new(stream, settings.BufferSize);
            ClickHouseWireWriter helloWriter = new(4_096);
            try
            {
                WriteClientHello(helloWriter, settings);
                await helloWriter.FlushRawAsync(stream, connectCts.Token).ConfigureAwait(false);
                await stream.FlushAsync(connectCts.Token).ConfigureAwait(false);

                ClickHouseServerInfo serverInfo = await ReadServerHelloAsync(helloReader, connectCts.Token).ConfigureAwait(false);
                ulong effectiveRev = Math.Min(ClickHouseProtocolRevision.ClientRevision, serverInfo.ProtocolRevision);

                if (effectiveRev >= ClickHouseProtocolRevision.WithAddendum)
                {
                    helloWriter.WriteString(settings.QuotaKey);
                    await helloWriter.FlushRawAsync(stream, connectCts.Token).ConfigureAwait(false);
                    await stream.FlushAsync(connectCts.Token).ConfigureAwait(false);
                }

                ClickHouseWireSession session = new(socket, stream, settings, serverInfo, effectiveRev);
                stream = null;
                return session;
            }
            finally
            {
                helloWriter.Dispose();
                helloReader.Dispose();
            }
        }
        catch
        {
            if (stream is not null)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                socket.Dispose();
            }
            throw;
        }
    }

    private static async Task<Stream> AuthenticateTlsAsync(
        Stream networkStream,
        string endpointHost,
        ClickHouseConnectionStringBuilder settings,
        CancellationToken cancellationToken)
    {
        X509Certificate2Collection? customRoots = null;
        if (settings.TlsCaFile is not null)
        {
            customRoots = [];
            customRoots.ImportFromPemFile(settings.TlsCaFile);
        }

        SslStream ssl = new(networkStream, leaveInnerStreamOpen: false, (_, cert, chain, sslErrors) =>
        {
            if (settings.AllowInvalidServerCertificate)
            {
                return true;
            }
            if (customRoots is null)
            {
                return sslErrors == SslPolicyErrors.None;
            }
            if ((sslErrors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None)
            {
                return false;
            }
            if (cert is null || chain is null)
            {
                return false;
            }
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Clear();
            chain.ChainPolicy.CustomTrustStore.AddRange(customRoots);
            using X509Certificate2 leaf = X509CertificateLoader.LoadCertificate(cert.GetRawCertData());
            return chain.Build(leaf);
        });

        try
        {
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = settings.TlsServerName ?? endpointHost,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            }, cancellationToken).ConfigureAwait(false);
            return ssl;
        }
        catch
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static void WriteClientHello(ClickHouseWireWriter writer, ClickHouseConnectionStringBuilder settings)
    {
        writer.WriteVarUInt(ClickHouseClientPacket.Hello);
        writer.WriteString("Nealytics.ClickHouse");
        writer.WriteVarUInt(1);
        writer.WriteVarUInt(0);
        writer.WriteVarUInt(ClickHouseProtocolRevision.ClientRevision);
        writer.WriteString(settings.Database);
        writer.WriteString(settings.User);
        writer.WriteString(settings.Password);
    }

    private static async Task<ClickHouseServerInfo> ReadServerHelloAsync(
        ClickHouseWireReader reader,
        CancellationToken cancellationToken)
    {
        ulong packetId = await reader.ReadVarUIntAsync(cancellationToken).ConfigureAwait(false);
        if (packetId == ClickHouseServerPacket.Exception)
        {
            throw await ReadServerExceptionAsync(reader, null, cancellationToken).ConfigureAwait(false);
        }
        if (packetId != ClickHouseServerPacket.Hello)
        {
            throw new ClickHouseException(
                ClickHouseErrorCodes.ProtocolError,
                $"Expected ServerHello packet (0), received packet {packetId}.");
        }

        string serverName = await reader.ReadStringAsync(cancellationToken).ConfigureAwait(false);
        ulong major = await reader.ReadVarUIntAsync(cancellationToken).ConfigureAwait(false);
        ulong minor = await reader.ReadVarUIntAsync(cancellationToken).ConfigureAwait(false);
        ulong rev = await reader.ReadVarUIntAsync(cancellationToken).ConfigureAwait(false);
        ulong effectiveRev = Math.Min(ClickHouseProtocolRevision.ClientRevision, rev);
        string tz = effectiveRev >= ClickHouseProtocolRevision.WithServerTimezone
            ? await reader.ReadStringAsync(cancellationToken).ConfigureAwait(false)
            : "UTC";
        string displayName = effectiveRev >= ClickHouseProtocolRevision.WithServerDisplayName
            ? await reader.ReadStringAsync(cancellationToken).ConfigureAwait(false)
            : serverName;
        ulong patch = effectiveRev >= ClickHouseProtocolRevision.WithClientVersionPatch
            ? await reader.ReadVarUIntAsync(cancellationToken).ConfigureAwait(false)
            : 0UL;

        if (effectiveRev >= ClickHouseProtocolRevision.WithPasswordComplexityRules)
        {
            ulong rulesCount = await reader.ReadVarUIntAsync(cancellationToken).ConfigureAwait(false);
            for (ulong i = 0; i < rulesCount; i++)
            {
                _ = await reader.ReadStringAsync(cancellationToken).ConfigureAwait(false);
                _ = await reader.ReadStringAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        if (effectiveRev >= ClickHouseProtocolRevision.WithNonce)
        {
            _ = await reader.ReadInt64LEAsync(cancellationToken).ConfigureAwait(false);
        }

        return new ClickHouseServerInfo(serverName, major, minor, rev, tz, displayName, patch);
    }

    public async Task PingAsync(CancellationToken cancellationToken)
    {
        _writer.Reset();
        _writer.WriteVarUInt(ClickHouseClientPacket.Ping);
        await _writer.FlushRawAsync(_stream, cancellationToken).ConfigureAwait(false);
        await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);

        while (true)
        {
            ulong packetId = await _reader.ReadVarUIntAsync(cancellationToken).ConfigureAwait(false);
            if (packetId == ClickHouseServerPacket.Pong)
            {
                return;
            }
            if (packetId == ClickHouseServerPacket.Exception)
            {
                throw await ReadServerExceptionAsync(_reader, null, cancellationToken).ConfigureAwait(false);
            }
            throw new ClickHouseException(ClickHouseErrorCodes.ProtocolError, $"Unexpected packet {packetId} during Ping.");
        }
    }

    public async Task SendQueryAsync(
        string queryId,
        string sql,
        IReadOnlyList<ClickHouseParameter>? parameters,
        IReadOnlyDictionary<string, string>? querySettings,
        CancellationToken cancellationToken)
    {
        bool compression = _settings.CompressionMethod != ClickHouseCompressionMethod.None;
        string preparedSql = ClickHouseSqlParameters.PrepareSql(sql, parameters, EffectiveRevision, out bool useWireParameters);

        _writer.Reset();
        _writer.WriteVarUInt(ClickHouseClientPacket.Query);
        _writer.WriteString(queryId);

        WriteClientInfo(_writer, _settings.QuotaKey, EffectiveRevision);
        WriteQuerySettings(_writer, querySettings, _settings.CompressionMethod, EffectiveRevision);

        if (EffectiveRevision >= ClickHouseProtocolRevision.WithInterserverSecret)
        {
            _writer.WriteString(string.Empty);
        }

        _writer.WriteVarUInt(2);
        _writer.WriteVarUInt(compression ? 1UL : 0UL);
        _writer.WriteString(preparedSql);

        if (EffectiveRevision >= ClickHouseProtocolRevision.WithParameters)
        {
            WriteParameters(_writer, useWireParameters ? parameters : null);
        }

        await _writer.FlushRawAsync(_stream, cancellationToken).ConfigureAwait(false);
        await SendEmptyDataPacketAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SendDataBlockAsync(
        IReadOnlyList<ClickHouseColumnSchema> serverColumns,
        IReadOnlyDictionary<string, IClickHouseColumnSource> sources,
        int rowCount,
        CancellationToken cancellationToken)
    {
        _writer.Reset();
        _writer.WriteVarUInt(ClickHouseClientPacket.Data);
        _writer.WriteString(string.Empty);
        await _writer.FlushRawAsync(_stream, cancellationToken).ConfigureAwait(false);

        ClickHouseBlockEncoder.WriteDataBlock(_writer, serverColumns, sources, rowCount, EffectiveRevision);

        ClickHouseCompressionMethod method = _settings.CompressionMethod;
        if (method != ClickHouseCompressionMethod.None)
        {
            await _writer.FlushCompressedAsync(_stream, method, _settings.ZstdCompressionLevel, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await _writer.FlushRawAsync(_stream, cancellationToken).ConfigureAwait(false);
        }

        await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SendEmptyDataPacketAsync(CancellationToken cancellationToken)
    {
        _writer.Reset();
        _writer.WriteVarUInt(ClickHouseClientPacket.Data);
        _writer.WriteString(string.Empty);
        await _writer.FlushRawAsync(_stream, cancellationToken).ConfigureAwait(false);

        ClickHouseBlockEncoder.WriteEmptyBlockHeader(_writer);

        ClickHouseCompressionMethod method = _settings.CompressionMethod;
        if (method != ClickHouseCompressionMethod.None)
        {
            await _writer.FlushCompressedAsync(_stream, method, _settings.ZstdCompressionLevel, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await _writer.FlushRawAsync(_stream, cancellationToken).ConfigureAwait(false);
        }

        await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<ClickHouseBlock?> ReadNextBlockAsync(string? queryText, CancellationToken cancellationToken)
    {
        bool compressed = _settings.CompressionMethod != ClickHouseCompressionMethod.None;
        while (true)
        {
            ulong packetId = await _reader.ReadVarUIntAsync(cancellationToken).ConfigureAwait(false);
            switch (packetId)
            {
                case ClickHouseServerPacket.Data:
                case ClickHouseServerPacket.Totals:
                case ClickHouseServerPacket.Extremes:
                {
                    _ = await _reader.ReadStringAsync(cancellationToken).ConfigureAwait(false);
                    ClickHouseBlock block = await ClickHouseColumnReader
                        .ReadBlockAsync(_reader, EffectiveRevision, compressed, cancellationToken)
                        .ConfigureAwait(false);
                    return block;
                }
                case ClickHouseServerPacket.EndOfStream:
                    return null;
                case ClickHouseServerPacket.Exception:
                {
                    ClickHouseServerException serverEx = await ReadServerExceptionAsync(_reader, queryText, cancellationToken).ConfigureAwait(false);
                    if (serverEx.ServerErrorCode is 26 or 101)
                    {
                        _broken = true;
                    }
                    throw serverEx;
                }
                case ClickHouseServerPacket.Progress:
                    await SkipProgressPacketAsync(_reader, EffectiveRevision, cancellationToken).ConfigureAwait(false);
                    break;
                case ClickHouseServerPacket.ProfileInfo:
                    await SkipProfileInfoPacketAsync(_reader, cancellationToken).ConfigureAwait(false);
                    break;
                case ClickHouseServerPacket.ProfileEvents:
                case ClickHouseServerPacket.Log:
                case ClickHouseServerPacket.TableColumns:
                {
                    if (packetId == ClickHouseServerPacket.TableColumns)
                    {
                        _ = await _reader.ReadStringAsync(cancellationToken).ConfigureAwait(false);
                        _ = await _reader.ReadStringAsync(cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        _ = await _reader.ReadStringAsync(cancellationToken).ConfigureAwait(false);
                        using ClickHouseBlock ignored = await ClickHouseColumnReader
                            .ReadBlockAsync(_reader, EffectiveRevision, false, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    break;
                }
                default:
                    _broken = true;
                    throw new ClickHouseException(
                        ClickHouseErrorCodes.ProtocolError,
                        $"Unexpected ClickHouse server packet type {packetId}.");
            }
        }
    }

    private static void WriteClientInfo(ClickHouseWireWriter writer, string quotaKey, ulong rev)
    {
        writer.WriteByte(1);
        writer.WriteString(string.Empty);
        writer.WriteString(string.Empty);
        writer.WriteString("0.0.0.0:0");
        if (rev >= ClickHouseProtocolRevision.WithInitialQueryStartTime)
        {
            writer.WriteInt64LE(0L);
        }
        writer.WriteByte(1);
        writer.WriteString(string.Empty);
        writer.WriteString(string.Empty);
        writer.WriteString("Nealytics.ClickHouse");
        writer.WriteVarUInt(1);
        writer.WriteVarUInt(0);
        writer.WriteVarUInt(rev);
        if (rev >= ClickHouseProtocolRevision.WithQuotaKey)
        {
            writer.WriteString(quotaKey);
        }
        if (rev >= ClickHouseProtocolRevision.WithDistributedDepth)
        {
            writer.WriteVarUInt(0);
        }
        writer.WriteVarUInt(0);
        if (rev >= ClickHouseProtocolRevision.WithOpentelemetry)
        {
            writer.WriteByte(0);
        }
        if (rev >= ClickHouseProtocolRevision.WithParallelReplicas)
        {
            writer.WriteVarUInt(0);
            writer.WriteVarUInt(0);
            writer.WriteVarUInt(0);
        }
    }

    private static void WriteQuerySettings(
        ClickHouseWireWriter writer,
        IReadOnlyDictionary<string, string>? settings,
        ClickHouseCompressionMethod compressionMethod,
        ulong rev)
    {
        bool emitMethodSetting = compressionMethod == ClickHouseCompressionMethod.Zstd
            && (settings is null || !settings.ContainsKey("network_compression_method"));

        if (rev >= ClickHouseProtocolRevision.WithSettingsSerializedAsStrings)
        {
            if (emitMethodSetting)
            {
                writer.WriteString("network_compression_method");
                writer.WriteVarUInt(1);
                writer.WriteString("zstd");
            }

            if (settings is not null)
            {
                foreach (KeyValuePair<string, string> entry in settings)
                {
                    writer.WriteString(entry.Key);
                    writer.WriteVarUInt(1);
                    writer.WriteString(entry.Value);
                }
            }
        }

        writer.WriteString(string.Empty);
    }

    private static void WriteParameters(ClickHouseWireWriter writer, IReadOnlyList<ClickHouseParameter>? parameters)
    {
        if (parameters is not null)
        {
            for (int i = 0; i < parameters.Count; i++)
            {
                ClickHouseParameter param = parameters[i];
                if (string.IsNullOrEmpty(param.ParameterName))
                {
                    throw new ClickHouseException(ClickHouseErrorCodes.QueryParameterError, "ClickHouse parameter name must not be empty.");
                }
                writer.WriteString(ClickHouseSqlParameters.GetWireParameterName(param.ParameterName));
                writer.WriteVarUInt(2);
                writer.WriteString(ClickHouseParameterFormatter.FormatCustomWireValue(param.Value));
            }
        }

        writer.WriteString(string.Empty);
    }

    private static async ValueTask<ClickHouseServerException> ReadServerExceptionAsync(
        ClickHouseWireReader reader,
        string? queryText,
        CancellationToken cancellationToken)
    {
        int code = await reader.ReadInt32LEAsync(cancellationToken).ConfigureAwait(false);
        string name = await reader.ReadStringAsync(cancellationToken).ConfigureAwait(false);
        string message = await reader.ReadStringAsync(cancellationToken).ConfigureAwait(false);
        string stackTrace = await reader.ReadStringAsync(cancellationToken).ConfigureAwait(false);
        byte hasNested = await reader.ReadByteAsync(cancellationToken).ConfigureAwait(false);
        if (hasNested != 0)
        {
            _ = await ReadServerExceptionAsync(reader, queryText, cancellationToken).ConfigureAwait(false);
        }

        return new ClickHouseServerException(code, name, message, stackTrace, queryText);
    }

    private static async ValueTask SkipProgressPacketAsync(
        ClickHouseWireReader reader,
        ulong rev,
        CancellationToken cancellationToken)
    {
        _ = await reader.ReadVarUIntAsync(cancellationToken).ConfigureAwait(false);
        _ = await reader.ReadVarUIntAsync(cancellationToken).ConfigureAwait(false);
        _ = await reader.ReadVarUIntAsync(cancellationToken).ConfigureAwait(false);
        if (rev >= ClickHouseProtocolRevision.WithTotalBytesInProgress)
        {
            _ = await reader.ReadVarUIntAsync(cancellationToken).ConfigureAwait(false);
        }
        _ = await reader.ReadVarUIntAsync(cancellationToken).ConfigureAwait(false);
        _ = await reader.ReadVarUIntAsync(cancellationToken).ConfigureAwait(false);
        if (rev >= ClickHouseProtocolRevision.WithServerQueryTimeInProgress)
        {
            _ = await reader.ReadVarUIntAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async ValueTask SkipProfileInfoPacketAsync(
        ClickHouseWireReader reader,
        CancellationToken cancellationToken)
    {
        _ = await reader.ReadVarUIntAsync(cancellationToken).ConfigureAwait(false);
        _ = await reader.ReadVarUIntAsync(cancellationToken).ConfigureAwait(false);
        _ = await reader.ReadVarUIntAsync(cancellationToken).ConfigureAwait(false);
        _ = await reader.ReadByteAsync(cancellationToken).ConfigureAwait(false);
        _ = await reader.ReadVarUIntAsync(cancellationToken).ConfigureAwait(false);
        _ = await reader.ReadByteAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        _writer.Dispose();
        _reader.Dispose();
        await _stream.DisposeAsync().ConfigureAwait(false);
    }
}
