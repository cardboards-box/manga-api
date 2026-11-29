namespace MangaBox.Providers.Sources;

/// <summary>Reconstructs padded page numbers in Comix's opaque image paths.</summary>
internal sealed class ComixImageUrlTemplate(
	Uri _uri,
	byte[] _payload,
	int _numberStart,
	byte[] _numberKey)
{
	/// <summary>Builds a page URL while retaining the advertised host, query and image suffix.</summary>
	/// <param name="ordinal">The one-based reader page number.</param>
	/// <returns>The encoded image URL.</returns>
	public string PageUrl(int ordinal)
	{
		var payload = Payload(ordinal);
		var encoded = Convert.ToBase64String(payload).TrimEnd('=').Replace('+', '-').Replace('/', '_');
		var path = _uri.AbsolutePath[..(_uri.AbsolutePath.LastIndexOf('/') + 1)];
		return _uri.GetLeftPart(UriPartial.Authority) + path + "b" + encoded + _uri.Query;
	}

	/// <summary>Finds an encoding consistent with at least three advertised page URLs.</summary>
	/// <param name="pages">Advertised page URLs and their reader ordinals.</param>
	/// <param name="pageCount">The reader's total page count.</param>
	/// <returns>A validated template, or null when the paths do not follow this encoding.</returns>
	public static ComixImageUrlTemplate? Find(IEnumerable<(string Url, int Ordinal)> pages, int pageCount)
	{
		var samples = pages
			.Where(x => x.Ordinal > 0 && x.Ordinal <= pageCount)
			.Select(x => Parse(x.Url, x.Ordinal))
			.OfType<Sample>()
			.GroupBy(x => x.Bytes.Length)
			.OrderByDescending(x => x.Count());

		foreach (var group in samples)
		{
			var template = FromSamples(group.DistinctBy(x => x.Ordinal).OrderBy(x => x.Ordinal).ToArray(), pageCount);
			if (template is not null)
				return template;
		}

		return null;
	}

	private byte[] Payload(int ordinal)
	{
		var output = (byte[])_payload.Clone();
		var number = ordinal.ToString($"D{_numberKey.Length}", CultureInfo.InvariantCulture);
		for (var i = 0; i < _numberKey.Length; i++)
			output[_numberStart + i] = (byte)(number[i] ^ _numberKey[i]);
		return output;
	}

	private static ComixImageUrlTemplate? FromSamples(Sample[] samples, int pageCount)
	{
		if (samples.Length < 3)
			return null;

		var first = samples[0];
		var lastDifference = Enumerable.Range(0, first.Bytes.Length)
			.Where(i => samples.Skip(1).Any(x => x.Bytes[i] != first.Bytes[i]))
			.DefaultIfEmpty(-1)
			.Max();
		var width = pageCount.ToString(CultureInfo.InvariantCulture).Length;
		var start = lastDifference - width + 1;
		if (start < 0)
			return null;

		// The leading 'b' precedes base64url data. Its decimal filename digits are
		// XOR masked by position. Derive only that span from the rendered pages;
		// copying the other bytes preserves both two- and three-digit filenames.
		var number = first.Ordinal.ToString($"D{width}", CultureInfo.InvariantCulture);
		var key = Enumerable.Range(0, width).Select(i => (byte)(first.Bytes[start + i] ^ number[i])).ToArray();
		var template = new ComixImageUrlTemplate(first.Uri, first.Bytes, start, key);
		return samples.All(x => template.Payload(x.Ordinal).SequenceEqual(x.Bytes)) ? template : null;
	}

	private static Sample? Parse(string url, int ordinal)
	{
		if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
			return null;

		var encoded = uri.AbsolutePath[(uri.AbsolutePath.LastIndexOf('/') + 1)..];
		if (!encoded.StartsWith('b') || encoded.Length < 2)
			return null;

		var base64 = encoded[1..].Replace('-', '+').Replace('_', '/');
		base64 = base64.PadRight((base64.Length + 3) / 4 * 4, '=');
		try
		{
			return new Sample(ordinal, uri, Convert.FromBase64String(base64));
		}
		catch (FormatException)
		{
			return null;
		}
	}

	private sealed record class Sample(int Ordinal, Uri Uri, byte[] Bytes);
}
