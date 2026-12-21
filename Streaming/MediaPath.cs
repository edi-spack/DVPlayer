namespace DVPlayer.Streaming;

/// <summary>What the player opens: a local path, or the http(s) URL of a streamed file.</summary>
internal static class MediaPath
{
    public static bool IsUrl(string? path) =>
        path != null && (path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || path.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The file's extension, lower case. A URL's comes from what the file starts with (Matroska or MP4) once it is
    /// open, since its address may have none (or a misleading one); before that, from the address.
    /// </summary>
    public static string Extension(string? path)
    {
        if (path == null) return "";
        if (!IsUrl(path)) return Path.GetExtension(path).ToLowerInvariant();
        if (HttpCache.Find(path)?.Container is { } sniffed) return sniffed;
        return Uri.TryCreate(path, UriKind.Absolute, out var uri) ? Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() : "";
    }

    /// <summary>The name to show: the file name, or a URL's (from the server, or the last part of the address).</summary>
    public static string DisplayName(string path)
    {
        if (!IsUrl(path)) return Path.GetFileName(path);
        if (HttpCache.Find(path)?.FileName is { Length: > 0 } served) return served;
        if (!Uri.TryCreate(path, UriKind.Absolute, out var uri)) return path;
        string last = Uri.UnescapeDataString(uri.AbsolutePath.TrimEnd('/').Split('/')[^1]);
        return last.Length > 0 ? last : uri.Host;
    }

    /// <summary>A URL without its query and fragment (which may hold access tokens), for logs.</summary>
    public static string ForLog(string path) =>
        IsUrl(path) && Uri.TryCreate(path, UriKind.Absolute, out var uri) ? uri.GetLeftPart(UriPartial.Path) : path;
}
