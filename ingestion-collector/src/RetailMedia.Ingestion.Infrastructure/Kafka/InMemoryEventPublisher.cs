using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using RetailMedia.Ingestion.Application.Abstractions;
using RetailMedia.Ingestion.Domain.Events;
using RetailMedia.Ingestion.Infrastructure.Serialization;

namespace RetailMedia.Ingestion.Infrastructure.Kafka;

/// <summary>
/// In-process <see cref="IEventPublisher"/> for local development, demos and integration tests.
/// </summary>
/// <remarks>
/// Keeps the most recent envelopes in a bounded queue so they can be inspected through the
/// development-only <c>GET /debug/published</c> endpoint. With <c>Kafka:SimulateUnavailable=true</c>
/// every publish fails, which demonstrates the spool + 503 path without stopping a real broker.
/// </remarks>
public sealed class InMemoryEventPublisher(IOptionsMonitor<KafkaOptions> options) : IEventPublisher
{
    private const int Capacity = 1_000;
    private readonly ConcurrentQueue<EventEnvelope> _published = new();
    private readonly ConcurrentQueue<RejectedEnvelope> _rejected = new();

    /// <summary>Most recent accepted events (newest last).</summary>
    public IReadOnlyCollection<EventEnvelope> Published => _published.ToArray();

    /// <summary>Most recent rejections (the would-be DLQ).</summary>
    public IReadOnlyCollection<RejectedEnvelope> Rejected => _rejected.ToArray();

    /// <summary>Lets tests flip the simulated outage on and off at runtime.</summary>
    public bool? SimulateUnavailableOverride { get; set; }

    /// <inheritdoc />
    public Task PublishAsync(IReadOnlyList<CollectedEvent> events, CancellationToken cancellationToken)
    {
        if (SimulateUnavailableOverride ?? options.CurrentValue.SimulateUnavailable)
        {
            throw new EventPublishException("Simulated broker outage (Kafka:SimulateUnavailable=true).");
        }

        foreach (var e in events)
        {
            Enqueue(_published, EventEnvelope.From(e));
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task PublishRejectedAsync(IReadOnlyList<RejectedEvent> rejected, CancellationToken cancellationToken)
    {
        foreach (var r in rejected)
        {
            Enqueue(_rejected, RejectedEnvelope.From(r));
        }

        return Task.CompletedTask;
    }

    private static void Enqueue<T>(ConcurrentQueue<T> queue, T item)
    {
        queue.Enqueue(item);
        while (queue.Count > Capacity && queue.TryDequeue(out _))
        {
        }
    }
}
