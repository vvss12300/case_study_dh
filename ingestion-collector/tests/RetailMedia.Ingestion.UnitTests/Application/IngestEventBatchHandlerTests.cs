using RetailMedia.Ingestion.Application.Contracts;
using RetailMedia.Ingestion.Application.Ingestion;
using RetailMedia.Ingestion.Domain.Events;
using RetailMedia.Ingestion.UnitTests.TestDoubles;

namespace RetailMedia.Ingestion.UnitTests.Application;

public class IngestEventBatchHandlerTests
{
    private readonly FakePublisher _publisher = new();
    private readonly FakeSpool _spool = new();

    private Task<IngestEventBatchResult> Run(params IncomingEvent[] events) =>
        TestData.Handler(_publisher, _spool).HandleAsync(
            new IngestEventBatchCommand(TestData.Acme(), false, events, "203.0.113.77", "Mozilla/5.0"), default);

    [Fact]
    public async Task Valid_events_are_published_and_acknowledged()
    {
        var result = await Run(TestData.Click(), TestData.Click());

        Assert.Equal(IngestStatus.Accepted, result.Status);
        Assert.Equal(2, result.AcceptedCount);
        Assert.Equal(2, _publisher.Published.Count);
        Assert.Empty(_spool.Spooled);
    }

    [Fact]
    public async Task Published_events_contain_no_raw_personal_data()
    {
        await Run(TestData.Click(userId: "jane@example.com"));
        var e = _publisher.Published.Single();

        Assert.NotNull(e.HashedUserId);
        Assert.DoesNotContain("jane", e.HashedUserId, StringComparison.Ordinal);
        Assert.Equal("203.0.113.0", e.TruncatedIp);
        Assert.Equal("https://shop.acme.example/p/123", e.PageUrl);   // query string (with an email) removed
        Assert.StartsWith("acme:u:", e.PartitionKey.Value, StringComparison.Ordinal);
    }

    [Fact]
    public async Task One_bad_event_does_not_fail_the_batch()
    {
        var bad = new IncomingEvent { EventId = "nope", Type = "ad_click" };
        var result = await Run(TestData.Click(), bad, TestData.Click());

        Assert.Equal(IngestStatus.Accepted, result.Status);
        Assert.Equal(2, result.AcceptedCount);
        var rejected = Assert.Single(result.Rejected);
        Assert.Equal(1, rejected.Index);
        Assert.Single(_publisher.Rejected); // reported to the DLQ too
    }

    [Fact]
    public async Task Duplicate_event_ids_in_one_batch_are_rejected()
    {
        var id = Guid.NewGuid().ToString();
        var result = await Run(TestData.Click(id), TestData.Click(id));

        Assert.Equal(1, result.AcceptedCount);
        Assert.Equal(RejectionReason.DuplicateInBatch, Assert.Single(result.Rejected).Reason);
    }

    [Fact]
    public async Task When_kafka_is_down_events_are_spooled_and_the_caller_told_to_retry()
    {
        _publisher.Fail = true;

        var result = await Run(TestData.Click(), TestData.Click());

        Assert.Equal(IngestStatus.Unavailable, result.Status);
        Assert.Equal(0, result.AcceptedCount);       // nothing is acknowledged...
        Assert.Equal(2, _spool.Spooled.Count);       // ...but nothing is lost either
    }
}
