namespace Nealytics.Engine.Features.OutboundSinks;

using System;
using System.Collections.Concurrent;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;

internal interface IKafkaExportProducer : IDisposable
{
    Task ProduceAsync(string topic, string key, byte[] value, Headers headers, CancellationToken cancellationToken);
    void Flush(TimeSpan timeout);
}

internal sealed class ConfluentKafkaExportProducer(ProducerConfig config) : IKafkaExportProducer
{
    private readonly IProducer<string, byte[]> _producer = new ProducerBuilder<string, byte[]>(config).Build();

    public Task ProduceAsync(
        string topic, string key, byte[] value, Headers headers, CancellationToken cancellationToken) =>
        _producer.ProduceAsync(
            topic,
            new Message<string, byte[]> { Key = key, Value = value, Headers = headers },
            cancellationToken);

    public void Flush(TimeSpan timeout) => _producer.Flush(timeout);

    public void Dispose() => _producer.Dispose();
}

internal sealed class KafkaOutboundTransport(Func<OutboundSink, IKafkaExportProducer>? producerFactory = null)
    : IOutboundSinkTransport, IDisposable
{
    private readonly Func<OutboundSink, IKafkaExportProducer> _createProducer = producerFactory ?? CreateDefaultProducer;
    private readonly ConcurrentDictionary<string, IKafkaExportProducer> _producers = new(StringComparer.Ordinal);

    public async Task<OutboundTransportOutcome> PublishAsync(
        OutboundSink sink,
        Guid exportId,
        string tenantId,
        OutboundExportArtifact artifact,
        Action onBeforeCommit,
        CancellationToken cancellationToken)
    {
        IKafkaExportProducer producer = _producers.GetOrAdd(sink.Name + ":" + sink.ContractHash, _ => _createProducer(sink));
        string key = sink.ProjectId + ":" + tenantId + ":" + exportId.ToString("N");
        try
        {
            Headers dataHeaders = BuildHeaders(exportId, sink.ProjectId, tenantId, "data", artifact.PartSha256);
            await producer.ProduceAsync(sink.Topic, key, artifact.PartData, dataHeaders, cancellationToken);

            onBeforeCommit();

            Headers commitHeaders = BuildHeaders(exportId, sink.ProjectId, tenantId, "success", artifact.PartSha256);
            await producer.ProduceAsync(sink.Topic, key, artifact.SuccessManifestBytes, commitHeaders, cancellationToken);
            producer.Flush(sink.Timeout);
            return OutboundTransportOutcome.Complete();
        }
        catch (ProduceException<string, byte[]>)
        {
            return OutboundTransportOutcome.NeedsReconciliation("kafka_produce_uncertain");
        }
        catch (KafkaException)
        {
            return OutboundTransportOutcome.NeedsReconciliation("kafka_transport_error");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return OutboundTransportOutcome.NeedsReconciliation("kafka_timeout");
        }
    }

    internal static ProducerConfig BuildProducerConfig(OutboundSink sink)
    {
        SecurityProtocol protocol = sink.SecurityProtocol switch
        {
            "ssl" => SecurityProtocol.Ssl,
            "sasl_ssl" => SecurityProtocol.SaslSsl,
            _ => SecurityProtocol.Plaintext,
        };
        ProducerConfig config = new()
        {
            BootstrapServers = sink.BootstrapServers,
            SecurityProtocol = protocol,
            EnableIdempotence = true,
            Acks = Acks.All,
            MessageSendMaxRetries = 3,
            RequestTimeoutMs = (int)sink.Timeout.TotalMilliseconds,
            MessageMaxBytes = 67_108_864,
        };
        if (!string.IsNullOrEmpty(sink.SslCaPem))
        {
            config.SslCaPem = sink.SslCaPem;
        }
        if (protocol == SecurityProtocol.SaslSsl)
        {
            config.SaslMechanism = sink.SaslMechanism switch
            {
                "plain" => SaslMechanism.Plain,
                "scram-sha-256" => SaslMechanism.ScramSha256,
                "scram-sha-512" => SaslMechanism.ScramSha512,
                _ => throw new InvalidOperationException("Unsupported Kafka SASL mechanism."),
            };
            config.SaslUsername = sink.SaslUsername;
            config.SaslPassword = sink.SaslPassword;
        }
        return config;
    }

    private static IKafkaExportProducer CreateDefaultProducer(OutboundSink sink) =>
        new ConfluentKafkaExportProducer(BuildProducerConfig(sink));

    private static Headers BuildHeaders(Guid exportId, string projectId, string tenantId, string kind, string sha256)
    {
        Headers headers = new();
        headers.Add("x-nealytics-export-id", Encoding.UTF8.GetBytes(exportId.ToString("D")));
        headers.Add("x-nealytics-project-id", Encoding.UTF8.GetBytes(projectId));
        headers.Add("x-nealytics-tenant-id", Encoding.UTF8.GetBytes(tenantId));
        headers.Add("x-nealytics-kind", Encoding.UTF8.GetBytes(kind));
        headers.Add("x-nealytics-sha256", Encoding.UTF8.GetBytes(sha256));
        return headers;
    }

    public void Dispose()
    {
        foreach (IKafkaExportProducer producer in _producers.Values)
        {
            producer.Dispose();
        }
        _producers.Clear();
    }
}
