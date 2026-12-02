namespace Nealytics.Engine.Infrastructure.Configuration;

using System.Collections.Generic;

public sealed class OutboundSinkOptions
{
    public string Name { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string Provider { get; set; } = "";
    public string Format { get; set; } = "ndjson";
    public string Compression { get; set; } = "none";
    public string Endpoint { get; set; } = "";
    public string Bucket { get; set; } = "";
    public string Container { get; set; } = "";
    public string Region { get; set; } = "us-east-1";
    public string Prefix { get; set; } = "";
    public string AccessKey { get; set; } = "";
    public string SecretKey { get; set; } = "";
    public string SessionToken { get; set; } = "";
    public string AccountName { get; set; } = "";
    public string AccountKey { get; set; } = "";
    public string BootstrapServers { get; set; } = "";
    public string Topic { get; set; } = "";
    public string SecurityProtocol { get; set; } = "plaintext";
    public string SaslMechanism { get; set; } = "";
    public string SaslUsername { get; set; } = "";
    public string SaslPassword { get; set; } = "";
    public string SslCaPem { get; set; } = "";
    public string SigningSecret { get; set; } = "";
    public Dictionary<string, string> Headers { get; set; } = [];
    public string DirectoryPath { get; set; } = "";
    public bool PathStyle { get; set; } = true;
    public bool AllowInsecureHttp { get; set; }
    public int RequestTimeoutSeconds { get; set; } = 30;
}
