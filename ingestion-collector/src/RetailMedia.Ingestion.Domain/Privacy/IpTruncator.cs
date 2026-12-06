using System.Net;
using System.Net.Sockets;

namespace RetailMedia.Ingestion.Domain.Privacy;

/// <summary>
/// Removes the host part of an IP address so it can no longer identify a household.
/// </summary>
/// <remarks>
/// IPv4 keeps the first 3 octets (/24), IPv6 keeps the first 48 bits (/48). That is still
/// enough for coarse geo lookup and bot detection downstream.
/// </remarks>
public static class IpTruncator
{
    /// <summary>Returns the truncated address, or <c>null</c> if the input is missing or not an IP address.</summary>
    public static string? Truncate(string? ip)
    {
        if (string.IsNullOrWhiteSpace(ip) || !IPAddress.TryParse(ip, out var address))
        {
            return null;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        var bytes = address.GetAddressBytes();
        var keep = address.AddressFamily == AddressFamily.InterNetwork ? 3 : 6;
        for (var i = keep; i < bytes.Length; i++)
        {
            bytes[i] = 0;
        }

        return new IPAddress(bytes).ToString();
    }
}
