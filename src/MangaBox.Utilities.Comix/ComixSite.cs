namespace MangaBox.Utilities.Comix;

/// <summary>Defines the preferred Comix reader and recognizes links from its mirrors.</summary>
public static class ComixSite
{
	/// <summary>The reader host used for new requests and stored links.</summary>
	public const string DOMAIN = "comix.li";

	/// <summary>The HTTPS origin of the preferred reader.</summary>
	public const string ORIGIN = "https://" + DOMAIN;

	internal const string LEGACY_DOMAIN = "comix.to";
	internal const string LEGACY_ORIGIN = "https://" + LEGACY_DOMAIN;

	/// <summary>Checks whether a URL belongs to a supported Comix reader.</summary>
	/// <param name="uri">The absolute URL to check.</param>
	/// <returns>True for HTTPS links on a known reader host.</returns>
	public static bool IsReader(Uri uri) =>
		uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
		(uri.IdnHost == DOMAIN || uri.IdnHost is "comix.li" or "comix.st" or "comix.ws" or LEGACY_DOMAIN);

	/// <summary>Moves a known reader URL to the preferred origin.</summary>
	/// <param name="url">The link to normalize.</param>
	/// <returns>The preferred link, or the original value for other hosts and relative paths.</returns>
	public static string CanonicalUrl(string url) =>
		Uri.TryCreate(url, UriKind.Absolute, out var uri) && IsReader(uri)
			? ORIGIN + uri.PathAndQuery + uri.Fragment
			: url;
}
