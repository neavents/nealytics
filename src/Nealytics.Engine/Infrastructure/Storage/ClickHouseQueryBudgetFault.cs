namespace Nealytics.Engine.Infrastructure.Storage;

using System;
using Octonica.ClickHouseClient.Exceptions;

public static class ClickHouseQueryBudgetFault
{
    public const int TooManyRows = 158;
    public const int TooManyBytes = 307;
    public const int TooManyRowsOrBytes = 396;

    public static bool IsBudgetExceeded(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is ClickHouseServerException server
                && (server.ServerErrorCode == TooManyRows
                    || server.ServerErrorCode == TooManyBytes
                    || server.ServerErrorCode == TooManyRowsOrBytes))
            {
                return true;
            }
        }
        return false;
    }
}
