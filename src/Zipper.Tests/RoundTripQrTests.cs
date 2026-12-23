using Xunit;
using Zipper.RoundTrip;

namespace Zipper.Tests;

public class RoundTripQrTests
{
    [Theory]
    [InlineData("HELLO WORLD")]
    [InlineData("ZPR1/42/100/20/30/R00000001/I/001")]
    [InlineData("ZPR1/42/100000/20/30/C00000012/N/000")]
    public void Encode_ThenDecode_ReturnsPayload(string payload)
    {
        var modules = QrEncoder.Encode(payload);
        Assert.True(QrEncoder.TryDecode(modules, out var decoded));
        Assert.Equal(payload, decoded);
    }

    [Fact]
    public void CreatePageRaster_WithIdentity_DecodesQrAndKeepsBatesBand()
    {
        const string payload = "ZPR1/42/100/20/30/R00000001/I/001";
        var raster = TiffRenderer.CreatePageRaster("PROD00000001", TiffRenderer.DefaultWidth, TiffRenderer.DefaultHeight, payload);
        int versionSize = QrEncoder.Size(QrEncoder.ChooseVersion(payload.Length));
        var sampled = RoundTripQrLayout.Sample(raster, TiffRenderer.DefaultWidth, TiffRenderer.DefaultHeight, versionSize);
        Assert.True(QrEncoder.TryDecode(sampled, out var decoded));
        Assert.Equal(payload, decoded);

        int bytesPerRow = (TiffRenderer.DefaultWidth + 7) / 8;
        bool bottomInk = false;
        for (int y = TiffRenderer.DefaultHeight - 300; y < TiffRenderer.DefaultHeight; y++)
        {
            for (int x = 0; x < bytesPerRow; x++)
            {
                bottomInk |= raster[(y * bytesPerRow) + x] != 0;
            }
        }

        Assert.True(bottomInk);

        int qrPixels = RoundTripQrLayout.PixelSize(versionSize);
        int captionY = RoundTripQrLayout.OriginY + qrPixels + 8;
        bool captionInk = false;
        for (int y = captionY; y < captionY + 20 && y < TiffRenderer.DefaultHeight; y++)
        {
            for (int x = 0; x < bytesPerRow; x++)
            {
                captionInk |= raster[(y * bytesPerRow) + x] != 0;
            }
        }

        Assert.True(captionInk);
    }

    [Fact]
    public void GeneratePage_WithIdentity_EmitsRealisticTiffWithoutRealismFlag()
    {
        const string payload = "ZPR1/7/10/0/0/R00000003/I/001";
        var page = TiffMultiPageGenerator.GeneratePage("ABC00000003", 1, 1, tiffConfig: null, payload);
        Assert.True(page.Length > 1000);
        Assert.Equal((byte)'I', page[0]);
        Assert.Equal((byte)'I', page[1]);
    }
}
