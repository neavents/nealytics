namespace Nealytics.Engine.Infrastructure.Configuration;

public sealed class GcsSourceOptions
{
    public string Name { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string Endpoint { get; set; } = "https://storage.googleapis.com";
    public string Bucket { get; set; } = "";
    public string Prefix { get; set; } = "";
    public string AccessKey { get; set; } = "";
    public string SecretKey { get; set; } = "";
    public string IdentityKey { get; set; } = "";
    public bool AllowInsecureHttp { get; set; }
    public long MaxObjectBytes { get; set; } = 1_099_511_627_776;
    public int RequestTimeoutSeconds { get; set; } = 30;
    public string Format { get; set; } = "ndjson";
    public string Compression { get; set; } = "none";
    public int AutoSyncIntervalSeconds { get; set; }
    public int AutoSyncMaxObjectsPerPoll { get; set; } = 100;
}
