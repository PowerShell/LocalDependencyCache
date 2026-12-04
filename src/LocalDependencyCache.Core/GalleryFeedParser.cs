using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace LocalDependencyCache.Core;

public static class GalleryFeedParser
{
    private static readonly XNamespace Atom = "http://www.w3.org/2005/Atom";
    private static readonly XNamespace Metadata = "http://schemas.microsoft.com/ado/2007/08/dataservices/metadata";
    private static readonly XNamespace Data = "http://schemas.microsoft.com/ado/2007/08/dataservices";

    public static IReadOnlyList<PackageEntry> ParsePackages(Stream stream)
    {
        var document = XDocument.Load(stream, LoadOptions.None);
        var packages = new List<PackageEntry>();

        foreach (var entry in document.Descendants(Atom + "entry"))
        {
            var properties = entry.Descendants(Metadata + "properties").FirstOrDefault();
            if (properties is null)
            {
                continue;
            }

            string? GetValue(string name) => properties.Element(Data + name)?.Value;

            var id = GetValue("Id")?.Trim() ?? throw new InvalidDataException("Gallery entry is missing Id.");
            var version = GetValue("Version")?.Trim() ?? throw new InvalidDataException($"Gallery entry {id} is missing Version.");

            packages.Add(PackageEntry.Create(
                id,
                version,
                GetValue("NormalizedVersion")?.Trim(),
                GetValue("Title")?.Trim(),
                GetValue("Description")?.Trim(),
                GetValue("Authors")?.Trim(),
                GetValue("Owners")?.Trim(),
                ParseDate(GetValue("Published")),
                ParseDate(GetValue("LastUpdated") ?? entry.Element(Atom + "updated")?.Value),
                ParseBoolean(GetValue("IsPrerelease")),
                ParseTags(GetValue("Tags")),
                GetValue("Dependencies")?.Trim(),
                ParseInt64(GetValue("VersionDownloadCount")),
                ParseBoolean(GetValue("IsLatestVersion")),
                ParseBoolean(GetValue("IsAbsoluteLatestVersion")),
                SerializeEntry(entry)));
        }

        return packages;
    }

    /// <summary>
    /// Serializes an entry as a standalone element that keeps the feed's namespace prefixes, so clients
    /// can wrap it in a feed element and parse it exactly as they would a Gallery response.
    /// </summary>
    private static string SerializeEntry(XElement entry)
    {
        var standalone = new XElement(entry);
        foreach (var declaration in entry.Ancestors().SelectMany(ancestor => ancestor.Attributes()).Where(attribute => attribute.IsNamespaceDeclaration))
        {
            if (standalone.Attribute(declaration.Name) is null)
            {
                standalone.Add(new XAttribute(declaration.Name, declaration.Value));
            }
        }

        // Entitize keeps carriage returns in text (for example "\r\n" in descriptions); written raw, an XML parser
        // would normalize them to "\n" and the entry would no longer match the Gallery's response.
        var settings = new XmlWriterSettings { OmitXmlDeclaration = true, NewLineHandling = NewLineHandling.Entitize };
        var builder = new StringBuilder();
        using (var writer = XmlWriter.Create(builder, settings))
        {
            standalone.WriteTo(writer);
        }

        return builder.ToString();
    }

    private static IReadOnlyList<string> ParseTags(string? rawTags)
    {
        if (string.IsNullOrWhiteSpace(rawTags))
        {
            return Array.Empty<string>();
        }

        return rawTags
            .Split(new[] { ' ', '\t', '\r', '\n', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToArray();
    }

    private static DateTimeOffset? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;
    }

    private static long? ParseInt64(string? value)
        => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;

    private static bool ParseBoolean(string? value)
        => bool.TryParse(value, out var parsed) && parsed;
}