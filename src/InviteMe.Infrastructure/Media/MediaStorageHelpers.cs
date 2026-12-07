using System.Security.Cryptography;

namespace InviteMe.Infrastructure.Media;

internal static class MediaStorageHelpers
{
    public static bool IsSupportedExtension(string extension) => extension is ".jpg" or ".png" or ".webp";

    public static string NewFileName(string extension) =>
        $"{Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant()}{extension}";

    public static string ContentType(string extension) => extension switch
    {
        ".jpg" => "image/jpeg",
        ".png" => "image/png",
        _ => "image/webp"
    };

    public static bool IsGeneratedFileName(string name)
    {
        var extension = Path.GetExtension(name);
        return IsSupportedExtension(extension)
            && name.Length == 48 + extension.Length
            && name[..48].All(Uri.IsHexDigit);
    }

    public static string BuildPublicUrl(string relative, string publicBaseUrl)
    {
        var baseUrl = publicBaseUrl.TrimEnd('/');
        return string.IsNullOrEmpty(baseUrl) ? relative : baseUrl + relative;
    }

    public static bool TryGetOwnedFileName(string relativePrefix, string publicBaseUrl, string? reference, out string fileName)
    {
        fileName = "";
        if (string.IsNullOrWhiteSpace(reference))
        {
            return false;
        }

        var baseUrl = publicBaseUrl.TrimEnd('/');
        var expectedPrefix = reference.StartsWith(relativePrefix, StringComparison.Ordinal)
            ? relativePrefix
            : baseUrl + relativePrefix;
        if (!reference.StartsWith(expectedPrefix, StringComparison.Ordinal) ||
            reference.Length <= expectedPrefix.Length)
        {
            return false;
        }

        var candidate = reference[expectedPrefix.Length..];
        if (candidate.Contains('/') || candidate.Contains('\\') || !IsGeneratedFileName(candidate))
        {
            return false;
        }

        fileName = candidate;
        return true;
    }

    public static string SafePath(string root, string child)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(fullRoot, child));
        if (!full.StartsWith(fullRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Invalid media path.");
        }

        return full;
    }
}
