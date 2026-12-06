using System.Text;
using RetailMedia.Ingestion.Domain.Partitioning;
using RetailMedia.Ingestion.Domain.Privacy;
using RetailMedia.Ingestion.Domain.Tenancy;

namespace RetailMedia.Ingestion.UnitTests.Domain;

public class PrivacyTests
{
    private static readonly byte[] SaltA = Encoding.UTF8.GetBytes("tenant-a");
    private static readonly byte[] SaltB = Encoding.UTF8.GetBytes("tenant-b");

    [Fact]
    public void Same_user_hashes_identically_within_a_tenant()
    {
        Assert.Equal(IdentityHasher.Hash(SaltA, "user-1"), IdentityHasher.Hash(SaltA, "user-1"));
    }

    [Fact]
    public void Same_user_hashes_differently_across_tenants_so_ids_cannot_be_joined()
    {
        Assert.NotEqual(IdentityHasher.Hash(SaltA, "user-1"), IdentityHasher.Hash(SaltB, "user-1"));
    }

    [Fact]
    public void Hash_is_128_bit_hex_and_never_contains_the_raw_id()
    {
        var hash = IdentityHasher.Hash(SaltA, "jane@example.com")!;
        Assert.Equal(32, hash.Length);
        Assert.DoesNotContain("jane", hash, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Empty_identifiers_hash_to_null(string? id) => Assert.Null(IdentityHasher.Hash(SaltA, id));

    [Theory]
    [InlineData("203.0.113.77", "203.0.113.0")]
    [InlineData("2001:db8:85a3:8d3:1319:8a2e:370:7348", "2001:db8:85a3::")]
    [InlineData("::ffff:198.51.100.9", "198.51.100.0")]
    [InlineData("not-an-ip", null)]
    [InlineData(null, null)]
    public void Ip_addresses_lose_their_host_part(string? input, string? expected) =>
        Assert.Equal(expected, IpTruncator.Truncate(input));

    [Theory]
    [InlineData("https://shop.example/p/1?email=a@b.com#top", "https://shop.example/p/1")]
    [InlineData("javascript:alert(1)", null)]
    [InlineData("relative/path", null)]
    public void Page_urls_lose_query_strings(string input, string? expected) =>
        Assert.Equal(expected, PageUrlSanitizer.Sanitize(input));
}

public class PartitionKeyTests
{
    private static readonly TenantId Acme = new("acme");

    [Fact]
    public void Prefers_user_then_device()
    {
        Assert.Equal("acme:u:U", PartitionKey.For(Acme, "U", "D").Value);
        Assert.Equal("acme:d:D", PartitionKey.For(Acme, null, "D").Value);
    }

    [Fact]
    public void Without_identity_uses_a_random_key_and_marks_unattributable()
    {
        var a = PartitionKey.For(Acme, null, null);
        var b = PartitionKey.For(Acme, null, null);
        Assert.False(a.Attributable);
        Assert.NotEqual(a.Value, b.Value);
        Assert.StartsWith("acme:r:", a.Value, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("UPPER")]
    [InlineData("a")]
    [InlineData("has space")]
    public void Tenant_ids_must_be_slugs(string value) => Assert.Throws<ArgumentException>(() => new TenantId(value));
}
