using RetailMedia.Insights.Domain.Sketches;

namespace RetailMedia.Insights.UnitTests.Domain;

public class HyperLogLogTests
{
    private static HyperLogLog Of(IEnumerable<int> customers)
    {
        var hll = new HyperLogLog();
        foreach (var c in customers)
        {
            hll.Add(Hash64.Of($"customer-{c}"));
        }

        return hll;
    }

    [Fact]
    public void Empty_sketch_estimates_zero() => Assert.Equal(0, new HyperLogLog().Estimate());

    [Fact]
    public void Small_counts_are_exact_in_practice() => Assert.Equal(3, Of([1, 2, 3, 3, 2, 1]).Estimate());

    [Theory]
    [InlineData(1_000)]
    [InlineData(50_000)]   // the range where plain HLL is most biased; Ertl's estimator handles it
    [InlineData(500_000)]
    public void Large_counts_are_within_about_one_percent(int n)
    {
        var estimate = Of(Enumerable.Range(0, n)).Estimate();
        var error = Math.Abs(estimate - n) / (double)n;
        Assert.True(error < 0.025, $"estimate {estimate} for {n} (error {error:P2}) exceeds 3 standard errors");
    }

    [Fact]
    public void Merging_counts_shared_customers_once()
    {
        // The example from the design: hour 1 = {A, B}, hour 2 = {B, C}. Sum = 4, right answer = 3.
        var hour1 = Of([1, 2]);
        var hour2 = Of([2, 3]);
        hour1.Merge(hour2);
        Assert.Equal(3, hour1.Estimate());
    }

    [Fact]
    public void Merging_is_idempotent_so_replays_never_inflate_counts()
    {
        var a = Of(Enumerable.Range(0, 10_000));
        var before = a.Estimate();
        a.Merge(Of(Enumerable.Range(0, 10_000)));
        Assert.Equal(before, a.Estimate());
    }

    [Fact]
    public void Serialisation_round_trips()
    {
        var a = Of(Enumerable.Range(0, 1234));
        var b = HyperLogLog.FromBytes(a.ToBytes());
        Assert.Equal(a.Estimate(), b.Estimate());
        Assert.Throws<FormatException>(() => HyperLogLog.FromBytes([9, 14]));
    }

    [Fact]
    public void Sketches_with_different_precision_cannot_merge() =>
        Assert.Throws<ArgumentException>(() => new HyperLogLog(12).Merge(new HyperLogLog(14)));
}

public class CustomerBitmapTests
{
    [Fact]
    public void Union_is_exact()
    {
        var day1 = CustomerBitmap.From([1, 2, 3, 3]);
        var day2 = CustomerBitmap.From([3, 4]);
        Assert.Equal(3, day1.Count);
        Assert.Equal(4, CustomerBitmap.Union([day1, day2]).Count);
    }

    [Fact]
    public void Serialisation_round_trips()
    {
        var set = CustomerBitmap.From([10, 5, ulong.MaxValue]);
        var copy = CustomerBitmap.FromBytes(set.ToBytes());
        Assert.Equal(3, copy.Count);
        Assert.True(copy.Contains(ulong.MaxValue));
    }
}
