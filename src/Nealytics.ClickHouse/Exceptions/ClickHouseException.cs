namespace Nealytics.ClickHouse.Exceptions;

using System;
using System.Data.Common;

public class ClickHouseException : DbException
{
    public ClickHouseException(int errorCode, string message)
        : base(message)
    {
        ErrorCode = errorCode;
    }

    public ClickHouseException(int errorCode, string message, Exception? innerException)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
    }

    public override int ErrorCode { get; }
}
