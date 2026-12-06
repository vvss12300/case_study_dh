using RetailMedia.Ingestion.Application.Contracts;
using RetailMedia.Ingestion.Application.Validation;
using RetailMedia.Ingestion.Domain.Events;
using RetailMedia.Ingestion.UnitTests.TestDoubles;

namespace RetailMedia.Ingestion.UnitTests.Application;

public class EventValidatorTests
{
    private readonly EventValidator _validator = new(new FakeClock(TestData.Now), TestData.Options());

    [Fact]
    public void A_complete_click_is_valid()
    {
        var result = _validator.Validate(TestData.Click(), signedRequest: false);
        Assert.True(result.IsValid);
        Assert.Equal(EventType.AdClick, result.Type);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void Event_id_must_be_a_real_uuid(string? id)
    {
        var e = Copy(TestData.Click(), eventId: id);
        Assert.Equal(RejectionReason.InvalidSchema, _validator.Validate(e, false).Reason);
    }

    [Fact]
    public void Unknown_types_are_rejected() =>
        Assert.Equal(RejectionReason.UnknownEventType, _validator.Validate(Copy(TestData.Click(), type: "AD_CLICK"), false).Reason);

    [Fact]
    public void Ad_events_need_a_campaign()
    {
        var result = _validator.Validate(Copy(TestData.Click(), campaignId: ""), false);
        Assert.Equal(RejectionReason.MissingRequiredField, result.Reason);
        Assert.Equal("campaignId", result.Detail);
    }

    [Theory]
    [InlineData(6 * 60)]      // 6 minutes in the future: beyond 5 min clock skew
    [InlineData(-73 * 3600)]  // 73 hours old: beyond the 72 h late-data limit
    public void Timestamps_outside_the_window_are_rejected(int offsetSeconds)
    {
        var e = Copy(TestData.Click(), occurredAt: TestData.Now.AddSeconds(offsetSeconds));
        Assert.Equal(RejectionReason.TimestampOutOfRange, _validator.Validate(e, false).Reason);
    }

    [Fact]
    public void Events_71_hours_late_are_still_accepted_for_the_nightly_final_numbers()
    {
        var e = Copy(TestData.Click(), occurredAt: TestData.Now.AddHours(-71));
        Assert.True(_validator.Validate(e, false).IsValid);
    }

    [Fact]
    public void Events_without_consent_are_dropped()
    {
        var e = Copy(TestData.Click(), consent: false);
        Assert.Equal(RejectionReason.ConsentMissing, _validator.Validate(e, false).Reason);
    }

    [Fact]
    public void Orders_require_a_signed_server_source()
    {
        var order = new IncomingEvent
        {
            EventId = Guid.NewGuid().ToString(), Type = "order", OccurredAt = TestData.Now, OrderId = "o-1", Consent = true,
        };

        Assert.Equal(RejectionReason.UnsignedSourceNotAllowed, _validator.Validate(order, signedRequest: false).Reason);
        Assert.True(_validator.Validate(order, signedRequest: true).IsValid);
    }

    private static IncomingEvent Copy(
        IncomingEvent e, string? eventId = "keep", string? type = null, string? campaignId = null,
        DateTimeOffset? occurredAt = null, bool? consent = null) => new()
    {
        EventId = eventId == "keep" ? e.EventId : eventId,
        Type = type ?? e.Type,
        OccurredAt = occurredAt ?? e.OccurredAt,
        UserId = e.UserId,
        CampaignId = campaignId ?? e.CampaignId,
        ClickId = e.ClickId,
        Consent = consent ?? e.Consent,
    };
}
