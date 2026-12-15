namespace DoushaMediaCenter.Scraping;

/// <param name="Name">Provider name as the server spells it.</param>
/// <param name="Example">An ID of the form the site uses (the last part of its movie page's address).</param>
public sealed record MetaTubeSite(string Name, string Host, string Example);

/// <summary>
/// The movie sites of the bundled MetaTube server (engine/register.go of the pinned version in lib/fetch-metatube.ps1),
/// so they can be offered without starting it. A test compares them with the server.
/// </summary>
public static class MetaTubeSites
{
    public static IReadOnlyList<MetaTubeSite> All { get; } =
    [
        new("FANZA", "www.dmm.co.jp", "adn00306"),
        new("JavBus", "www.javbus.com", "SSNI-776"),
        new("JAV321", "www.jav321.com", "ebod00916"),
        new("MGS", "www.mgstage.com", "300MAAN-778"),
        new("DUGA", "duga.jp", "waap-1294"),
        new("SOD", "ec.sod.co.jp", "START-114-V"),
        new("FALENO", "faleno.jp", "fsdss754"),
        new("DAHLIA", "dahlia-av.jp", "dldss339"),
        new("MYWIFE", "mywife.cc", "1882"),
        new("AVE", "www.aventertainments.com", "142802"),
        new("JAVFREE", "javfree.me", "243452-1151912"),
        new("FC2", "adult.contents.fc2.com", "2812904"),
        new("FC2DB", "fc2db.net", "4573362"),
        new("FC2PPVDB", "fc2ppvdb.com", "4669533"),
        new("fc2hub", "javten.com", "1152468-2725031"),
        new("1Pondo", "www.1pondo.tv", "071319_870"),
        new("Caribbeancom", "www.caribbeancom.com", "050422-001"),
        new("CaribbeancomPR", "www.caribbeancompr.com", "052121_002"),
        new("10musume", "www.10musume.com", "042922_01"),
        new("PACOPACOMAMA", "www.pacopacomama.com", "032622_623"),
        new("MURAMURA", "www.muramura.tv", "091522_959"),
        new("HEYZO", "www.heyzo.com", "2189"),
        new("HeyDouga", "www.heydouga.com", "4037-479"),
        new("TOKYO-HOT", "my.tokyo-hot.com", "n1633"),
        new("KIN8", "www.kin8tengoku.com", "3604"),
        new("C0930", "www.c0930.com", "ki220913"),
        new("H0930", "www.h0930.com", "ori1643"),
        new("H4610", "www.h4610.com", "tk0047"),
        new("Gcolle", "gcolle.net", "847256"),
        new("Pcolle", "www.pcolle.com", "156785614478ab480db"),
        new("Getchu", "dl.getchu.com", "4018339"),
    ];

    /// <summary>The site of a provider key ("MetaTube:FANZA"); null for others and for sites only a user's server has.</summary>
    public static MetaTubeSite? Find(string providerKey) =>
        providerKey.StartsWith("MetaTube:", StringComparison.Ordinal)
            ? All.FirstOrDefault(s => s.Name.Equals(providerKey[9..], StringComparison.OrdinalIgnoreCase)) : null;
}
