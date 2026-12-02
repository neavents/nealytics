namespace Nealytics.Engine.Infrastructure.Configuration;

public sealed class KafkaConnectorOptions
{
    public bool Enabled { get; set; }
    public SourceMappingOptions? SourceMapping { get; set; }
    public string BootstrapServers { get; set; } = string.Empty;
    public string Topic { get; set; } = string.Empty;
    public string GroupId { get; set; } = string.Empty;
    public string ProjectKey { get; set; } = string.Empty;
    public string InitialOffset { get; set; } = "error";
    public string SecurityProtocol { get; set; } = "ssl";
    public string SaslMechanism { get; set; } = "plain";
    public string SaslUsername { get; set; } = string.Empty;
    public string SaslPassword { get; set; } = string.Empty;
    public string? SslCaLocation { get; set; }
    public int MaxMessageBytes { get; set; } = 65_536;
    public int QueueBufferKiB { get; set; } = 1_024;
    public int MaxPollIntervalMs { get; set; } = 300_000;
    public int? PoisonSkipPartition { get; set; }
    public long? PoisonSkipOffset { get; set; }
    public string PoisonPolicy { get; set; } = "stop";
}

public sealed class NamedKafkaSourceOptions
{
    public string Name { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public SourceMappingOptions? SourceMapping { get; set; }
    public string BootstrapServers { get; set; } = string.Empty;
    public string Topic { get; set; } = string.Empty;
    public string GroupId { get; set; } = string.Empty;
    public string ProjectKey { get; set; } = string.Empty;
    public string InitialOffset { get; set; } = "error";
    public string SecurityProtocol { get; set; } = "ssl";
    public string SaslMechanism { get; set; } = "plain";
    public string SaslUsername { get; set; } = string.Empty;
    public string SaslPassword { get; set; } = string.Empty;
    public string? SslCaLocation { get; set; }
    public int MaxMessageBytes { get; set; } = 65_536;
    public int QueueBufferKiB { get; set; } = 1_024;
    public int MaxPollIntervalMs { get; set; } = 300_000;
    public int? PoisonSkipPartition { get; set; }
    public long? PoisonSkipOffset { get; set; }
    public string PoisonPolicy { get; set; } = "stop";

    internal KafkaConnectorOptions ToConnectorOptions() => new()
    {
        Enabled = Enabled,
        SourceMapping = SourceMapping,
        BootstrapServers = BootstrapServers,
        Topic = Topic,
        GroupId = GroupId,
        ProjectKey = ProjectKey,
        InitialOffset = InitialOffset,
        SecurityProtocol = SecurityProtocol,
        SaslMechanism = SaslMechanism,
        SaslUsername = SaslUsername,
        SaslPassword = SaslPassword,
        SslCaLocation = SslCaLocation,
        MaxMessageBytes = MaxMessageBytes,
        QueueBufferKiB = QueueBufferKiB,
        MaxPollIntervalMs = MaxPollIntervalMs,
        PoisonSkipPartition = PoisonSkipPartition,
        PoisonSkipOffset = PoisonSkipOffset,
        PoisonPolicy = PoisonPolicy,
    };
}
