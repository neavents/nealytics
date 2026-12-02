namespace Nealytics.ClickHouse.Exceptions;

using System;

public sealed class ClickHouseServerException : ClickHouseException
{
    public ClickHouseServerException(
        int serverErrorCode,
        string serverErrorName,
        string message,
        string serverStackTrace,
        string? query = null)
        : base(ClickHouseErrorCodes.ProtocolError, message)
    {
        ServerErrorCode = serverErrorCode;
        ServerErrorName = serverErrorName ?? string.Empty;
        ServerStackTrace = serverStackTrace ?? string.Empty;
        Query = query;
    }

    public int ServerErrorCode { get; }

    public string ServerErrorName { get; }

    public string ServerStackTrace { get; }

    public string? Query { get; }
}
