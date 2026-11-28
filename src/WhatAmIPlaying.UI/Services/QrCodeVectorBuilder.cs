namespace WhatAmIPlaying.UI.Services;

using Avalonia;
using Avalonia.Media;
using Net.Codecrete.QrCodeGenerator;

/// <summary>
/// Deterministic, zero-reflection vector QR code builder backed by Net.Codecrete.QrCodeGenerator.
/// Merges contiguous dark modules per row into closed axis-aligned rectangles so Avalonia renders
/// razor-sharp vector QR codes without intermediate SVG string parsing.
/// </summary>
public static class QrCodeVectorBuilder
{
    public readonly record struct QrModuleRun(int X, int Y, int Width);

    public sealed record QrVectorData(int Size, IReadOnlyList<QrModuleRun> Runs);

    /// <summary>
    /// Encodes <paramref name="content"/> at ECC Medium and computes horizontal run-length dark module spans.
    /// Pure managed data with zero Avalonia platform dependency (safe for headless cross-platform unit tests).
    /// </summary>
    public static QrVectorData BuildRuns(string content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(content);

        QrCode qr = QrCode.EncodeText(content, QrCode.Ecc.Medium);
        int size = qr.Size;
        var runs = new List<QrModuleRun>(size * 4);

        for (int y = 0; y < size; y++)
        {
            int x = 0;
            while (x < size)
            {
                if (!qr.GetModule(x, y))
                {
                    x++;
                    continue;
                }

                int start = x;
                while (x < size && qr.GetModule(x, y))
                    x++;

                runs.Add(new QrModuleRun(start, y, x - start));
            }
        }

        return new QrVectorData(size, runs);
    }

    /// <summary>
    /// Builds a crisp Avalonia <see cref="StreamGeometry"/> with exact integer bounds (0, 0, Size, Size).
    /// </summary>
    public static Geometry BuildGeometry(string content)
    {
        QrVectorData data = BuildRuns(content);
        var geometry = new StreamGeometry();

        using (StreamGeometryContext ctx = geometry.Open())
        {
            foreach (QrModuleRun run in data.Runs)
            {
                double x0 = run.X;
                double y0 = run.Y;
                double x1 = run.X + run.Width;
                double y1 = run.Y + 1;

                ctx.BeginFigure(new Point(x0, y0), isFilled: true);
                ctx.LineTo(new Point(x1, y0));
                ctx.LineTo(new Point(x1, y1));
                ctx.LineTo(new Point(x0, y1));
                ctx.EndFigure(isClosed: true);
            }
        }

        return geometry;
    }
}
