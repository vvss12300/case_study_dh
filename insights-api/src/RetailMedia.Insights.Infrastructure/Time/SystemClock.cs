using RetailMedia.Insights.Application.Abstractions;

namespace RetailMedia.Insights.Infrastructure.Time;

/// <summary>Production clock backed by <see cref="TimeProvider"/>.</summary>
public sealed class SystemClock(TimeProvider timeProvider) : IClock
{
    public DateTimeOffset UtcNow => timeProvider.GetUtcNow();
}
