using System.Text.Json;
using System.Text.RegularExpressions;

namespace SoftwareCrawler;

/// <summary>
/// A file named by a GitHub release URL:
/// <c>https://github.com/{owner}/{repo}/releases/latest/download/{file}</c> or
/// <c>https://github.com/{owner}/{repo}/releases/download/{tag}/{file}</c>.
/// </summary>
/// <param name="Owner">Repository owner.</param>
/// <param name="Repo">Repository name.</param>
/// <param name="Tag">Release tag, or null when the URL asks for <c>latest</c>.</param>
/// <param name="FileName">Asset file name.</param>
internal readonly record struct GitHubReleaseAsset(
    string Owner,
    string Repo,
    string? Tag,
    string FileName
)
{
    /// <summary>
    /// <c>*</c> or <c>?</c> in the file name. The release gateway cannot resolve
    /// a pattern, so the caller asks the API which asset matches.
    /// </summary>
    internal bool IsPattern => FileName is not null && IsWildcard(FileName);

    internal static bool IsWildcard(string fileName) =>
        fileName.Contains('*') || fileName.Contains('?');

    /// <summary>
    /// Reads a release-asset URL. Other GitHub pages, and every other host, are
    /// left alone: this is only the shape whose download gateway answers 504
    /// once a release carries enough assets.
    /// </summary>
    internal static bool TryParse(string? url, out GitHubReleaseAsset asset)
    {
        asset = default;
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;
        return TryParse(uri, out asset);
    }

    internal static bool TryParse(Uri uri, out GitHubReleaseAsset asset)
    {
        asset = default;
        if (!uri.IsAbsoluteUri || !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
            return false;

        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 6 || !parts[2].Equals("releases", StringComparison.OrdinalIgnoreCase))
            return false;

        string? tag;
        if (
            parts[3].Equals("latest", StringComparison.OrdinalIgnoreCase)
            && parts[4].Equals("download", StringComparison.OrdinalIgnoreCase)
        )
        {
            tag = null;
        }
        else if (parts[3].Equals("download", StringComparison.OrdinalIgnoreCase))
        {
            tag = Uri.UnescapeDataString(parts[4]);
            if (tag.Length == 0)
                return false;
        }
        else
        {
            return false;
        }

        var fileName = Uri.UnescapeDataString(parts[5]);
        if (fileName.Length == 0)
            return false;

        asset = new GitHubReleaseAsset(
            Uri.UnescapeDataString(parts[0]),
            Uri.UnescapeDataString(parts[1]),
            tag,
            fileName
        );
        return true;
    }

    /// <summary>The release JSON that lists this asset. <c>Tag</c> null means latest.</summary>
    internal static string ReleaseApiUrl(GitHubReleaseAsset asset)
    {
        var owner = Uri.EscapeDataString(asset.Owner);
        var repo = Uri.EscapeDataString(asset.Repo);
        if (asset.Tag is null)
            return $"https://api.github.com/repos/{owner}/{repo}/releases/latest";

        return $"https://api.github.com/repos/{owner}/{repo}/releases/tags/{Uri.EscapeDataString(asset.Tag)}";
    }

    internal readonly record struct ResolvedAsset(
        string ApiUrl,
        string Name,
        long Size,
        DateTime? UpdatedAt
    );

    /// <summary>
    /// The API URL of the named asset (<c>assets[].url</c>), which redirects to
    /// the file. <c>browser_download_url</c> is the gateway link that just failed,
    /// so it is not used. A wildcard file name must match exactly one asset.
    /// </summary>
    internal static string? FindAssetApiUrl(string json, string fileName) =>
        FindAsset(json, fileName)?.ApiUrl;

    /// <summary>
    /// Resolves the matching asset's API URL along with its file name, size, and
    /// update timestamp from the release JSON so callers can check whether the
    /// local file is already current before opening a download stream.
    /// </summary>
    internal static ResolvedAsset? FindAsset(string json, string fileName)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("assets", out var assets))
                return null;

            var wildcard = IsWildcard(fileName);
            ResolvedAsset? found = null;
            foreach (var asset in assets.EnumerateArray())
            {
                if (!asset.TryGetProperty("name", out var nameElement))
                    continue;

                var name = nameElement.GetString();
                if (string.IsNullOrEmpty(name) || !NameMatches(fileName, name))
                    continue;

                if (!asset.TryGetProperty("url", out var url))
                    return null;

                var apiUrl = url.GetString();
                if (string.IsNullOrWhiteSpace(apiUrl))
                    return null;

                long size = 0;
                if (
                    asset.TryGetProperty("size", out var sizeElement)
                    && sizeElement.ValueKind == JsonValueKind.Number
                )
                    sizeElement.TryGetInt64(out size);

                DateTime? updatedAt = null;
                if (
                    asset.TryGetProperty("updated_at", out var updatedElement)
                    && updatedElement.ValueKind == JsonValueKind.String
                    && DateTimeOffset.TryParse(updatedElement.GetString(), out var dto)
                )
                    updatedAt = dto.LocalDateTime;

                var resolved = new ResolvedAsset(apiUrl, name, size, updatedAt);

                // An exact name returns on the first hit, as it always has. A pattern
                // must name one asset: zero or several is not a file we can fetch.
                if (!wildcard)
                    return resolved;

                if (found != null)
                    return null;

                found = resolved;
            }

            return found;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Exact ordinal match, or a shell-style pattern where <c>*</c> and <c>?</c>
    /// are the only wildcards. Every other character, including <c>.</c>, is literal.
    /// </summary>
    internal static bool NameMatches(string pattern, string name)
    {
        if (!IsWildcard(pattern))
            return string.Equals(pattern, name, StringComparison.Ordinal);

        var regex = "^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$";
        return Regex.IsMatch(name, regex, RegexOptions.CultureInvariant);
    }
}
