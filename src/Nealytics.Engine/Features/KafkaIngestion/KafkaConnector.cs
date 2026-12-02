namespace Nealytics.Engine.Features.KafkaIngestion;

using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Microsoft.Extensions.Hosting;
using Nealytics.Engine.Features.IngestTelemetry;
using Nealytics.Engine.Features.Quarantine;
using Nealytics.Engine.Infrastructure.Serialization;

internal sealed class KafkaConnector : BackgroundService
{
    private readonly KafkaConnectorSettings _settings;
    private readonly KafkaRecordParser _parser;
    private readonly DurableIngestDispatcher _dispatcher;
    private readonly Func<IConsumer<Ignore, byte[]>> _createConsumer;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly KafkaSourceHealth _health;
    private readonly KafkaPoisonFence _poisonFence;
    private readonly QuarantineStore? _quarantine;

    public KafkaConnector(KafkaConnectorSettings settings, KafkaRecordParser parser,
        DurableIngestDispatcher dispatcher, Func<IConsumer<Ignore, byte[]>> createConsumer,
        IHostApplicationLifetime lifetime, KafkaSourceHealth health,
        KafkaPoisonFence? poisonFence = null, QuarantineStore? quarantine = null)
    {
        _settings = settings;
        _parser = parser;
        _dispatcher = dispatcher;
        _createConsumer = createConsumer;
        _lifetime = lifetime;
        _health = health;
        _poisonFence = poisonFence ?? KafkaPoisonFence.Disabled;
        _quarantine = quarantine;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using CancellationTokenSource shutdown = CancellationTokenSource.CreateLinkedTokenSource(
            stoppingToken, _lifetime.ApplicationStopping);
        CancellationToken cancellationToken = shutdown.Token;
        string stage = "create";
        int partition = -1;
        long offset = -1;
        try
        {
            using IConsumer<Ignore, byte[]> consumer = _createConsumer();
            try
            {
                stage = "subscribe";
                consumer.Subscribe(_settings.Topic);
                _health.Subscribed();
                TopicPartitionOffset[] committedOffset = new TopicPartitionOffset[1];
                while (!cancellationToken.IsCancellationRequested)
                {
                    stage = "consume";
                    ConsumeResult<Ignore, byte[]> record = consumer.Consume(cancellationToken);
                    partition = record.Partition.Value;
                    offset = record.Offset.Value;
                    stage = "validate";
                    GlobalTelemetryPayload? payload = TryParseRecord(record.Message.Value, partition, offset);
                    if (payload is not null)
                    {
                        stage = "persist-and-dispatch";
                        await _dispatcher.AppendAsync(payload, cancellationToken);
                    }
                    stage = "commit";
                    committedOffset[0] = new TopicPartitionOffset(record.TopicPartition, record.Offset + 1);
                    consumer.Commit(committedOffset);
                    _health.Confirmed();
                }
                stage = "close";
            }
            finally
            {
                consumer.Close();
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested || _lifetime.ApplicationStopping.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            _health.Failed();
            throw new InvalidOperationException($"Kafka connector stopped during {stage} on topic {_settings.Topic}, partition {partition}, offset {offset}. No unacknowledged record was skipped; replay may duplicate durable events.");
        }
        finally
        {
            _health.Stopped();
        }
    }

    private GlobalTelemetryPayload? TryParseRecord(byte[]? value, int partition, long offset)
    {
        DateTime now = DateTime.UtcNow;
        try
        {
            return _parser.Parse(value, now);
        }
        catch (InvalidDataException) when (_poisonFence.TryConsume(partition, offset))
        {
            return null;
        }
        catch (InvalidDataException exception) when (_settings.PoisonPolicy == "quarantine" && _quarantine is not null)
        {
            QuarantineRecordOutcome outcome = _quarantine.TryRecord(
                _settings.Policy.PinnedProject!,
                "kafka",
                _settings.Topic + ":" + partition.ToString(CultureInfo.InvariantCulture),
                offset,
                exception.Message,
                value ?? [],
                null,
                now,
                out _);
            if (outcome != QuarantineRecordOutcome.Stored)
            {
                throw;
            }
            return null;
        }
    }
}
