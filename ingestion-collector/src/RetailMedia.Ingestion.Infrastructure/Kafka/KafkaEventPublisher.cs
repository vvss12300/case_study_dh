using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RetailMedia.Ingestion.Application.Abstractions;
using RetailMedia.Ingestion.Domain.Events;
using RetailMedia.Ingestion.Infrastructure.Serialization;

namespace RetailMedia.Ingestion.Infrastructure.Kafka;

/// <summary>
/// <see cref="IEventPublisher"/> adapter for Kafka on Amazon MSK.
/// </summary>
/// <remarks>
/// <para>Producer settings implement the durability contract from the design:</para>
/// <list type="bullet">
/// <item><c>acks=all</c> + <c>enable.idempotence=true</c>: an acknowledged message is on every in-sync
/// replica, and producer retries never create duplicates or reorder a partition.</item>
/// <item><c>compression=zstd</c>: smaller events on the wire and on disk (cost lever).</item>
/// <item><c>linger.ms=5</c>: requests share broker round trips without breaking the 50 ms target.</item>
/// <item><c>message.timeout.ms</c>: bounded wait; after that the batch is spooled and the caller gets 503.</item>
/// </list>
/// <para>
/// One producer instance is shared by all requests (it is thread-safe and batches internally).
/// The W3C <c>traceparent</c> header is added so one trace spans SDK -> collector -> Kafka -> Spark.
/// </para>
/// </remarks>
public sealed class KafkaEventPublisher : IEventPublisher, IDisposable
{
    private readonly IProducer<string, byte[]> _producer;
    private readonly KafkaOptions _options;
    private readonly ILogger<KafkaEventPublisher> _logger;

    public KafkaEventPublisher(IOptions<KafkaOptions> options, ILogger<KafkaEventPublisher> logger)
    {
        _options = options.Value;
        _logger = logger;

        var config = new ProducerConfig
        {
            BootstrapServers = _options.BootstrapServers,
            Acks = Acks.All,
            EnableIdempotence = true,
            CompressionType = CompressionType.Zstd,
            LingerMs = _options.LingerMs,
            MessageTimeoutMs = _options.DeliveryTimeoutMs,
            SecurityProtocol = Enum.Parse<SecurityProtocol>(_options.SecurityProtocol, ignoreCase: true),
            ClientId = $"collector-{Environment.MachineName}",
        };

        if (!string.IsNullOrEmpty(_options.SaslMechanism))
        {
            config.SaslMechanism = Enum.Parse<SaslMechanism>(_options.SaslMechanism, ignoreCase: true);
        }

        _producer = new ProducerBuilder<string, byte[]>(config)
            .SetErrorHandler((_, e) => _logger.LogWarning("Kafka client error {Code}: {Reason}", e.Code, e.Reason))
            .Build();
    }

    /// <inheritdoc />
    public async Task PublishAsync(IReadOnlyList<CollectedEvent> events, CancellationToken cancellationToken)
    {
        var deliveries = new Task<DeliveryResult<string, byte[]>>[events.Count];
        for (var i = 0; i < events.Count; i++)
        {
            var e = events[i];
            var message = new Message<string, byte[]>
            {
                Key = e.PartitionKey.Value,
                Value = JsonSerializer.SerializeToUtf8Bytes(EventEnvelope.From(e), EnvelopeJsonContext.Default.EventEnvelope),
                Headers = BuildHeaders(e),
            };

            // Not passing the request token: once produced, a message must be allowed to complete
            // even if the client disconnects, otherwise we cannot know whether it was written.
            deliveries[i] = _producer.ProduceAsync(_options.RawTopic, message, CancellationToken.None);
        }

        try
        {
            await Task.WhenAll(deliveries);
        }
        catch (Exception ex) when (ex is ProduceException<string, byte[]> or KafkaException)
        {
            // Some messages may have been written. The whole batch is still reported as failed:
            // the SDK retries it and downstream de-duplication by event_id removes the copies.
            throw new EventPublishException("Kafka did not acknowledge every event in the batch.", ex);
        }
    }

    /// <inheritdoc />
    public async Task PublishRejectedAsync(IReadOnlyList<RejectedEvent> rejected, CancellationToken cancellationToken)
    {
        var tasks = rejected.Select(r => _producer.ProduceAsync(_options.DeadLetterTopic, new Message<string, byte[]>
        {
            Key = r.TenantId.Value,
            Value = JsonSerializer.SerializeToUtf8Bytes(RejectedEnvelope.From(r), EnvelopeJsonContext.Default.RejectedEnvelope),
        }, cancellationToken));
        await Task.WhenAll(tasks);
    }

    private static Headers BuildHeaders(CollectedEvent e)
    {
        var headers = new Headers
        {
            { "tenant_id", Encoding.UTF8.GetBytes(e.TenantId.Value) },
            { "event_type", Encoding.UTF8.GetBytes(e.Type.ToWireName()) },
            { "schema_version", Encoding.UTF8.GetBytes(CollectedEvent.SchemaVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)) },
        };

        if (Activity.Current?.Id is { } traceParent)
        {
            headers.Add("traceparent", Encoding.UTF8.GetBytes(traceParent));
        }

        return headers;
    }

    /// <summary>Flushes in-flight messages on shutdown so acknowledged-but-buffered data is not dropped.</summary>
    public void Dispose()
    {
        _producer.Flush(TimeSpan.FromSeconds(10));
        _producer.Dispose();
    }
}
