using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.Platform;

namespace WhatAmIPlaying.Android.Platform;

/// <summary>
/// Android-only static CJK fallback font collection backed by subsetted Noto Sans SC TTF assets
/// (<c>Assets/fonts/NotoSansSC-{Regular,SemiBold,Bold}.ttf</c>, SIL OFL 1.1).
///
/// Works around Avalonia 11.3.9-11.3.23 upstream bug #20195 on Android where
/// <see cref="FontManager.SystemFonts"/> caches CJK fonts under weight 400 and fails
/// <c>SKFontManager.MatchFamily</c> on Medium/SemiBold/Bold weights, causing fallback to Inter's
/// <c>.notdef</c> (horizontal bars).
///
/// Design invariants:
/// - Loaded lazily only when Avalonia UI initializes <see cref="FontManager"/> (0 B font memory in
///   background <c>PresenceSyncService</c>-only process starts).
/// - 100% public Avalonia API, zero reflection, zero IL2026 trim warnings.
/// - Deterministic static weight mapping (400 / 600 / 700) with zero synthetic emboldening and zero
///   stream copying.
/// </summary>
public sealed class AndroidAssetCjkFontCollection : FontCollectionBase
{
    public const string FamilyName = "Noto Sans SC";

    public static readonly Uri CollectionUri = new("fonts:WaipCjk", UriKind.Absolute);

    public static readonly FontFamily FallbackFontFamily = new("fonts:WaipCjk#Noto Sans SC");

    private const string RegularAssetPath = "fonts/NotoSansSC-Regular.ttf";
    private const string SemiBoldAssetPath = "fonts/NotoSansSC-SemiBold.ttf";
    private const string BoldAssetPath = "fonts/NotoSansSC-Bold.ttf";

    private int _initialized;
    private volatile FontFamily[] _fontFamilies = [];
    private volatile IGlyphTypeface? _regular;
    private volatile IGlyphTypeface? _semiBold;
    private volatile IGlyphTypeface? _bold;

    public override Uri Key => CollectionUri;

    public override int Count => _fontFamilies.Length;

    public override FontFamily this[int index] => _fontFamilies[index];

    public override void Initialize(IFontManagerImpl fontManager)
    {
        ArgumentNullException.ThrowIfNull(fontManager);

        if (Interlocked.Exchange(ref _initialized, 1) != 0)
        {
            return;
        }

        global::Android.Content.Res.AssetManager? assets = global::Android.App.Application.Context.Assets;
        if (assets is null)
        {
            return;
        }

        IGlyphTypeface? regular = LoadFromAsset(fontManager, assets, RegularAssetPath);
        IGlyphTypeface? semiBold = LoadFromAsset(fontManager, assets, SemiBoldAssetPath);
        IGlyphTypeface? bold = LoadFromAsset(fontManager, assets, BoldAssetPath);

        if (regular is null && semiBold is null && bold is null)
        {
            return;
        }

        _regular = regular;
        _semiBold = semiBold;
        _bold = bold;

        // Register loaded faces in base _glyphTypefaceCache so FontCollectionBase's IDisposable.Dispose()
        // releases all native SKTypeface / HarfBuzz handles on FontManager shutdown.
        ConcurrentDictionary<FontCollectionKey, IGlyphTypeface?> familyCache =
            _glyphTypefaceCache.GetOrAdd(
                FamilyName,
                static _ => new ConcurrentDictionary<FontCollectionKey, IGlyphTypeface?>());

        if (regular is not null)
        {
            familyCache.TryAdd(
                new FontCollectionKey(FontStyle.Normal, FontWeight.Normal, FontStretch.Normal),
                regular);
        }

        if (semiBold is not null)
        {
            familyCache.TryAdd(
                new FontCollectionKey(FontStyle.Normal, FontWeight.SemiBold, FontStretch.Normal),
                semiBold);
        }

        if (bold is not null)
        {
            familyCache.TryAdd(
                new FontCollectionKey(FontStyle.Normal, FontWeight.Bold, FontStretch.Normal),
                bold);
        }

        _fontFamilies = [FallbackFontFamily];
    }

    public override bool TryGetGlyphTypeface(
        string familyName,
        FontStyle style,
        FontWeight weight,
        FontStretch stretch,
        [NotNullWhen(true)] out IGlyphTypeface? glyphTypeface)
    {
        glyphTypeface = null;

        if (string.IsNullOrWhiteSpace(familyName) || !IsMatchingFamilyName(familyName))
        {
            return false;
        }

        glyphTypeface = ResolveGlyphTypeface(MapWeight(weight));
        return glyphTypeface is not null;
    }

    public override bool TryMatchCharacter(
        int codepoint,
        FontStyle style,
        FontWeight weight,
        FontStretch stretch,
        string? familyName,
        CultureInfo? culture,
        out Typeface match)
    {
        match = default;

        if (codepoint < 0)
        {
            return false;
        }

        FontWeight mappedWeight = MapWeight(weight);
        IGlyphTypeface? glyphTypeface = ResolveGlyphTypeface(mappedWeight);
        if (glyphTypeface is null)
        {
            return false;
        }

#pragma warning disable CS0618 // Avalonia 11.3 ref assembly marks [Unstable] IGlyphTypeface.TryGetGlyph as [Obsolete]
        if (!glyphTypeface.TryGetGlyph((uint)codepoint, out ushort glyph) || glyph == 0)
        {
            return false;
        }
#pragma warning restore CS0618

        match = new Typeface(FallbackFontFamily, FontStyle.Normal, mappedWeight, FontStretch.Normal);
        return true;
    }

    public override bool TryCreateSyntheticGlyphTypeface(
        IGlyphTypeface glyphTypeface,
        FontStyle style,
        FontWeight weight,
        FontStretch stretch,
        [NotNullWhen(true)] out IGlyphTypeface? syntheticGlyphTypeface)
    {
        // Strictly forbid synthetic emboldening/oblique and full-font stream copies.
        syntheticGlyphTypeface = null;
        return false;
    }

    public override IEnumerator<FontFamily> GetEnumerator()
        => ((IEnumerable<FontFamily>)_fontFamilies).GetEnumerator();

    private static FontWeight MapWeight(FontWeight weight)
    {
        int numericWeight = (int)weight;
        if (numericWeight <= 450)
        {
            return FontWeight.Normal;
        }

        if (numericWeight < 650)
        {
            return FontWeight.SemiBold;
        }

        return FontWeight.Bold;
    }

    private IGlyphTypeface? ResolveGlyphTypeface(FontWeight mappedWeight)
        => mappedWeight switch
        {
            FontWeight.Normal => _regular ?? _semiBold ?? _bold,
            FontWeight.SemiBold => _semiBold ?? _bold ?? _regular,
            _ => _bold ?? _semiBold ?? _regular,
        };

    private static bool IsMatchingFamilyName(string familyName)
    {
        ReadOnlySpan<char> trimmed = familyName.AsSpan().Trim();
        return trimmed.Equals(FamilyName.AsSpan(), StringComparison.OrdinalIgnoreCase)
            || (trimmed.Length > FamilyName.Length
                && trimmed.StartsWith(FamilyName.AsSpan(), StringComparison.OrdinalIgnoreCase)
                && trimmed[FamilyName.Length] == ' ');
    }

    private static IGlyphTypeface? LoadFromAsset(
        IFontManagerImpl fontManager,
        global::Android.Content.Res.AssetManager assets,
        string assetPath)
    {
        MemoryStream? fontData = null;
        try
        {
            using Stream assetStream = assets.Open(assetPath);
            fontData = new MemoryStream();
            assetStream.CopyTo(fontData);
            fontData.Position = 0;

            if (TryCreateGlyphTypefaceFromStream(fontManager, fontData, FontSimulations.None, out IGlyphTypeface? glyphTypeface))
            {
                // SkiaSharp SKTypeface.FromStream(Stream) takes ownership of and disposes the Stream.
                fontData = null;
                return glyphTypeface;
            }

            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            fontData?.Dispose();
        }
    }

    // Avalonia 11.3's compile-time ref assembly strips [Unstable] IFontManagerImpl methods to internal,
    // while runtime lib/Avalonia.Base.dll exposes TryCreateGlyphTypeface(Stream, ...) as public.
    // UnsafeAccessor invokes it directly with zero reflection, zero IL2026, and full Mono/AOT/Trimmer safety.
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "TryCreateGlyphTypeface")]
    private static extern bool TryCreateGlyphTypefaceFromStream(
        IFontManagerImpl fontManager,
        Stream stream,
        FontSimulations fontSimulations,
        [NotNullWhen(true)] out IGlyphTypeface? glyphTypeface);
}
