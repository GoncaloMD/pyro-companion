using Companion.Core.Cards;

namespace Companion.Core.Tests;

/// <summary>MTGO's card catalogue read from the installed client's files (CardDataSource), laid out as MTGO 3.4 has them.</summary>
public sealed class MtgoCatalogTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pyro-catalog-" + Guid.NewGuid().ToString("N"));
    private readonly ManualTime _time = new(new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    /// <summary>One installed MTGO version's catalogue: its set files and names file, written at <paramref name="written"/>.</summary>
    private void Install(string version, DateTime written, string names, params (string Set, string Xml)[] sets)
    {
        var folder = Path.Combine(_root, "R8062HGN.RV2", "XO1OJAMH.XEJ", $"mtgo.exe_{version}", MtgoCatalog.FolderName);
        Directory.CreateDirectory(folder);
        foreach (var (set, xml) in sets)
            File.WriteAllText(Path.Combine(folder, $"client_{set}.xml"), $"""<?xml version="1.0" encoding="UTF-8"?><CardSet id="{set}">{xml}</CardSet>""");
        var file = Path.Combine(folder, MtgoCatalog.NamesFile);
        File.WriteAllText(file, $"""<?xml version="1.0" encoding="UTF-8"?><CARDNAME_STRING_ITEMS>{names}</CARDNAME_STRING_ITEMS>""");
        File.SetLastWriteTimeUtc(file, written);
    }

    private static string Card(int id, int nameRef) => $"""
        <DigitalObject DigitalObjectCatalogID="DOC_{id}">
          <ARTID value="1"/>
          <CARDNAME_STRING id="ID1027_{nameRef}"/>
          <CARDSETNAME_STRING id="ID1285_317"/>
        </DigitalObject>
        """;

    private static string Foil(int id, int regular) => $"""<DigitalObject DigitalObjectCatalogID="DOC_{id}"><CLONE_ID value="{regular}"/><IS_FOIL/></DigitalObject>""";

    private static string Name(int nameRef, string name) => $"""<CARDNAME_STRING_ITEM id="ID1027_{nameRef}">{name}</CARDNAME_STRING_ITEM>""";

    [Fact]
    public void Names_printings_and_their_foils_from_the_installed_catalogue()
    {
        Install("v1", new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), Name(20551, "Mishra's Workshop") + Name(887, "Council's Judgment"),
            ("PRM_RTO", Card(144340, 20551) + Foil(144341, 144340) + Card(156686, 887)),
            ("PRM_RTO_DO", "<junk"));   // the small _DO files aren't read

        var catalog = new MtgoCatalog(_root, _time);
        var names = catalog.NamesOf([144340, 144341, 156686, 999]);

        Assert.Equal("Mishra's Workshop", names[144340]);
        Assert.Equal("Mishra's Workshop", names[144341]);   // a foil: its regular printing's name
        Assert.Equal("Council's Judgment", names[156686]);
        Assert.False(names.ContainsKey(999));
    }

    [Fact]
    public void A_missing_id_reads_a_newer_install_at_most_every_ten_minutes()
    {
        Install("v1", new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), Name(1, "Black Lotus"), ("PRM_RTO", Card(100, 1)));
        var catalog = new MtgoCatalog(_root, _time);
        Assert.Equal(["Black Lotus"], catalog.NamesOf([100]).Values);

        // MTGO updates (a new version folder) and adds a printing
        Install("v2", new DateTime(2026, 12, 13, 0, 0, 0, DateTimeKind.Utc), Name(1, "Black Lotus") + Name(2, "Walking Ballista"),
            ("PRM_RTO", Card(100, 1) + Card(156778, 2)));
        Assert.Empty(catalog.NamesOf([156778]));   // looked for a moment ago: not again yet

        _time.Advance(MtgoCatalog.RecheckAfter);
        Assert.Equal("Walking Ballista", catalog.NamesOf([156778])[156778]);
        Assert.Contains("mtgo.exe_v2", catalog.Source);
    }

    [Fact]
    public void No_mtgo_installed_names_nothing()
    {
        Assert.Empty(new MtgoCatalog(_root, _time).NamesOf([144340]));
    }
}
