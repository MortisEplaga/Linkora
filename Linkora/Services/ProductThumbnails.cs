using Linkora.Models;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Linkora.Services;

public static class ProductThumbnails
{
    private const string Prefix = "/img/products/";
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp" };
    private static readonly int[] VariantWidths = { 480, 800, 1200, 1600 };
    private static readonly SemaphoreSlim GenerationLimit = new(2);
    private static string Folder => Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", "img", "products");

    public static string Url(string? original, int width = 480)
    {
        if (string.IsNullOrEmpty(original)) return "/img/no-photo.svg";
        if (!original.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) return original;
        var name = original[Prefix.Length..];
        if (!IsImageName(name)) return original;
        return width == 480
            ? "/product-thumbnail/" + Uri.EscapeDataString(name)
            : "/product-thumbnail/" + Uri.EscapeDataString(name) + "?w=" + width;
    }

    // Builds a srcset attribute value for the standard variant widths.
    public static string Srcset(string? original, IEnumerable<int>? widths = null)
    {
        if (string.IsNullOrEmpty(original) || !original.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) return "";
        var name = original[Prefix.Length..];
        if (!IsImageName(name)) return "";
        return string.Join(", ", (widths ?? VariantWidths).Select(w => $"{Url(original, w)} {w}w"));
    }

    public static List<ProductMedia> CardMedia(Product? product, int max = 6)
    {
        if (product == null || max <= 0) return [];

        var media = (product.Media ?? [])
            .Where(m => !string.IsNullOrWhiteSpace(m.FilePath))
            .OrderBy(m => m.SortOrder)
            .Take(max)
            .ToList();

        if (media.Count == 0 && !string.IsNullOrWhiteSpace(product.AvatarUrl))
            media.Add(new ProductMedia { FilePath = product.AvatarUrl, MediaType = "image" });

        return media;
    }

    private static bool IsImageName(string name) =>
        !string.IsNullOrWhiteSpace(name) && name != "." && name != ".." &&
        name.IndexOfAny(['/', '\\', ':', '?', '#']) < 0 &&
        Extensions.Contains(Path.GetExtension(name));

    private static string VariantPath(string name, int width) => Path.Combine(Folder, "thumbs", $"{name}.{width}.webp");

    private static string LegacyThumbnailPath(string name) => Path.Combine(Folder, "thumbs", name + ".webp");

    public static string? ExistingPath(string name, int width = 480)
    {
        if (!IsImageName(name) || !File.Exists(Path.Combine(Folder, name))) return null;
        var path = VariantPath(name, width);
        if (File.Exists(path)) return path;
        if (width == 480)
        {
            var legacy = LegacyThumbnailPath(name);
            if (File.Exists(legacy)) return legacy;
        }
        return null;
    }

    // Generates all standard variant sizes for the image.
    public static async Task<string?> GenerateAsync(string name, CancellationToken ct = default)
    {
        if (!IsImageName(name)) return null;
        var source = Path.Combine(Folder, name);
        if (!File.Exists(source)) return null;

        var first = await GenerateVariantAsync(name, VariantWidths[0], ct);
        for (int i = 1; i < VariantWidths.Length; i++)
            await GenerateVariantAsync(name, VariantWidths[i], ct);
        return first;
    }

    private static async Task<string?> GenerateVariantAsync(string name, int width, CancellationToken ct)
    {
        var source = Path.Combine(Folder, name);
        var target = VariantPath(name, width);
        if (!File.Exists(source)) return null;
        if (File.Exists(target)) return target;
        await GenerationLimit.WaitAsync(ct);
        try
        {
            if (!File.Exists(source)) return null;
            if (File.Exists(target)) return target;
            ct.ThrowIfCancellationRequested();

            using var codec = SKCodec.Create(source);
            if (codec == null) return null;
            var info = codec.Info;
            if (info.Width <= 0 || info.Height <= 0 || (long)info.Width * info.Height > 40_000_000) return null;
            using var bitmap = SKBitmap.Decode(codec);
            if (bitmap == null) return null;
            ct.ThrowIfCancellationRequested();

            var data = EncodeWebP(bitmap, codec.EncodedOrigin, width, 75);
            if (data == null) return null;

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await using (var stream = File.Create(temp)) await stream.WriteAsync(data, ct);
                ct.ThrowIfCancellationRequested();
                if (!File.Exists(source)) return null;
                File.Move(temp, target, true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            return target;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Could not generate thumbnail for {name} ({width}px): {ex.Message}");
            return null;
        }
        finally { GenerationLimit.Release(); }
    }

    // Re-encodes an image as WebP (quality 80), applying EXIF orientation.
    // Returns null when the image cannot be decoded or encoded.
    public static byte[]? ConvertToWebP(byte[] data, int quality = 80, ILogger? logger = null)
    {
        if (data == null || data.Length == 0)
        {
            logger?.LogWarning("Cannot convert empty image data to WebP");
            return null;
        }

        var encodedOrigin = SKEncodedOrigin.TopLeft;

        // Keep the two decode paths independent. In particular, an exception
        // from SKCodec must not prevent the SKImage fallback from running.
        try
        {
            using var skData = SKData.CreateCopy(data);
            if (skData != null)
            {
                using var codec = SKCodec.Create(skData);
                if (codec != null)
                {
                    encodedOrigin = codec.EncodedOrigin;
                    var info = codec.Info;
                    if (info.Width > 0 && info.Height > 0)
                    {
                        using var bitmap = SKBitmap.Decode(codec);
                        if (bitmap != null)
                        {
                            var converted = EncodeWebP(bitmap, codec.EncodedOrigin, null, quality);
                            if (converted != null) return converted;
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "SkiaSharp codec decoding failed; trying SKImage fallback ({Length} input bytes)", data.Length);
            if (logger == null) Console.Error.WriteLine($"ProductThumbnails codec decoding failed: {ex}");
        }

        try
        {
            // Some images are rejected by SKCodec but can be decoded by
            // SKImage.FromEncodedData (see SkiaSharp issues #1621 / #2429).
            // Reuse the codec's origin when it was available so EXIF
            // orientation is still applied by EncodeWebP.
            using var image = SKImage.FromEncodedData(data);
            if (image != null)
            {
                using var bitmap = SKBitmap.FromImage(image);
                if (bitmap != null)
                {
                    var converted = EncodeWebP(bitmap, encodedOrigin, null, quality);
                    if (converted != null) return converted;
                }

                // Avoid another bitmap allocation if bitmap conversion is the
                // part that failed. This is a last-resort encoding path.
                var convertedImage = EncodeImageAsWebP(image, quality);
                if (convertedImage != null) return convertedImage;
            }
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "SkiaSharp image fallback failed ({Length} input bytes)", data.Length);
            if (logger == null) Console.Error.WriteLine($"ProductThumbnails image fallback failed: {ex}");
        }

        logger?.LogWarning("Could not decode or encode image data as WebP ({Length} input bytes)", data.Length);
        if (logger == null)
            Console.Error.WriteLine($"ProductThumbnails.ConvertToWebP failed: could not decode or encode {data.Length} input bytes");
        return null;
    }

    private static byte[]? EncodeImageAsWebP(SKImage image, int quality)
    {
        if (image == null) return null;
        using var encoded = image.Encode(SKEncodedImageFormat.Webp, quality);
        if (encoded == null) return null;

        using var ms = new MemoryStream();
        encoded.SaveTo(ms);
        return ms.Length > 0 ? ms.ToArray() : null;
    }

    private static byte[]? EncodeWebP(SKBitmap bitmap, SKEncodedOrigin origin, int? maxDimension, int quality)
    {
        var width = bitmap.Width;
        var height = bitmap.Height;
        if (maxDimension.HasValue)
        {
            var scale = Math.Min(1d, maxDimension.Value / Math.Max(width, height));
            width = Math.Max(1, (int)Math.Round(width * scale));
            height = Math.Max(1, (int)Math.Round(height * scale));
        }

        // Avoid a canvas and an additional bitmap when no transform is needed.
        // Besides being cheaper, this keeps the full-size conversion path
        // independent of SKCanvas on minimal Linux installations.
        if (maxDimension is null && origin == SKEncodedOrigin.TopLeft)
        {
            using var image = SKImage.FromBitmap(bitmap);
            var direct = EncodeImageAsWebP(image, quality);
            if (direct != null) return direct;
        }

        var swapped = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
                      or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        using var canvasBitmap = new SKBitmap(swapped ? height : width, swapped ? width : height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(canvasBitmap))
        using (var image = SKImage.FromBitmap(bitmap))
        {
            canvas.Clear(SKColors.Transparent);
            var transform = Orientation(origin, width, height);
            canvas.SetMatrix(in transform);
            canvas.DrawImage(image, new SKRect(0, 0, width, height), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            canvas.Flush();
        }

        using var outputImage = SKImage.FromBitmap(canvasBitmap);
        return EncodeImageAsWebP(outputImage, quality);
    }

    private static SKMatrix Orientation(SKEncodedOrigin origin, int width, int height) => origin switch
    {
        SKEncodedOrigin.TopRight => new(-1, 0, width, 0, 1, 0, 0, 0, 1),
        SKEncodedOrigin.BottomRight => new(-1, 0, width, 0, -1, height, 0, 0, 1),
        SKEncodedOrigin.BottomLeft => new(1, 0, 0, 0, -1, height, 0, 0, 1),
        SKEncodedOrigin.LeftTop => new(0, 1, 0, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightTop => new(0, -1, height, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightBottom => new(0, -1, height, -1, 0, width, 0, 0, 1),
        SKEncodedOrigin.LeftBottom => new(0, 1, 0, -1, 0, width, 0, 0, 1),
        _ => SKMatrix.Identity
    };

    public static void Delete(string? original)
    {
        if (string.IsNullOrEmpty(original) || !original.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) return;
        var name = original[Prefix.Length..];
        if (!IsImageName(name)) return;
        foreach (var width in VariantWidths)
        {
            var path = VariantPath(name, width);
            if (File.Exists(path)) File.Delete(path);
        }
        var legacy = LegacyThumbnailPath(name);
        if (File.Exists(legacy)) File.Delete(legacy);
    }
}
