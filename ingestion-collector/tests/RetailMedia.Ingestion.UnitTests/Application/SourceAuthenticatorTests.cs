using System.Globalization;
using System.Text;
using RetailMedia.Ingestion.Application.Authentication;
using RetailMedia.Ingestion.UnitTests.TestDoubles;

namespace RetailMedia.Ingestion.UnitTests.Application;

public class SourceAuthenticatorTests
{
    private static readonly byte[] Body = Encoding.UTF8.GetBytes("""{"events":[]}""");
    private readonly FakeClock _clock = new(TestData.Now);
    private readonly SourceAuthenticator _auth;

    public SourceAuthenticatorTests()
    {
        var directory = new FakeTenantDirectory(("wk_acme", TestData.Acme()), ("wk_suspended", TestData.Acme(active: false)));
        _auth = new SourceAuthenticator(directory, _clock, TestData.Options());
    }

    [Fact]
    public async Task Browser_request_from_an_allowed_origin_succeeds()
    {
        var result = await _auth.AuthenticateAsync(new("wk_acme", "https://shop.acme.example", null, null, Body), default);
        Assert.True(result.Succeeded);
        Assert.False(result.Signed);
        Assert.Equal("acme", result.Tenant!.TenantId.Value);
    }

    [Theory]
    [InlineData(null, "https://shop.acme.example")]   // no key
    [InlineData("wk_unknown", "https://shop.acme.example")]
    [InlineData("wk_suspended", "https://shop.acme.example")]
    [InlineData("wk_acme", "https://evil.example")]   // origin not on the allow list
    [InlineData("wk_acme", null)]                     // no origin and no signature
    public async Task Bad_credentials_fail(string? key, string? origin)
    {
        var result = await _auth.AuthenticateAsync(new(key, origin, null, null, Body), default);
        Assert.False(result.Succeeded);
    }

    [Fact]
    public async Task Correctly_signed_server_request_succeeds()
    {
        var ts = TestData.Now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var sig = Sign(ts, Body);

        var result = await _auth.AuthenticateAsync(new("wk_acme", null, sig, ts, Body), default);

        Assert.True(result.Succeeded);
        Assert.True(result.Signed);
    }

    [Fact]
    public async Task Tampered_body_fails_signature_check()
    {
        var ts = TestData.Now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var sig = Sign(ts, Body);
        var tampered = Encoding.UTF8.GetBytes("""{"events":[{}]}""");

        var result = await _auth.AuthenticateAsync(new("wk_acme", null, sig, ts, tampered), default);

        Assert.False(result.Succeeded);
    }

    [Fact]
    public async Task Old_signatures_are_rejected_to_prevent_replay()
    {
        var ts = TestData.Now.AddMinutes(-6).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var result = await _auth.AuthenticateAsync(new("wk_acme", null, Sign(ts, Body), ts, Body), default);
        Assert.False(result.Succeeded);
    }

    private static string Sign(string ts, byte[] body) =>
        "sha256=" + Convert.ToHexStringLower(SourceAuthenticator.ComputeSignature(TestData.Acme().SigningSecret, ts, body));
}
