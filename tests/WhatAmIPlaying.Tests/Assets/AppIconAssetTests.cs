namespace WhatAmIPlaying.Tests.Assets;

using System.Buffers.Binary;
using System.Xml.Linq;
using Xunit;

public sealed class AppIconAssetTests
{
    private static readonly XNamespace AndroidNs = "http://schemas.android.com/apk/res/android";

    [Fact]
    public void WindowsAppIco_ExistsWithValidMultiResolutionHeaderAndPayloads()
    {
        string repoRoot = RequireRepoRoot();
        string icoPath = Path.Combine(repoRoot, "src", "WhatAmIPlaying.Windows", "Assets", "app.ico");
        Assert.True(File.Exists(icoPath), $"Missing Windows icon file: {icoPath}");

        byte[] data = File.ReadAllBytes(icoPath);
        Assert.True(data.Length >= 22, "ICO file too small.");

        // ICONDIR header: 00 00 01 00 + image count
        Assert.Equal(0, BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(0, 2)));
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(2, 2)));
        ushort count = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(4, 2));
        Assert.True(count >= 4, $"Expected multi-resolution ICO (>= 4 frames), found {count}.");

        var sizes = new HashSet<int>();
        for (int i = 0; i < count; i++)
        {
            int entryOffset = 6 + i * 16;
            Assert.True(entryOffset + 16 <= data.Length);

            int width = data[entryOffset] == 0 ? 256 : data[entryOffset];
            int height = data[entryOffset + 1] == 0 ? 256 : data[entryOffset + 1];
            Assert.Equal(width, height);

            uint bytesInRes = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(entryOffset + 8, 4));
            uint imageOffset = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(entryOffset + 12, 4));
            Assert.True(bytesInRes > 0 && imageOffset + bytesInRes <= (uint)data.Length,
                $"ICO entry {i} ({width}x{height}) has out-of-bounds payload.");

            ReadOnlySpan<byte> payload = data.AsSpan((int)imageOffset, (int)bytesInRes);
            bool isPng = payload.Length >= 8
                && payload[0] == 0x89 && payload[1] == 0x50 && payload[2] == 0x4E && payload[3] == 0x47;
            bool isDib = payload.Length >= 40
                && BinaryPrimitives.ReadUInt32LittleEndian(payload[..4]) == 40
                && BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(4, 4)) == width
                && BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(8, 4)) == height * 2;

            Assert.True(isPng || isDib, $"ICO entry {i} ({width}x{height}) is neither a valid PNG nor a valid 32-bit DIB.");
            sizes.Add(width);
        }

        Assert.Contains(16, sizes);
        Assert.Contains(32, sizes);
        Assert.Contains(48, sizes);
        Assert.Contains(256, sizes);
    }

    [Fact]
    public void WindowsProjectAndUiAndReleaseWorkflow_ConfigureApprovedAppIcon()
    {
        string repoRoot = RequireRepoRoot();

        string winCsproj = File.ReadAllText(Path.Combine(repoRoot, "src", "WhatAmIPlaying.Windows", "WhatAmIPlaying.Windows.csproj"));
        Assert.Contains("<ApplicationIcon>Assets\\app.ico</ApplicationIcon>", winCsproj, StringComparison.Ordinal);

        string uiCsproj = File.ReadAllText(Path.Combine(repoRoot, "src", "WhatAmIPlaying.UI", "WhatAmIPlaying.UI.csproj"));
        Assert.Contains("Assets\\app-icon.png", uiCsproj, StringComparison.Ordinal);

        string uiHost = File.ReadAllText(Path.Combine(repoRoot, "src", "WhatAmIPlaying.Windows", "AvaloniaUiSubprocessHost.cs"));
        Assert.Contains("avares://WhatAmIPlaying.UI/Assets/app-icon.png", uiHost, StringComparison.Ordinal);

        string mainShell = File.ReadAllText(Path.Combine(repoRoot, "src", "WhatAmIPlaying.UI", "Views", "MainShellView.axaml"));
        Assert.Contains("avares://WhatAmIPlaying.UI/Assets/app-icon.png", mainShell, StringComparison.Ordinal);

        string releaseYml = File.ReadAllText(Path.Combine(repoRoot, ".github", "workflows", "release.yml"));
        Assert.Contains("--icon src/WhatAmIPlaying.Windows/Assets/app.ico", releaseYml, StringComparison.Ordinal);
    }

    [Fact]
    public void UiAppIconPng_IsValid256x256RgbaPng()
    {
        string repoRoot = RequireRepoRoot();
        string pngPath = Path.Combine(repoRoot, "src", "WhatAmIPlaying.UI", "Assets", "app-icon.png");
        AssertValidPng(pngPath, expectedWidth: 256, expectedHeight: 256, requireAlpha: true);
    }

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    public void FastlaneAndroidIcons_AreValid512x512Pngs(string locale)
    {
        string repoRoot = RequireRepoRoot();
        string pngPath = Path.Combine(repoRoot, "fastlane", "metadata", "android", locale, "images", "icon.png");
        AssertValidPng(pngPath, expectedWidth: 512, expectedHeight: 512, requireAlpha: true);
    }

    [Fact]
    public void AndroidVectorDrawables_AreWellFormedAndUseApprovedE3Palette()
    {
        string repoRoot = RequireRepoRoot();
        string drawableDir = Path.Combine(repoRoot, "src", "WhatAmIPlaying.Android", "Resources", "drawable");

        // 1. ic_launcher_background.xml — flat #111927, 108dp x 108dp
        XDocument bgDoc = XDocument.Load(Path.Combine(drawableDir, "ic_launcher_background.xml"));
        Assert.NotNull(bgDoc.Root);
        Assert.Equal("vector", bgDoc.Root!.Name.LocalName);
        Assert.Equal("108", bgDoc.Root.Attribute(AndroidNs + "viewportWidth")?.Value);
        Assert.Equal("108", bgDoc.Root.Attribute(AndroidNs + "viewportHeight")?.Value);
        string[] bgFills = bgDoc.Root.Elements("path")
            .Select(p => p.Attribute(AndroidNs + "fillColor")?.Value ?? string.Empty)
            .ToArray();
        Assert.Contains("#111927", bgFills);

        // 2. ic_launcher_foreground.xml — 108dp x 108dp with #FFFFFF gamepad + #1AC765 LED capsule
        XDocument fgDoc = XDocument.Load(Path.Combine(drawableDir, "ic_launcher_foreground.xml"));
        Assert.NotNull(fgDoc.Root);
        Assert.Equal("vector", fgDoc.Root!.Name.LocalName);
        Assert.Equal("108", fgDoc.Root.Attribute(AndroidNs + "viewportWidth")?.Value);
        Assert.Equal("108", fgDoc.Root.Attribute(AndroidNs + "viewportHeight")?.Value);
        string[] fgColors = fgDoc.Root.Elements("path")
            .SelectMany(p => new[]
            {
                p.Attribute(AndroidNs + "fillColor")?.Value,
                p.Attribute(AndroidNs + "strokeColor")?.Value
            })
            .Where(static c => !string.IsNullOrEmpty(c))
            .Select(static c => c!)
            .ToArray();
        Assert.Contains("#FFFFFF", fgColors);
        Assert.Contains("#1AC765", fgColors);
        Assert.All(fgDoc.Root.Elements("path"), p =>
            Assert.False(string.IsNullOrWhiteSpace(p.Attribute(AndroidNs + "pathData")?.Value)));

        // 3. ic_stat_waip.xml — 24dp x 24dp strictly monochrome #FFFFFF
        XDocument statDoc = XDocument.Load(Path.Combine(drawableDir, "ic_stat_waip.xml"));
        Assert.NotNull(statDoc.Root);
        Assert.Equal("vector", statDoc.Root!.Name.LocalName);
        Assert.Equal("24", statDoc.Root.Attribute(AndroidNs + "viewportWidth")?.Value);
        Assert.Equal("24", statDoc.Root.Attribute(AndroidNs + "viewportHeight")?.Value);
        string[] statColors = statDoc.Root.Elements("path")
            .SelectMany(p => new[]
            {
                p.Attribute(AndroidNs + "fillColor")?.Value,
                p.Attribute(AndroidNs + "strokeColor")?.Value
            })
            .Where(static c => !string.IsNullOrEmpty(c))
            .Select(static c => c!)
            .ToArray();
        Assert.Contains("#FFFFFF", statColors);
        Assert.All(statColors, c => Assert.True(c is "#FFFFFF" or "#00000000",
            $"Expected strictly monochrome #FFFFFF or transparent in ic_stat_waip.xml, found {c}."));
    }

    private static void AssertValidPng(string path, int expectedWidth, int expectedHeight, bool requireAlpha)
    {
        Assert.True(File.Exists(path), $"Missing PNG file: {path}");
        byte[] data = File.ReadAllBytes(path);
        Assert.True(data.Length >= 33, $"PNG file too small: {path}");

        ReadOnlySpan<byte> sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        Assert.True(data.AsSpan(0, 8).SequenceEqual(sig), $"Invalid PNG signature: {path}");
        Assert.Equal("IHDR", System.Text.Encoding.ASCII.GetString(data, 12, 4));

        int width = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(16, 4));
        int height = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(20, 4));
        byte colorType = data[25];

        Assert.Equal(expectedWidth, width);
        Assert.Equal(expectedHeight, height);
        if (requireAlpha)
        {
            Assert.True(colorType is 4 or 6, $"Expected alpha-capable PNG color type (4 or 6), got {colorType} for {path}.");
        }
    }

    private static string RequireRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "WhatAmIPlaying.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate WhatAmIPlaying.sln from test base directory.");
    }
}
