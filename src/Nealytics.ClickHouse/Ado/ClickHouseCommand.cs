namespace Nealytics.ClickHouse;

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Nealytics.ClickHouse.IO;
using Nealytics.ClickHouse.Types;

public sealed class ClickHouseCommand : DbCommand
{
    private readonly ClickHouseParameterCollection _parameters = new();
    private ClickHouseConnection? _connection;
    private string _commandText = string.Empty;
    private int _commandTimeoutSeconds;

    public ClickHouseCommand()
    {
    }

    public ClickHouseCommand(ClickHouseConnection connection)
    {
        _connection = connection;
        _commandTimeoutSeconds = (int)connection.Settings.CommandTimeout.TotalSeconds;
    }

    public ClickHouseCommand(ClickHouseConnection connection, string commandText)
        : this(connection)
    {
        _commandText = commandText ?? string.Empty;
    }

    [AllowNull]
    public override string CommandText
    {
        get => _commandText;
        set => _commandText = value ?? string.Empty;
    }

    public override int CommandTimeout
    {
        get => _commandTimeoutSeconds > 0 ? _commandTimeoutSeconds : 30;
        set => _commandTimeoutSeconds = value;
    }

    public override CommandType CommandType { get; set; } = CommandType.Text;

    public override bool DesignTimeVisible { get; set; }

    public new ClickHouseParameterCollection Parameters => _parameters;

    protected override DbParameterCollection DbParameterCollection => _parameters;

    protected override DbConnection? DbConnection
    {
        get => _connection;
        set => _connection = (ClickHouseConnection?)value;
    }

    protected override DbTransaction? DbTransaction { get; set; }

    public override UpdateRowSource UpdatedRowSource { get; set; } = UpdateRowSource.None;

    public override void Cancel()
    {
    }

    public override void Prepare()
    {
    }

    protected override DbParameter CreateDbParameter() => new ClickHouseParameter();

    public override int ExecuteNonQuery() => ExecuteNonQueryAsync(CancellationToken.None).GetAwaiter().GetResult();

    public override async Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken)
    {
        await using ClickHouseDataReader reader = await ExecuteReaderAsync(CommandBehavior.Default, cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
        }
        return 0;
    }

    public override object? ExecuteScalar() => ExecuteScalarAsync(CancellationToken.None).GetAwaiter().GetResult();

    public override async Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken)
    {
        await using ClickHouseDataReader reader = await ExecuteReaderAsync(CommandBehavior.Default, cancellationToken).ConfigureAwait(false);
        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false) && reader.FieldCount > 0)
        {
            object raw = reader.GetValue(0);
            return raw is DBNull ? null : raw;
        }
        return null;
    }

    public new Task<ClickHouseDataReader> ExecuteReaderAsync(CancellationToken cancellationToken = default) =>
        ExecuteReaderAsync(CommandBehavior.Default, cancellationToken);

    public new async Task<ClickHouseDataReader> ExecuteReaderAsync(
        CommandBehavior behavior,
        CancellationToken cancellationToken = default)
    {
        ClickHouseConnection connection = _connection
            ?? throw new InvalidOperationException("ClickHouseCommand.Connection must be set before execution.");
        ClickHouseWireSession session = connection.RequireOpenSession();

        if (string.IsNullOrWhiteSpace(_commandText))
        {
            throw new InvalidOperationException("ClickHouseCommand.CommandText must not be empty.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        CancellationTokenSource? timeoutCts = null;
        CancellationTokenSource? linkedCts = null;
        CancellationToken effectiveToken = cancellationToken;
        int timeoutSeconds = _commandTimeoutSeconds;
        if (timeoutSeconds > 0)
        {
            timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
            effectiveToken = linkedCts.Token;
        }

        IReadOnlyDictionary<string, string>? settings = connection.DefaultQuerySettings;
        IReadOnlyList<ClickHouseParameter> parameters = _parameters.Items;
        string queryId = Guid.NewGuid().ToString("N");

        try
        {
            await session.SendQueryAsync(
                queryId,
                _commandText,
                parameters.Count > 0 ? parameters : null,
                settings,
                effectiveToken).ConfigureAwait(false);

            ClickHouseDataReader reader = new(session, _commandText, linkedCts, timeoutCts);
            linkedCts = null;
            timeoutCts = null;
            await reader.InitializeSchemaAsync(effectiveToken).ConfigureAwait(false);
            return reader;
        }
        catch (Nealytics.ClickHouse.Exceptions.ClickHouseServerException)
        {
            linkedCts?.Dispose();
            timeoutCts?.Dispose();
            throw;
        }
        catch
        {
            session.MarkBroken();
            linkedCts?.Dispose();
            timeoutCts?.Dispose();
            throw;
        }
    }

    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) =>
        ExecuteReaderAsync(behavior, CancellationToken.None).GetAwaiter().GetResult();

    protected override Task<DbDataReader> ExecuteDbDataReaderAsync(
        CommandBehavior behavior,
        CancellationToken cancellationToken) =>
        ExecuteReaderAsync(behavior, cancellationToken).ContinueWith(
            static t => (DbDataReader)t.GetAwaiter().GetResult(),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
}
