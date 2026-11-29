namespace WhatAmIPlaying.Windows.Tray;

using WhatAmIPlaying.Core.Domain;
using global::Windows.Win32;
using global::Windows.Win32.Foundation;
using global::Windows.Win32.Graphics.Gdi;
using global::Windows.Win32.UI.WindowsAndMessaging;

/// <summary>
/// Programmatic crisp 32-bit ARGB Win32 HICON generator for all 8 canonical PresenceVisualState states.
/// Renders directly at exact DPI-scaled pixel dimensions (16/20/24/32 px) with color-blind-safe distinct overlay shapes
/// and light/dark taskbar adaptation — zero external .ico files or System.Drawing dependencies.
/// </summary>
internal static unsafe class TrayIconGenerator
{
    public static HICON CreateStateIcon(PresenceVisualState state, int sizePx, bool isLightTaskbar)
    {
        int size = Math.Clamp(sizePx, 16, 64);

        var bmi = new BITMAPINFO();
        bmi.bmiHeader.biSize = (uint)sizeof(BITMAPINFOHEADER);
        bmi.bmiHeader.biWidth = size;
        bmi.bmiHeader.biHeight = -size; // top-down DIB
        bmi.bmiHeader.biPlanes = 1;
        bmi.bmiHeader.biBitCount = 32;
        bmi.bmiHeader.biCompression = 0; // BI_RGB

        HDC screenDc = PInvoke.GetDC(HWND.Null);
        void* bitsPtr = null;
        HBITMAP hColorBitmap = default;
        HBITMAP hMaskBitmap = default;
        try
        {
            hColorBitmap = PInvoke.CreateDIBSection(screenDc, &bmi, DIB_USAGE.DIB_RGB_COLORS, &bitsPtr, HANDLE.Null, 0);
            if (hColorBitmap.IsNull || bitsPtr is null)
                return HICON.Null;

            Span<uint> pixels = new(bitsPtr, size * size);
            pixels.Clear();
            RenderIconPixels(pixels, size, state, isLightTaskbar);

            hMaskBitmap = PInvoke.CreateBitmap(size, size, 1, 1, null);
            if (hMaskBitmap.IsNull)
                return HICON.Null;

            var iconInfo = new ICONINFO
            {
                fIcon = true,
                xHotspot = 0,
                yHotspot = 0,
                hbmMask = hMaskBitmap,
                hbmColor = hColorBitmap
            };

            return PInvoke.CreateIconIndirect(&iconInfo);
        }
        finally
        {
            if (!hColorBitmap.IsNull)
                PInvoke.DeleteObject(hColorBitmap);
            if (!hMaskBitmap.IsNull)
                PInvoke.DeleteObject(hMaskBitmap);
            if (!screenDc.IsNull)
                PInvoke.ReleaseDC(HWND.Null, screenDc);
        }
    }

    private static void RenderIconPixels(Span<uint> pixels, int size, PresenceVisualState state, bool isLightTaskbar)
    {
        // Base badge colors & theme-aware neutral foreground
        (byte r, byte g, byte b) badgeColor = state switch
        {
            PresenceVisualState.Playing => (0x10, 0xB9, 0x81),         // Emerald green
            PresenceVisualState.Listening => (0x8B, 0x5C, 0xF6),       // Violet
            PresenceVisualState.ConnectedIdle => isLightTaskbar ? ((byte)0x1E, (byte)0x29, (byte)0x3B) : ((byte)0xE2, (byte)0xE8, (byte)0xF0),
            PresenceVisualState.Disconnected => (0x64, 0x74, 0x8B),
            PresenceVisualState.YieldedRealGame => (0x25, 0x63, 0xEB), // Dimmed Steam blue
            PresenceVisualState.YieldedToPeer => (0x08, 0x91, 0xB2),   // Cyan
            PresenceVisualState.PrivacyPaused => (0xF5, 0x9E, 0x0B),   // Amber
            PresenceVisualState.Reconnecting => (0x64, 0x74, 0x8B),    // Slate gray
            PresenceVisualState.AuthExpired => (0xEF, 0x44, 0x44),     // Crimson red
            _ => (0x64, 0x74, 0x8B)
        };

        (byte r, byte g, byte b) fgColor = state == PresenceVisualState.ConnectedIdle
            ? (isLightTaskbar ? ((byte)0x1E, (byte)0x29, (byte)0x3B) : ((byte)0xF8, (byte)0xFA, (byte)0xFC))
            : ((byte)0xFF, (byte)0xFF, (byte)0xFF);

        float center = (size - 1) * 0.5f;
        float radius = size * 0.45f;

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                // Normalized coordinates in [-1, +1]
                float nx = (x - center) / radius;
                float ny = (y - center) / radius;
                float dist = MathF.Sqrt((nx * nx) + (ny * ny));

                if (state == PresenceVisualState.ConnectedIdle)
                {
                    // Hollow theme-aware ring + crisp center play triangle
                    float ringAlpha = Coverage(MathF.Abs(dist - 0.84f), 0.16f, 0.14f);
                    bool inTriangle = nx >= -0.28f && nx <= 0.44f && MathF.Abs(ny) <= (0.44f - nx) * 0.62f;
                    float alpha = MathF.Max(ringAlpha, inTriangle ? 1f : 0f);
                    if (alpha > 0.01f)
                        pixels[(y * size) + x] = PackBgra(fgColor.r, fgColor.g, fgColor.b, (byte)(alpha * 255f));
                    continue;
                }

                if (state == PresenceVisualState.Reconnecting || state == PresenceVisualState.Disconnected)
                {
                    // Dashed neutral ring + center dot
                    float angle = MathF.Atan2(ny, nx);
                    bool dash = ((int)MathF.Floor((angle + MathF.PI) / (MathF.PI / 4f)) & 1) == 0;
                    float ringAlpha = dash ? Coverage(MathF.Abs(dist - 0.80f), 0.18f, 0.14f) : 0f;
                    float dotAlpha = Coverage(dist, 0.25f, 0.14f);
                    float alpha = MathF.Max(ringAlpha, dotAlpha);
                    if (alpha > 0.01f)
                        pixels[(y * size) + x] = PackBgra(badgeColor.r, badgeColor.g, badgeColor.b, (byte)(alpha * 255f));
                    continue;
                }

                // Filled antialiased circular badge for active/alert states
                float bgAlpha = Coverage(dist, 0.96f, 0.12f);
                if (bgAlpha <= 0.01f)
                    continue;

                bool isGlyph = IsStateGlyphPixel(state, nx, ny);
                if (isGlyph)
                {
                    pixels[(y * size) + x] = PackBgra(fgColor.r, fgColor.g, fgColor.b, (byte)(bgAlpha * 255f));
                }
                else
                {
                    byte a = state is PresenceVisualState.YieldedRealGame or PresenceVisualState.YieldedToPeer
                        ? (byte)(bgAlpha * 220f)
                        : (byte)(bgAlpha * 255f);
                    pixels[(y * size) + x] = PackBgra(badgeColor.r, badgeColor.g, badgeColor.b, a);
                }
            }
        }
    }

    private static bool IsStateGlyphPixel(PresenceVisualState state, float nx, float ny)
    {
        switch (state)
        {
            case PresenceVisualState.Playing:
                // Distinct gamepad body + D-pad / button cutout silhouette
                bool body = nx >= -0.56f && nx <= 0.56f && ny >= -0.22f && ny <= 0.24f;
                bool leftGrip = MathF.Sqrt(((nx + 0.36f) * (nx + 0.36f)) + ((ny - 0.16f) * (ny - 0.16f))) <= 0.28f;
                bool rightGrip = MathF.Sqrt(((nx - 0.36f) * (nx - 0.36f)) + ((ny - 0.16f) * (ny - 0.16f))) <= 0.28f;
                bool dpadCut = (MathF.Abs(nx + 0.28f) < 0.06f && MathF.Abs(ny) < 0.14f)
                               || (MathF.Abs(ny) < 0.06f && MathF.Abs(nx + 0.28f) < 0.14f);
                bool btnCut = MathF.Sqrt(((nx - 0.30f) * (nx - 0.30f)) + ((ny + 0.02f) * (ny + 0.02f))) < 0.09f;
                return (body || leftGrip || rightGrip) && !dpadCut && !btnCut;

            case PresenceVisualState.Listening:
                // Distinct music note: stem + flag + notehead
                bool head = MathF.Sqrt(((nx + 0.16f) * (nx + 0.16f) * 0.9f) + ((ny - 0.30f) * (ny - 0.30f) * 1.3f)) <= 0.24f;
                bool stem = nx >= -0.02f && nx <= 0.14f && ny >= -0.52f && ny <= 0.30f;
                bool flag = nx >= 0.08f && nx <= 0.48f && ny >= -0.52f && ny <= -0.22f && (ny <= -0.34f + ((nx - 0.08f) * 0.45f));
                return head || stem || flag;

            case PresenceVisualState.YieldedRealGame:
                // Distinct Steam-style diagonal bar + ring dot
                bool ring = MathF.Abs(MathF.Sqrt(((nx - 0.18f) * (nx - 0.18f)) + ((ny + 0.18f) * (ny + 0.18f))) - 0.24f) <= 0.10f;
                bool arm = MathF.Abs((ny - 0.04f) + (nx * 0.95f)) <= 0.12f && nx >= -0.52f && nx <= 0.04f;
                return ring || arm;

            case PresenceVisualState.YieldedToPeer:
                // Distinct swap arrows (top-right arrow & bottom-left arrow)
                bool topShaft = ny >= -0.34f && ny <= -0.16f && nx >= -0.45f && nx <= 0.34f;
                bool topHead = nx >= 0.14f && nx <= 0.50f && MathF.Abs(ny + 0.25f) <= (0.50f - nx) * 0.85f;
                bool botShaft = ny >= 0.16f && ny <= 0.34f && nx >= -0.34f && nx <= 0.45f;
                bool botHead = nx >= -0.50f && nx <= -0.14f && MathF.Abs(ny - 0.25f) <= (nx + 0.50f) * 0.85f;
                return topShaft || topHead || botShaft || botHead;

            case PresenceVisualState.PrivacyPaused:
                // Distinct double vertical pause bars
                bool leftBar = nx >= -0.38f && nx <= -0.12f && ny >= -0.44f && ny <= 0.44f;
                bool rightBar = nx >= 0.12f && nx <= 0.38f && ny >= -0.44f && ny <= 0.44f;
                return leftBar || rightBar;

            case PresenceVisualState.AuthExpired:
                // Distinct bold exclamation mark '!'
                bool bar = MathF.Abs(nx) <= 0.15f && ny >= -0.54f && ny <= 0.12f;
                bool dot = MathF.Sqrt((nx * nx) + ((ny - 0.40f) * (ny - 0.40f))) <= 0.16f;
                return bar || dot;

            default:
                return false;
        }
    }

    private static float Coverage(float value, float threshold, float feather)
    {
        if (value <= threshold - feather)
            return 1f;
        if (value >= threshold + feather)
            return 0f;
        return 1f - ((value - (threshold - feather)) / (2f * feather));
    }

    private static uint PackBgra(byte r, byte g, byte b, byte a)
    {
        // Pre-multiply RGB by alpha for clean Windows taskbar compositing
        uint pmR = (uint)(r * a / 255);
        uint pmG = (uint)(g * a / 255);
        uint pmB = (uint)(b * a / 255);
        return ((uint)a << 24) | (pmR << 16) | (pmG << 8) | pmB;
    }
}
