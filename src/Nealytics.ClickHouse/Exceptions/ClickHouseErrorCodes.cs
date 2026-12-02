namespace Nealytics.ClickHouse.Exceptions;

public static class ClickHouseErrorCodes
{
    public const int ConnectionClosed = 1;
    public const int NetworkError = 2;
    public const int InvalidConnectionState = 3;
    public const int ProtocolError = 4;
    public const int CompressionError = 5;
    public const int TypeMismatch = 6;
    public const int QueryParameterError = 7;
    public const int InvalidValue = 8;
}
