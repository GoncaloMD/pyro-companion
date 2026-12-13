using System.Xml;

namespace Companion.Core.Cards;

/// <summary>Card names by MTGO catalog id, for ids Scryfall doesn't know.</summary>
public interface IMtgoCatalog
{
    /// <summary>The names it knows of <paramref name="ids"/>; ids it doesn't know are left out.</summary>
    IReadOnlyDictionary<int, string> NamesOf(IReadOnlyCollection<int> ids);
}

/// <summary>
/// MTGO's own card catalogue, read from the installed client (its <c>CardDataSource</c> folder): the fallback for
/// printings Scryfall has no <c>mtgo_id</c> for, e.g. MTGO-only promos (the phantom Vintage Cube's retro set
/// <c>PRM_RTO</c>: Mishra's Workshop 144340, seen 2026-12-12). Nothing is shipped or kept: the index is built from the
/// files on this computer the first time an id is asked, and built again when an id is missing and MTGO has updated
/// since (ClickOnce installs each version in a new folder), looked for at most every <see cref="RecheckAfter"/>.
/// <para>Layout: <c>client_&lt;SET&gt;.xml</c> holds a set's printings (<c>DigitalObject DigitalObjectCatalogID="DOC_&lt;id&gt;"</c>,
/// its name a reference <c>CARDNAME_STRING id="ID1027_&lt;n&gt;"</c>; a foil just a <c>CLONE_ID</c> of its regular
/// printing); <c>CARDNAME_STRING.xml</c> maps the references to names.</para>
/// </summary>
public sealed class MtgoCatalog(string root, TimeProvider? time = null) : IMtgoCatalog
{
    public const string FolderName = "CardDataSource";
    public const string NamesFile = "CARDNAME_STRING.xml";
    public static readonly TimeSpan RecheckAfter = TimeSpan.FromMinutes(10);

    /// <summary>Where ClickOnce installs MTGO: <c>%LOCALAPPDATA%\Apps\2.0</c>.</summary>
    public static string DefaultRoot() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Apps", "2.0");

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _lock = new();
    private Index? _index;
    private DateTimeOffset _checkedAt = DateTimeOffset.MinValue;

    /// <summary>The catalogue folder the index was built from (diagnostics).</summary>
    public string? Source => _index?.Folder;

    public IReadOnlyDictionary<int, string> NamesOf(IReadOnlyCollection<int> ids)
    {
        lock (_lock)
        {
            if ((_index is null || ids.Any(id => _index.NameOf(id) is null)) && _time.GetUtcNow() - _checkedAt >= RecheckAfter)
                Refresh();
            var names = new Dictionary<int, string>();
            foreach (var id in ids)
                if (_index?.NameOf(id) is { } name) names[id] = name;
            return names;
        }
    }

    private void Refresh()
    {
        _checkedAt = _time.GetUtcNow();
        if (Newest(root) is not { } names) return;
        var version = names.LastWriteTimeUtc;
        if (_index is { } old && old.Folder == names.DirectoryName && old.Version == version) return;
        try { _index = Index.Build(names.DirectoryName!, version); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or XmlException) { }
    }

    /// <summary>The newest installed catalogue's names file (old MTGO versions' folders may linger).</summary>
    internal static FileInfo? Newest(string root)
    {
        if (!Directory.Exists(root)) return null;
        try
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
            return Directory.EnumerateFiles(root, NamesFile, options)
                .Where(p => string.Equals(Path.GetFileName(Path.GetDirectoryName(p)), FolderName, StringComparison.OrdinalIgnoreCase))
                .Select(p => new FileInfo(p))
                .MaxBy(f => f.LastWriteTimeUtc);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private sealed class Index(string folder, DateTime version, Dictionary<int, string> nameRefs, Dictionary<int, int> clones, Dictionary<string, string> names)
    {
        public string Folder { get; } = folder;
        public DateTime Version { get; } = version;

        public string? NameOf(int id) =>
            nameRefs.TryGetValue(id, out var r) && names.TryGetValue(r, out var name) ? name
            : clones.TryGetValue(id, out var regular) && nameRefs.TryGetValue(regular, out var cr) && names.TryGetValue(cr, out var cname) ? cname
            : null;

        public static Index Build(string folder, DateTime version)
        {
            var nameRefs = new Dictionary<int, string>();
            var clones = new Dictionary<int, int>();
            foreach (var file in Directory.EnumerateFiles(folder, "client_*.xml"))
            {
                if (file.EndsWith("_DO.xml", StringComparison.OrdinalIgnoreCase)) continue;
                try { ReadSet(file, nameRefs, clones); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or XmlException) { }   // one bad set: the rest still count
            }
            var names = new Dictionary<string, string>(StringComparer.Ordinal);
            using (var reader = XmlReader.Create(Path.Combine(folder, NamesFile), Settings))
            {
                reader.Read();
                while (!reader.EOF)
                {
                    if (reader.NodeType != XmlNodeType.Element || reader.Name != "CARDNAME_STRING_ITEM" || reader.GetAttribute("id") is not { } id)
                    {
                        reader.Read();
                        continue;
                    }
                    // Reading the content moves to the node after the item: no Read() of our own (it would skip the next item)
                    var name = reader.ReadElementContentAsString().Trim();
                    if (name.Length > 0) names.TryAdd(id, name);
                }
            }
            return new Index(folder, version, nameRefs, clones, names);
        }

        private static void ReadSet(string file, Dictionary<int, string> nameRefs, Dictionary<int, int> clones)
        {
            using var reader = XmlReader.Create(file, Settings);
            var current = 0;
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element) continue;
                switch (reader.Name)
                {
                    case "DigitalObject":
                        current = reader.GetAttribute("DigitalObjectCatalogID") is { } doc && doc.StartsWith("DOC_", StringComparison.Ordinal)
                                  && int.TryParse(doc.AsSpan(4), out var id) ? id : 0;
                        break;
                    case "CARDNAME_STRING" when current > 0 && reader.GetAttribute("id") is { } nameRef:
                        nameRefs.TryAdd(current, nameRef);
                        break;
                    case "CLONE_ID" when current > 0 && int.TryParse(reader.GetAttribute("value"), out var regular):
                        clones.TryAdd(current, regular);
                        break;
                }
            }
        }

        private static readonly XmlReaderSettings Settings = new() { DtdProcessing = DtdProcessing.Ignore, IgnoreWhitespace = true, IgnoreComments = true };
    }
}
