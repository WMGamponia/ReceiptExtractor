using SkiaSharp;

namespace ReceiptExtractor.Api.Extraction;

/// <summary>
/// The photo the model reads: upright, and no bigger than <see cref="MaxSide"/>.
/// Phones often save a photo sideways plus an EXIF tag saying how to turn it. Browsers obey the tag, so the photo
/// looks fine in the app, but Ollama sends the pixels to the model as stored: it read the receipt on its side and
/// dropped decimal points (89286 for 892.86). This turns such photos upright before they're sent.
/// Phone photos are also big (3060x4080): Ollama turns one into ~4000 image tokens, and reading it took about twice as
/// long as the same photo at 1600 px, with no gain in accuracy (eval/RESULTS.md). Same as upright() in eval/try_vision.py.
/// </summary>
public static class PhotoForModel
{
    /// <summary>Longest side, in pixels, of the photo the model sees. Same as MAX_SIDE in eval/try_vision.py.</summary>
    public const int MaxSide = 1600;

    /// <summary>
    /// The photo turned upright and shrunk to <see cref="MaxSide"/>, as a JPEG; the same array if it's already upright
    /// and small enough, or can't be read.
    /// </summary>
    public static byte[] Prepare(byte[] image)
    {
        using var codec = SKCodec.Create(new SKMemoryStream(image));
        if (codec is null)
            return image;
        var size = codec.Info;
        if (codec.EncodedOrigin == SKEncodedOrigin.TopLeft && Math.Max(size.Width, size.Height) <= MaxSide)
            return image;

        var origin = codec.EncodedOrigin;
        using var stored = SKBitmap.Decode(codec);
        if (stored is null)
            return image;

        float w = stored.Width, h = stored.Height;
        // Maps a stored pixel (x, y) to where it goes upright: x' = scaleX*x + skewX*y + transX, y' = skewY*x + scaleY*y + transY.
        var (matrix, turned) = origin switch
        {
            SKEncodedOrigin.TopRight => (new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1), false),     // mirrored
            SKEncodedOrigin.BottomRight => (new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1), false), // upside down
            SKEncodedOrigin.BottomLeft => (new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1), false),   // flipped
            SKEncodedOrigin.LeftTop => (new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1), true),        // mirrored, on its side
            SKEncodedOrigin.RightTop => (new SKMatrix(0, -1, h, 1, 0, 0, 0, 0, 1), true),      // on its side (most phones)
            SKEncodedOrigin.RightBottom => (new SKMatrix(0, -1, h, -1, 0, w, 0, 0, 1), true),  // mirrored, on its other side
            SKEncodedOrigin.LeftBottom => (new SKMatrix(0, 1, 0, -1, 0, w, 0, 0, 1), true),    // on its other side
            _ => (SKMatrix.Identity, false),
        };

        var scale = Math.Min(1f, MaxSide / Math.Max(w, h));
        int outW = (int)Math.Round((turned ? h : w) * scale), outH = (int)Math.Round((turned ? w : h) * scale);
        using var upright = new SKBitmap(outW, outH);
        using (var canvas = new SKCanvas(upright))
        using (var source = SKImage.FromBitmap(stored))
        {
            canvas.Scale(scale);
            canvas.Concat(in matrix);
            // Mipmaps keep small print sharp when shrinking a lot; plain linear filtering would skip pixels.
            canvas.DrawImage(source, 0, 0, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        }

        using var jpeg = upright.Encode(SKEncodedImageFormat.Jpeg, 92);
        return jpeg?.ToArray() ?? image;
    }
}
