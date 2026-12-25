using Dydus.Core;

namespace Dydus.Core.Tests;

public class ProductInfoTests
{
    [Fact]
    public void Version_HasNoSourceRevisionSuffix()
    {
        Assert.DoesNotContain('+', ProductInfo.Version);
        Assert.True(System.Version.TryParse(ProductInfo.Version, out _), $"Not a plain version: '{ProductInfo.Version}'");
    }

    [Fact]
    public void Tagline_UsesOnlyAsciiDashes()
    {
        // Project rule: no em-dash or en-dash in anything the user sees.
        // Code points, so the source file itself stays free of these characters.
        Assert.DoesNotContain((char)0x2014, ProductInfo.Tagline); // em-dash
        Assert.DoesNotContain((char)0x2013, ProductInfo.Tagline); // en-dash
    }

    /// <summary>UnRAR's license asks for this paragraph wherever its code goes, also in the portable app.</summary>
    [Fact]
    public void Notices_AreInsideTheProgram_WithUnRarsParagraph()
    {
        string notices = string.Join(' ', ProductInfo.ReadNotices().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        Assert.Contains("Copyright (c) 2014 Adam Hathcock", notices, StringComparison.Ordinal);
        Assert.Contains("UnRAR source code may be used in any software to handle RAR archives without limitations free of charge, but cannot be used to develop RAR (WinRAR) compatible archiver", notices, StringComparison.Ordinal);
        Assert.DoesNotContain((char)0x2014, notices);
    }
}
