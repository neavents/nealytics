namespace Nealytics.ClickHouse.Protocol;

internal static class ClickHouseProtocolRevision
{
    public const ulong ClientRevision = 54_465;

    public const ulong WithClientVersionPatch = 54_401;
    public const ulong WithSettingsSerializedAsStrings = 54_429;
    public const ulong WithOpentelemetry = 54_442;
    public const ulong WithQuotaKey = 54_060;
    public const ulong WithInterserverSecret = 54_449;
    public const ulong WithDistributedDepth = 54_448;
    public const ulong WithInitialQueryStartTime = 54_449;
    public const ulong WithParallelReplicas = 54_453;
    public const ulong WithCustomSerialization = 54_454;
    public const ulong WithAddendum = 54_458;
    public const ulong WithParameters = 54_459;
    public const ulong WithServerQueryTimeInProgress = 54_460;
    public const ulong WithServerDisplayName = 54_372;
    public const ulong WithServerTimezone = 54_058;
    public const ulong WithPasswordComplexityRules = 54_461;
    public const ulong WithNonce = 54_462;
    public const ulong WithTotalBytesInProgress = 54_463;
    public const ulong WithSparseSerialization = 54_465;
}

internal static class ClickHouseClientPacket
{
    public const ulong Hello = 0;
    public const ulong Query = 1;
    public const ulong Data = 2;
    public const ulong Cancel = 3;
    public const ulong Ping = 4;
}

internal static class ClickHouseServerPacket
{
    public const ulong Hello = 0;
    public const ulong Data = 1;
    public const ulong Exception = 2;
    public const ulong Progress = 3;
    public const ulong Pong = 4;
    public const ulong EndOfStream = 5;
    public const ulong ProfileInfo = 6;
    public const ulong Totals = 7;
    public const ulong Extremes = 8;
    public const ulong TablesStatusResponse = 9;
    public const ulong Log = 10;
    public const ulong TableColumns = 11;
    public const ulong PartUuids = 12;
    public const ulong ReadTaskRequest = 13;
    public const ulong ProfileEvents = 14;
}
