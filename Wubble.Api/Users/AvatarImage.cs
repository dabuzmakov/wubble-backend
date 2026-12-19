using SkiaSharp;

namespace Wubble.Api.Users;

internal static class AvatarImage
{
    public const int MaxBytes = 5 * 1024 * 1024;

    public static async Task<byte[]?> ReadAsync(IFormFile file, CancellationToken ct)
    {

        if (file.Length == 0 || file.Length > MaxBytes)
        {
            return null;
        }

        await using var buffer = new MemoryStream((int)file.Length);
        await file.CopyToAsync(buffer, ct);
        buffer.Position = 0;
        using var codec = SKCodec.Create(buffer);
        if (codec is null || codec.EncodedFormat is not (SKEncodedImageFormat.Png or SKEncodedImageFormat.Jpeg))
        {
            return null;
        }

        var size = codec.Info.Size;
        if (size.Width is < 1 or > 2048 || size.Height is < 1 or > 2048)
        {
            return null;
        }

        using var bitmap = new SKBitmap(size.Width, size.Height);
        if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) != SKCodecResult.Success)
        {
            return null;
        }

        var scale = Math.Min(1d, 512d / Math.Max(size.Width, size.Height));
        var width = Math.Max(1, (int)Math.Round(size.Width * scale));
        var height = Math.Max(1, (int)Math.Round(size.Height * scale));
        using var thumbnail = bitmap.Resize(new SKImageInfo(width, height), new SKSamplingOptions(SKFilterMode.Linear));
        using var png = thumbnail.Encode(SKEncodedImageFormat.Png, 100);
        return png.ToArray();
    }
}
