namespace Zipper.RoundTrip;

/// <summary>
/// Geometry for the top-left Round-Trip Identity QR on a 300 DPI page.
/// Target size is about 0.82 inch including the quiet zone.
/// </summary>
internal static class RoundTripQrLayout
{
    internal const int OriginX = 75;
    internal const int OriginY = 75;
    internal const int QuietZone = 4;
    internal const int Dpi = TiffRenderer.DefaultDpi;
    internal const int TargetPixels = (82 * Dpi) / 100;

    internal static int ModulePixels(int versionSize)
    {
        int modules = versionSize + (2 * QuietZone);
        return Math.Max(1, TargetPixels / modules);
    }

    internal static int PixelSize(int versionSize) => (versionSize + (2 * QuietZone)) * ModulePixels(versionSize);

    internal static bool[,] Sample(byte[] raster, int width, int height, int versionSize)
    {
        int bytesPerRow = (width + 7) / 8;
        int modulePx = ModulePixels(versionSize);
        var modules = new bool[versionSize, versionSize];
        for (int y = 0; y < versionSize; y++)
        {
            for (int x = 0; x < versionSize; x++)
            {
                int px = OriginX + ((x + QuietZone) * modulePx) + (modulePx / 2);
                int py = OriginY + ((y + QuietZone) * modulePx) + (modulePx / 2);
                if (px < 0 || py < 0 || px >= width || py >= height)
                {
                    continue;
                }

                byte packed = raster[(py * bytesPerRow) + (px >> 3)];
                modules[y, x] = ((packed >> (7 - (px & 7))) & 1) != 0;
            }
        }

        return modules;
    }
}
