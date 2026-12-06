namespace RetailMedia.Ingestion.Infrastructure.Kafka;

/// <summary>Which <c>IEventPublisher</c> adapter to use.</summary>
public enum PublisherProvider
{
    /// <summary>Kafka on Amazon MSK (production).</summary>
    Kafka,

    /// <summary>In-process buffer for local development and tests; no broker needed.</summary>
    InMemory,
}

/// <summary>Bound from the <c>Kafka</c> configuration section.</summary>
public sealed class KafkaOptions
{
    public const string SectionName = "Kafka";

    public PublisherProvider Provider { get; set; } = PublisherProvider.InMemory;

    /// <summary>MSK bootstrap brokers, e.g. <c>b-1.msk...:9098</c>.</summary>
    public string BootstrapServers { get; set; } = "localhost:9092";

    /// <summary>Topic for accepted events. The streaming "Ingest" job reads it.</summary>
    public string RawTopic { get; set; } = "events.raw";

    /// <summary>Dead-letter topic for rejection metadata.</summary>
    public string DeadLetterTopic { get; set; } = "events.dlq";

    /// <summary>
    /// How long the producer may try to deliver before the batch is treated as failed and spooled.
    /// Short, because the SDK is waiting; long enough to ride out a leader election.
    /// </summary>
    public int DeliveryTimeoutMs { get; set; } = 3_000;

    /// <summary>Small linger batches messages from concurrent requests without hurting the 50 ms ack target.</summary>
    public int LingerMs { get; set; } = 5;

    /// <summary><c>Plaintext</c> locally; <c>SaslSsl</c> on MSK.</summary>
    public string SecurityProtocol { get; set; } = "Plaintext";

    /// <summary>
    /// <c>OAuthBearer</c> on MSK with IAM auth (token from the pod's IRSA role via the AWS MSK IAM signer).
    /// Left empty locally.
    /// </summary>
    public string? SaslMechanism { get; set; }

    /// <summary>When using <see cref="PublisherProvider.InMemory"/>: make every publish fail, to demo the spool + 503 path.</summary>
    public bool SimulateUnavailable { get; set; }
}
