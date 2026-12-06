using System.Numerics;

namespace RetailMedia.Insights.Domain.Sketches;

/// <summary>
/// HyperLogLog sketch for approximate distinct counts ("unique customers") that can be <b>merged</b>.
/// </summary>
/// <remarks>
/// <para><b>Why sketches and not sums.</b> Hour 1 saw customers {A, B}; hour 2 saw {B, C}. Adding the
/// hourly counts gives 2 + 2 = 4, but the right answer is 3 because B is one customer. Merging the two
/// sketches gives ~3. Merging is also idempotent, so a replayed event can never inflate the count.</para>
/// <para><b>Accuracy.</b> With precision <c>p</c> the sketch has <c>m = 2^p</c> one-byte registers and a
/// standard error of about <c>1.04 / sqrt(m)</c>: 0.81% at the default p = 14 (16 KiB) - the "within 1%"
/// promised for provisional numbers.</para>
/// <para><b>Estimator.</b> Uses Otmar Ertl's improved raw estimator ("New cardinality estimation
/// algorithms for HyperLogLog sketches", 2017). It is accurate over the full range - from a handful of
/// customers to billions - without the empirical bias tables HLL++ needs, which keeps this small
/// class easy to own (the design notes there is no official DataSketches port for .NET).</para>
/// <para><b>Compatibility.</b> The roll-up Spark job must produce the same layout: 64-bit hash of the
/// customer id, top <c>p</c> bits select the register, register = leading zeros of the rest + 1.
/// <see cref="ToBytes"/> / <see cref="FromBytes"/> define the storage format (<c>bytea</c> in Lakebase).</para>
/// <para>Not thread-safe; instances are short-lived and owned by one request.</para>
/// </remarks>
public sealed class HyperLogLog
{
    /// <summary>Default precision: 2^14 registers, ~0.81% standard error.</summary>
    public const int DefaultPrecision = 14;

    private const byte FormatVersion = 1;
    private readonly byte[] _registers;

    /// <summary>Precision <c>p</c>; the sketch has <c>2^p</c> registers.</summary>
    public int Precision { get; }

    /// <summary>Creates an empty sketch.</summary>
    /// <param name="precision">4 to 18.</param>
    public HyperLogLog(int precision = DefaultPrecision)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(precision, 4);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(precision, 18);
        Precision = precision;
        _registers = new byte[1 << precision];
    }

    private HyperLogLog(int precision, byte[] registers)
    {
        Precision = precision;
        _registers = registers;
    }

    /// <summary>True when nothing has been added.</summary>
    public bool IsEmpty => Array.TrueForAll(_registers, r => r == 0);

    /// <summary>Adds an already well-mixed 64-bit hash (see <see cref="Hash64"/>).</summary>
    public void Add(ulong hash)
    {
        var index = (int)(hash >> (64 - Precision));

        // Remaining bits, with a guard bit so the rank is at most 64 - p + 1.
        var rest = (hash << Precision) | (1UL << (Precision - 1));
        var rank = (byte)(BitOperations.LeadingZeroCount(rest) + 1);

        if (rank > _registers[index])
        {
            _registers[index] = rank;
        }
    }

    /// <summary>Merges <paramref name="other"/> into this sketch (register-wise max). The result estimates the union.</summary>
    /// <exception cref="ArgumentException">Precisions differ.</exception>
    public void Merge(HyperLogLog other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (other.Precision != Precision)
        {
            throw new ArgumentException($"Cannot merge sketches with precision {other.Precision} and {Precision}.", nameof(other));
        }

        var a = _registers.AsSpan();
        var b = other._registers.AsSpan();
        for (var i = 0; i < a.Length; i++)
        {
            if (b[i] > a[i])
            {
                a[i] = b[i];
            }
        }
    }

    /// <summary>Estimated number of distinct items added.</summary>
    public long Estimate()
    {
        var m = _registers.Length;
        var q = 64 - Precision;

        // Histogram of register values: counts[k] = number of registers equal to k (k = 0..q+1).
        Span<int> counts = stackalloc int[q + 2];
        foreach (var r in _registers)
        {
            counts[r]++;
        }

        if (counts[0] == m)
        {
            return 0;
        }

        // Ertl's improved raw estimator.
        var z = m * Tau(1.0 - ((double)counts[q + 1] / m));
        for (var k = q; k >= 1; k--)
        {
            z = 0.5 * (z + counts[k]);
        }

        z += m * Sigma((double)counts[0] / m);

        const double alphaInfinity = 0.721347520444481703680; // 1 / (2 ln 2)
        return (long)Math.Round(alphaInfinity * m * m / z);
    }

    /// <summary>Serialises as <c>[version][precision][registers...]</c>.</summary>
    public byte[] ToBytes()
    {
        var bytes = new byte[2 + _registers.Length];
        bytes[0] = FormatVersion;
        bytes[1] = (byte)Precision;
        _registers.CopyTo(bytes, 2);
        return bytes;
    }

    /// <summary>Reads a sketch written by <see cref="ToBytes"/> (or by the Spark roll-up job).</summary>
    /// <exception cref="FormatException">Unknown version or wrong length.</exception>
    public static HyperLogLog FromBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 2 || bytes[0] != FormatVersion)
        {
            throw new FormatException("Unsupported HyperLogLog format.");
        }

        int precision = bytes[1];
        if (precision is < 4 or > 18 || bytes.Length != 2 + (1 << precision))
        {
            throw new FormatException("Corrupt HyperLogLog payload.");
        }

        return new HyperLogLog(precision, bytes[2..].ToArray());
    }

    /// <summary>Returns a new sketch that is the union of <paramref name="sketches"/>.</summary>
    public static HyperLogLog Union(IEnumerable<HyperLogLog> sketches, int precision = DefaultPrecision)
    {
        var result = new HyperLogLog(precision);
        foreach (var s in sketches)
        {
            result.Merge(s);
        }

        return result;
    }

    private static double Sigma(double x)
    {
        if (x == 1.0)
        {
            return double.PositiveInfinity;
        }

        double y = 1, z = x, previous;
        do
        {
            x *= x;
            previous = z;
            z += x * y;
            y += y;
        }
        while (z != previous);

        return z;
    }

    private static double Tau(double x)
    {
        if (x is 0.0 or 1.0)
        {
            return 0.0;
        }

        double y = 1, z = 1 - x, previous;
        do
        {
            x = Math.Sqrt(x);
            previous = z;
            y *= 0.5;
            z -= Math.Pow(1 - x, 2) * y;
        }
        while (z != previous);

        return z / 3;
    }
}
