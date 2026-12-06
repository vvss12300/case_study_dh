namespace RetailMedia.Ingestion.Domain.Privacy;

/// <summary>
/// Strips query strings and fragments from page URLs.
/// </summary>
/// <remarks>
/// Query strings regularly carry personal data (emails in sign-up links, search terms,
/// tracking ids). The platform only needs the path for page-level reporting.
/// </remarks>
public static class PageUrlSanitizer
{
    /// <summary>Returns <c>scheme://host/path</c>, or <c>null</c> if the input is not an absolute http(s) URL.</summary>
    public static string? Sanitize(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return null;
        }

        return uri.GetLeftPart(UriPartial.Path);
    }
}
