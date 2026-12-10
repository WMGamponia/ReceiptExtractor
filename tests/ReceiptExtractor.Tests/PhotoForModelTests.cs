using SkiaSharp;
using ReceiptExtractor.Api.Extraction;

namespace ReceiptExtractor.Tests;

/// <summary>
/// The photo the model reads: upright and at most PhotoForModel.MaxSide on its longest side.
/// Phones save photos sideways with an EXIF "rotate me" tag. Browsers obey it; Ollama doesn't, so the model read
/// the receipt on its side and dropped decimal points (89286 for 892.86). The fixtures are 40x20 with the left half
/// black; sideways-exif6.jpg also carries orientation 6 (turn 90° clockwise), so upright it's 20x40, black on top.
/// </summary>
public sealed class PhotoForModelTests
{
    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    [Fact]
    public void Turns_a_sideways_phone_photo_upright()
    {
        var upright = PhotoForModel.Prepare(Fixture("sideways-exif6.jpg"));

        using var bitmap = SKBitmap.Decode(upright);
        Assert.Equal(20, bitmap.Width);
        Assert.Equal(40, bitmap.Height);
        Assert.True(bitmap.GetPixel(10, 5).Red < 50, "top should be black");
        Assert.True(bitmap.GetPixel(10, 35).Red > 200, "bottom should be white");
    }

    [Fact]
    public void Leaves_an_upright_photo_as_it_is()
    {
        var photo = Fixture("upright.jpg");

        Assert.Same(photo, PhotoForModel.Prepare(photo));
    }

    [Fact]
    public void Leaves_bytes_it_cannot_read_as_they_are()
    {
        byte[] notAnImage = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3];

        Assert.Same(notAnImage, PhotoForModel.Prepare(notAnImage));
    }

    [Theory]
    [InlineData(3060, 4080, 1200, 1600)] // a phone photo, portrait
    [InlineData(4080, 3060, 1600, 1200)] // landscape
    [InlineData(2000, 1000, 1600, 800)]
    public void Shrinks_a_big_photo_to_MaxSide_keeping_its_shape(int width, int height, int wantWidth, int wantHeight)
    {
        var shrunk = PhotoForModel.Prepare(Jpeg(width, height));

        using var bitmap = SKBitmap.Decode(shrunk);
        Assert.Equal(1600, PhotoForModel.MaxSide);
        Assert.Equal(wantWidth, bitmap.Width);
        Assert.Equal(wantHeight, bitmap.Height);
    }

    [Fact]
    public void Leaves_a_photo_at_MaxSide_as_it_is()
    {
        var photo = Jpeg(1200, 1600);

        Assert.Same(photo, PhotoForModel.Prepare(photo));
    }

    private static byte[] Jpeg(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.White);
        using var data = bitmap.Encode(SKEncodedImageFormat.Jpeg, 80);
        return data.ToArray();
    }
}
