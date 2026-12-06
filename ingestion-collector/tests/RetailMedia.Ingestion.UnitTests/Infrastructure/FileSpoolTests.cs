using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RetailMedia.Ingestion.Application.Ingestion;
using RetailMedia.Ingestion.Infrastructure.Spool;
using RetailMedia.Ingestion.UnitTests.TestDoubles;

namespace RetailMedia.Ingestion.UnitTests.Infrastructure;

public sealed class FileSpoolTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "spool-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Spooled_events_are_replayed_to_kafka_once_it_recovers()
    {
        var options = Options.Create(new SpoolOptions { Directory = _dir });
        var spool = new FileEventSpool(options);
        var publisher = new FakePublisher { Fail = true };

        // Kafka down: the handler spools to disk.
        var handler = new IngestEventBatchHandler(
            new RetailMedia.Ingestion.Application.Validation.EventValidator(new FakeClock(TestData.Now), TestData.Options()),
            publisher, spool, new FakeClock(TestData.Now), TestData.Telemetry(), NullLogger<IngestEventBatchHandler>.Instance);
        await handler.HandleAsync(new IngestEventBatchCommand(TestData.Acme(), false, [TestData.Click(), TestData.Click()], null, null), default);
        Assert.Equal(1, spool.PendingBatches);

        var replay = new SpoolReplayService(spool, publisher, options, NullLogger<SpoolReplayService>.Instance);

        // Still down: replay keeps the file.
        Assert.Equal(0, await replay.DrainOnceAsync(default));
        Assert.Equal(1, spool.PendingBatches);

        // Kafka back: replay publishes and deletes the file.
        publisher.Fail = false;
        Assert.Equal(1, await replay.DrainOnceAsync(default));
        Assert.Equal(0, spool.PendingBatches);
        Assert.Equal(2, publisher.Published.Count);
        Assert.All(publisher.Published, e => Assert.Equal("acme", e.TenantId.Value));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }
}
