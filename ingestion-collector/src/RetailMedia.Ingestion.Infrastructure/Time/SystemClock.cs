using RetailMedia.Ingestion.Application.Abstractions;

namespace RetailMedia.Ingestion.Infrastructure.Time;

/// <summary>Production clock backed by <see cref="TimeProvider.System"/>.</summary>
public sealed class SystemClock(TimeProvider timeProvider) : IClock
{
    /// <inheritdoc />
    public DateTimeOffset UtcNow => timeProvider.GetUtcNow();
}
