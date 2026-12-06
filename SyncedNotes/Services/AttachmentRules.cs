using Microsoft.AspNetCore.StaticFiles;

namespace SyncedNotes.Services;

/// <summary>
/// Notes can carry two kinds of attachment:
/// <list type="bullet">
/// <item><b>Images</b>, shown inline. They're recognised by their content (magic bytes), never by the type or name the
/// client supplies. SVG is deliberately not treated as an image because it can contain script.</item>
/// <item><b>Files</b> of any other type, such as PDFs. They're only ever offered as downloads
/// (<c>Content-Disposition: attachment</c>), so the browser never renders them on the app's origin.</item>
/// </list>
/// </summary>
public static class AttachmentRules
{
    public const string BinaryType = "application/octet-stream";

    private static readonly FileExtensionContentTypeProvider ContentTypes = new();

    public static string? DetectImageType(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12) return null;

        if (data[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })) return "image/png";
        if (data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF) return "image/jpeg";
        if (data[..6].SequenceEqual("GIF87a"u8) || data[..6].SequenceEqual("GIF89a"u8)) return "image/gif";
        if (data[..4].SequenceEqual("RIFF"u8) && data[8..12].SequenceEqual("WEBP"u8)) return "image/webp";
        if (data[..2].SequenceEqual("BM"u8)) return "image/bmp";
        if (data[4..8].SequenceEqual("ftyp"u8))
        {
            var brand = data[8..12];
            if (brand.SequenceEqual("avif"u8) || brand.SequenceEqual("avis"u8)) return "image/avif";
        }
        return null;
    }

    /// <summary>Whether a stored attachment is one of the images that <see cref="DetectImageType"/> recognises.</summary>
    public static bool IsImage(string contentType) => contentType is
        "image/png" or "image/jpeg" or "image/gif" or "image/webp" or "image/bmp" or "image/avif";

    /// <summary>
    /// The content type stored for a file that isn't a recognised image, taken from its file name so the browser and
    /// operating system know what they're downloading. Types a browser can run script in or display as an image
    /// (HTML, SVG, XML, JavaScript and every image/* type) become <see cref="BinaryType"/>, so a file is never mistaken
    /// for an image and stays a download even if a cached copy loses its headers.
    /// </summary>
    public static string FileContentType(string fileName)
    {
        if (!ContentTypes.TryGetContentType(fileName, out var type)) return BinaryType;
        type = type.ToLowerInvariant();
        // Browsers show text/xml, application/xml and every +xml type (XHTML, SVG, RSS…) as XML documents, which can
        // contain script. Office formats such as application/vnd.openxmlformats-… are not among them.
        var active = type.StartsWith("image/", StringComparison.Ordinal) ||
                     type.Contains("html", StringComparison.Ordinal) ||
                     type is "text/xml" or "application/xml" ||
                     type.EndsWith("+xml", StringComparison.Ordinal) ||
                     type.Contains("javascript", StringComparison.Ordinal) ||
                     type.Contains("ecmascript", StringComparison.Ordinal);
        return active || type.Length > 100 ? BinaryType : type;
    }

    public static string ExtensionFor(string contentType) => contentType switch
    {
        "image/png" => ".png",
        "image/jpeg" => ".jpg",
        "image/gif" => ".gif",
        "image/webp" => ".webp",
        "image/bmp" => ".bmp",
        "image/avif" => ".avif",
        _ => ".bin",
    };

    /// <summary>
    /// The extension an exported copy is saved with: the image type's own for images, otherwise the one the file was
    /// uploaded with (letters and digits only), so the file still opens in the right program.
    /// </summary>
    public static string ExportExtension(string contentType, string fileName)
    {
        if (IsImage(contentType)) return ExtensionFor(contentType);
        var extension = Path.GetExtension(fileName);
        return extension.Length is > 1 and <= 11 && extension.Skip(1).All(char.IsAsciiLetterOrDigit)
            ? extension.ToLowerInvariant()
            : ".bin";
    }

    /// <summary>
    /// Characters that aren't allowed in a file name on Windows, macOS or Linux, whichever the server runs on, so a
    /// downloaded file keeps its name everywhere.
    /// </summary>
    private static readonly HashSet<char> InvalidFileNameChars =
        [.. Path.GetInvalidFileNameChars(), '/', '\\', ':', '*', '?', '"', '<', '>', '|'];

    public static string SanitizeFileName(string? name, string contentType)
    {
        var fallback = (IsImage(contentType) ? "image" : "file") + ExtensionFor(contentType);
        if (string.IsNullOrWhiteSpace(name)) return fallback;
        var clean = new string(name.Trim().Select(c => InvalidFileNameChars.Contains(c) || char.IsControl(c) ? '_' : c).ToArray());
        clean = Path.GetFileName(clean);
        if (clean.Length > 120) clean = clean[^120..];
        return clean.Length == 0 ? fallback : clean;
    }
}
