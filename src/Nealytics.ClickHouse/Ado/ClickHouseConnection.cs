namespace Nealytics.ClickHouse;

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Nealytics.ClickHouse.Exceptions;
using Nealytics.ClickHouse.IO;
using Nealytics.ClickHouse.Types;

public sealed class ClickHouseConnection : DbConnection
{
    private ClickHouseConnectionStringBuilder _builder;
    private ClickHouseWireSession? _session;
    private ConnectionState _state = ConnectionState.Closed;
    private Dictionary<string, string>? _defaultQuerySettings;

    public ClickHouseConnection()
    {
        _builder = new ClickHouseConnectionStringBuilder();
    }

    public ClickHouseConnection(string connectionString)
    {
        _builder = new ClickHouseConnectionStringBuilder(connectionString);
    }

    [AllowNull]
    public override string ConnectionString
    {
        get => _builder.ConnectionString;
        set => _builder = new ClickHouseConnectionStringBuilder(value);
    }

    public override string Database => _builder.Database;

    public override string DataSource => _builder.Host;

    public override string ServerVersion => _session is null
        ? string.Empty
        : $"{_session.ServerInfo.MajorVersion}.{_session.ServerInfo.MinorVersion}.{_session.ServerInfo.PatchVersion}";

    public ulong NegotiatedRevision => _session?.EffectiveRevision ?? 0UL;

    public override ConnectionState State =>
        _session is { IsBroken: true } ? ConnectionState.Broken : _state;

    public IReadOnlyDictionary<string, string>? DefaultQuerySettings
    {
        get => _defaultQuerySettings;
        set => _defaultQuerySettings = value is null ? null : new Dictionary<string, string>(value, StringComparer.Ordinal);
    }

    internal ClickHouseConnectionStringBuilder Settings => _builder;

    internal ClickHouseWireSession RequireOpenSession()
    {
        if (_state != ConnectionState.Open || _session is null)
        {
            throw new ClickHouseException(
                ClickHouseErrorCodes.InvalidConnectionState,
                "ClickHouse connection is not open.");
        }
        if (_session.IsBroken)
        {
            throw new ClickHouseException(
                ClickHouseErrorCodes.InvalidConnectionState,
                "ClickHouse connection is in a broken state.");
        }
        return _session;
    }

    public override void Open() => OpenAsync(CancellationToken.None).GetAwaiter().GetResult();

    public override async Task OpenAsync(CancellationToken cancellationToken)
    {
        if (_state == ConnectionState.Open && _session is not null && !_session.IsBroken)
        {
            return;
        }

        if (_session is not null)
        {
            await _session.DisposeAsync().ConfigureAwait(false);
            _session = null;
        }

        _state = ConnectionState.Connecting;
        try
        {
            _session = await ClickHouseWireSession.ConnectAsync(_builder, cancellationToken).ConfigureAwait(false);
            _state = ConnectionState.Open;
        }
        catch
        {
            _state = ConnectionState.Closed;
            throw;
        }
    }

    public override void Close() => CloseAsync().GetAwaiter().GetResult();

    public override async Task CloseAsync()
    {
        _state = ConnectionState.Closed;
        ClickHouseWireSession? session = _session;
        _session = null;
        if (session is not null)
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    public new ClickHouseCommand CreateCommand() => new(this);

    public ClickHouseCommand CreateCommand(string commandText) => new(this, commandText);

    protected override DbCommand CreateDbCommand() => new ClickHouseCommand(this);

    public Task<bool> TryPingAsync(CancellationToken cancellationToken = default) =>
        PingCoreAsync(cancellationToken);

    private async Task<bool> PingCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            ClickHouseWireSession session = RequireOpenSession();
            await session.PingAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is ClickHouseException or IOException or SocketException)
        {
            return false;
        }
    }

    public async Task<ClickHouseColumnWriter> CreateColumnWriterAsync(
        string insertSql,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(insertSql))
        {
            throw new ArgumentException("Insert SQL statement must not be empty.", nameof(insertSql));
        }

        cancellationToken.ThrowIfCancellationRequested();

        ClickHouseWireSession session = RequireOpenSession();
        ClickHouseBlock? schemaBlock = null;

        try
        {
            string queryId = Guid.NewGuid().ToString("N");
            await session.SendQueryAsync(queryId, insertSql, null, _defaultQuerySettings, cancellationToken).ConfigureAwait(false);

            while (true)
            {
                ClickHouseBlock? next = await session.ReadNextBlockAsync(insertSql, cancellationToken).ConfigureAwait(false);
                if (next is null)
                {
                    throw new ClickHouseException(
                        ClickHouseErrorCodes.ProtocolError,
                        "ClickHouse ended the stream before returning the insert table schema.");
                }

                if (next.Schemas.Count > 0)
                {
                    schemaBlock = next;
                    break;
                }

                next.Dispose();
            }

            ClickHouseBlock resolved = schemaBlock;
            schemaBlock = null;
            return new ClickHouseColumnWriter(session, resolved, insertSql);
        }
        catch (ClickHouseServerException)
        {
            schemaBlock?.Dispose();
            throw;
        }
        catch
        {
            schemaBlock?.Dispose();
            session.MarkBroken();
            throw;
        }
    }

    public override void ChangeDatabase(string databaseName) => _builder.Database = databaseName;

    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
        throw new NotSupportedException("ClickHouse does not support multi-statement ADO transactions.");

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Close();
        }
        base.Dispose(disposing);
    }

    public override ValueTask DisposeAsync() => new(CloseAsync());
}
