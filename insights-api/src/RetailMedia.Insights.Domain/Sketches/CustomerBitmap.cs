using System.Buffers.Binary;

namespace RetailMedia.Insights.Domain.Sketches;

/// <summary>
/// Exact set of customer keys, used for <b>final</b> (reconciled) daily numbers.
/// </summary>
/// <remarks>
/// <para>
/// The nightly reconcile job writes one exact set per campaign, metric and day. Union of the days in a
/// range gives the exact number of unique customers - this is what billing and reports use.
/// </para>
/// <para>
/// Here the set is a sorted array of 64-bit customer keys, which keeps the code dependency-free and
/// easy to review. In production the same contract is backed by <b>Roaring bitmaps</b> over
/// dictionary-encoded 32-bit customer ids (much smaller and faster to union); only this class and the
/// Spark job's writer change.
/// </para>
/// </remarks>
public sealed class CustomerBitmap
{
    private readonly ulong[] _sorted;

    private CustomerBitmap(ulong[] sortedUnique) => _sorted = sortedUnique;

    /// <summary>An empty set.</summary>
    public static CustomerBitmap Empty { get; } = new([]);

    /// <summary>Number of distinct customers (exact).</summary>
    public long Count => _sorted.Length;

    /// <summary>Builds a set from customer keys (duplicates allowed).</summary>
    public static CustomerBitmap From(IEnumerable<ulong> keys)
    {
        var array = keys.ToArray();
        Array.Sort(array);
        var unique = array.Length == 0 ? 0 : 1;
        for (var i = 1; i < array.Length; i++)
        {
            if (array[i] != array[unique - 1])
            {
                array[unique++] = array[i];
            }
        }

        return new CustomerBitmap(array[..unique]);
    }

    /// <summary>Exact union of many sets (k-way merge via sort of the concatenation).</summary>
    public static CustomerBitmap Union(IEnumerable<CustomerBitmap> sets) => From(sets.SelectMany(s => s._sorted));

    /// <summary>True if the set contains <paramref name="key"/>.</summary>
    public bool Contains(ulong key) => Array.BinarySearch(_sorted, key) >= 0;

    /// <summary>Serialises as little-endian 64-bit keys.</summary>
    public byte[] ToBytes()
    {
        var bytes = new byte[_sorted.Length * sizeof(ulong)];
        for (var i = 0; i < _sorted.Length; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(i * sizeof(ulong)), _sorted[i]);
        }

        return bytes;
    }

    /// <summary>Reads a set written by <see cref="ToBytes"/>.</summary>
    /// <exception cref="FormatException">Length is not a multiple of 8.</exception>
    public static CustomerBitmap FromBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length % sizeof(ulong) != 0)
        {
            throw new FormatException("Corrupt customer bitmap payload.");
        }

        var keys = new ulong[bytes.Length / sizeof(ulong)];
        for (var i = 0; i < keys.Length; i++)
        {
            keys[i] = BinaryPrimitives.ReadUInt64LittleEndian(bytes[(i * sizeof(ulong))..]);
        }

        return From(keys);
    }
}
