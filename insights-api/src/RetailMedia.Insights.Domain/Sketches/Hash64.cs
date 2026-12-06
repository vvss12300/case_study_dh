using System.Text;

namespace RetailMedia.Insights.Domain.Sketches;

/// <summary>
/// 64-bit hashing used to feed customer keys into <see cref="HyperLogLog"/>.
/// </summary>
/// <remarks>
/// HyperLogLog needs uniformly distributed bits. Customer ids arrive already pseudonymised by the
/// collector (salted HMAC), and are mapped to 64 bits with FNV-1a followed by the MurmurHash3 64-bit
/// finaliser, which spreads every input bit over every output bit.
/// </remarks>
public static class Hash64
{
    /// <summary>MurmurHash3 <c>fmix64</c> finaliser.</summary>
    public static ulong Mix(ulong k)
    {
        k ^= k >> 33;
        k *= 0xff51afd7ed558ccdUL;
        k ^= k >> 33;
        k *= 0xc4ceb9fe1a85ec53UL;
        k ^= k >> 33;
        return k;
    }

    /// <summary>Hashes a string key (e.g. a hashed customer id) to 64 well-mixed bits.</summary>
    public static ulong Of(string value)
    {
        const ulong offset = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        var hash = offset;
        foreach (var b in Encoding.UTF8.GetBytes(value))
        {
            hash ^= b;
            hash *= prime;
        }

        return Mix(hash);
    }
}
