using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using SkiaSharp;

namespace GameArtManager.Core
{
    /// <summary>Image download + PNG conversion (webp/jpg/bmp/gif/ico -> PNG, <= maxSide).</summary>
    public static class Imaging
    {
        private static readonly HttpClient Http = new HttpClient();

        // hard cap on untrusted CDN downloads; real SGDB art is far smaller
        private const long MaxDownloadBytes = 20 * 1024 * 1024;

        static Imaging()
        {
            Http.DefaultRequestHeaders.UserAgent.ParseAdd("GameArtManager/1.0");
        }

        public static async Task<byte[]> DownloadAsync(string url)
        {
            using (var resp = await Http.GetAsync(url))
            {
                resp.EnsureSuccessStatusCode();

                // untrusted CDN content: enforce the size cap on the declared length...
                var declared = resp.Content.Headers.ContentLength;
                if (declared.HasValue && declared.Value > MaxDownloadBytes)
                    throw new InvalidDataException("Image too large");

                // ...and on the actual bytes read
                var data = await resp.Content.ReadAsByteArrayAsync();
                if (data.Length > MaxDownloadBytes)
                    throw new InvalidDataException("Image too large");
                return data;
            }
        }

        /// <summary>Decode any Skia-supported image and re-encode as PNG.</summary>
        public static byte[] ConvertToPng(byte[] data, int maxSide = 1024)
        {
            using (var bitmap = SKBitmap.Decode(data))
            {
                if (bitmap == null)
                    throw new InvalidDataException("Unsupported or corrupt image data");

                SKBitmap source;
                using (source = bitmap)
                {
                    var maxDim = Math.Max(bitmap.Width, bitmap.Height);
                    if (maxDim > maxSide)
                    {
                        var scale = (float)maxSide / maxDim;
                        var resized = bitmap.Resize(
                            new SKImageInfo((int)(bitmap.Width * scale), (int)(bitmap.Height * scale)),
                            SKFilterQuality.Medium);
                        if (resized != null) source = resized;
                    }

                    using (var image = SKImage.FromBitmap(source))
                    using (var encoded = image.Encode(SKEncodedImageFormat.Png, 90))
                    using (var stream = new MemoryStream())
                    {
                        encoded.SaveTo(stream);
                        return stream.ToArray();
                    }
                }
            }
        }

        public static async Task<byte[]> DownloadAsPngAsync(string url, int maxSide = 1024)
        {
            return ConvertToPng(await DownloadAsync(url), maxSide);
        }

        /// <summary>Download and normalize into an opaque, full-bleed SQUARE png tile
        /// (see <see cref="ConvertToSquarePng"/>).</summary>
        public static async Task<byte[]> DownloadSquarePngAsync(string url, int maxSide = 1024)
        {
            return ConvertToSquarePng(await DownloadAsync(url), maxSide);
        }

        private const byte OpaqueAlpha = 250;   // "solid" pixel
        private const byte VisibleAlpha = 16;   // anything fainter counts as empty

        /// <summary>
        /// Normalize any art into an opaque, edge-to-edge square tile. The Xbox app
        /// rounds tile corners itself, so the tile must have NO transparency:
        /// - transparent padding around the art is trimmed away;
        /// - art that already fills its box but has baked-in rounded corners is cropped
        ///   inward just past the corner curve, so the corners become real art;
        /// - icons that are just a logo on transparency are centered on a solid
        ///   background contrasting with the logo;
        /// - non-square art (covers, landscape grids) is fit onto a blurred, zoomed copy
        ///   of itself so the Xbox app never stretches it.
        /// </summary>
        public static byte[] ConvertToSquarePng(byte[] data, int maxSide = 1024)
        {
            using (var decoded = SKBitmap.Decode(data))
            {
                if (decoded == null)
                    throw new InvalidDataException("Unsupported or corrupt image data");

                var w = decoded.Width;
                var h = decoded.Height;
                var px = decoded.Pixels; // unpremultiplied BGRA, row-major

                // 1. bounding box of visible content + average colour / opaque share inside it
                int left = w, top = h, right = -1, bottom = -1;
                for (var y = 0; y < h; y++)
                {
                    var row = y * w;
                    for (var x = 0; x < w; x++)
                    {
                        if (px[row + x].Alpha < VisibleAlpha) continue;
                        if (x < left) left = x;
                        if (x > right) right = x;
                        if (y < top) top = y;
                        if (y > bottom) bottom = y;
                    }
                }
                if (right < 0)
                    throw new InvalidDataException("Image is fully transparent");

                double sumR = 0, sumG = 0, sumB = 0, sumA = 0;
                long opaque = 0;
                for (var y = top; y <= bottom; y++)
                {
                    var row = y * w;
                    for (var x = left; x <= right; x++)
                    {
                        var c = px[row + x];
                        if (c.Alpha >= OpaqueAlpha) opaque++;
                        var a = c.Alpha / 255.0;
                        sumR += c.Red * a; sumG += c.Green * a; sumB += c.Blue * a; sumA += a;
                    }
                }
                var avg = sumA > 0
                    ? new SKColor((byte)(sumR / sumA), (byte)(sumG / sumA), (byte)(sumB / sumA))
                    : SKColors.Black;
                var boxW = right - left + 1;
                var boxH = bottom - top + 1;
                var opaqueShare = (double)opaque / ((long)boxW * boxH);

                using (var image = SKImage.FromBitmap(decoded))
                {
                    if (opaqueShare >= 0.85)
                    {
                        // 2a. art fills its box: trim padding + crop past rounded corners
                        var inset = CornerInset(px, w, left, top, right, bottom);
                        var src = new SKRectI(left + inset, top + inset, right + 1 - inset, bottom + 1 - inset);
                        return EncodePng(FullBleedTile(image, src, avg, maxSide));
                    }

                    // 2b. logo/icon on transparency: center it on a solid contrasting background
                    return EncodePng(LogoTile(image, new SKRectI(left, top, right + 1, bottom + 1), avg, maxSide));
                }
            }
        }

        /// <summary>How far to crop inward so no corner keeps transparent pixels: walks each
        /// corner's diagonal until it reaches solid art. Cropping by that distance on every
        /// side clears a circular corner completely (the arc lies outside the cropped box).</summary>
        private static int CornerInset(SKColor[] px, int w, int left, int top, int right, int bottom)
        {
            var limit = Math.Min(right - left, bottom - top) / 4; // never crop away more than a quarter
            var inset = 0;
            foreach (var (cx, cy, dx, dy) in new[]
            {
                (left, top, 1, 1), (right, top, -1, 1), (left, bottom, 1, -1), (right, bottom, -1, -1),
            })
            {
                var k = 0;
                while (k < limit && px[(cy + dy * k) * w + (cx + dx * k)].Alpha < OpaqueAlpha) k++;
                if (k > inset) inset = k;
            }
            return inset == 0 ? 0 : Math.Min(limit, inset + 1); // +1 px for anti-aliased arc edges
        }

        /// <summary>Opaque square from (a crop of) full-bleed art; non-square sources are
        /// fit over a blurred, zoomed copy of themselves.</summary>
        private static SKImage FullBleedTile(SKImage image, SKRectI src, SKColor avg, int maxSide)
        {
            var side = Math.Min(maxSide, Math.Max(src.Width, src.Height));
            using (var surface = SKSurface.Create(new SKImageInfo(side, side, SKColorType.Rgba8888, SKAlphaType.Premul)))
            using (var paint = new SKPaint { FilterQuality = SKFilterQuality.High, IsAntialias = true })
            {
                var canvas = surface.Canvas;
                canvas.Clear(avg); // opaque base: no pixel of the tile can stay transparent

                if (src.Width != src.Height)
                {
                    // background: zoomed-to-fill copy, blurred, so bars read as ambience
                    var fill = (float)side / Math.Min(src.Width, src.Height);
                    var fillW = src.Width * fill;
                    var fillH = src.Height * fill;
                    using (var blur = new SKPaint { FilterQuality = SKFilterQuality.Medium, ImageFilter = SKImageFilter.CreateBlur(side * 0.05f, side * 0.05f) })
                        canvas.DrawImage(image, src, SKRect.Create((side - fillW) / 2f, (side - fillH) / 2f, fillW, fillH), blur);
                }

                // foreground: the art itself, fit fully inside the square
                var fit = (float)side / Math.Max(src.Width, src.Height);
                var fitW = src.Width * fit;
                var fitH = src.Height * fit;
                canvas.DrawImage(image, src, SKRect.Create((side - fitW) / 2f, (side - fitH) / 2f, fitW, fitH), paint);
                return surface.Snapshot();
            }
        }

        /// <summary>Logo-only art centered with a margin on an opaque background whose
        /// brightness contrasts with the logo (tinted by the logo's own colour).</summary>
        private static SKImage LogoTile(SKImage image, SKRectI src, SKColor avg, int maxSide)
        {
            const float coverage = 0.72f; // share of the tile the logo may occupy
            var side = Math.Min(maxSide, Math.Max(256, (int)(Math.Max(src.Width, src.Height) / coverage)));
            var luminance = (0.2126 * avg.Red + 0.7152 * avg.Green + 0.0722 * avg.Blue) / 255.0;
            var background = luminance > 0.55
                ? Blend(avg, new SKColor(0x12, 0x15, 0x1C), 0.85)   // light logo -> dark tile
                : Blend(avg, new SKColor(0xF2, 0xF2, 0xF2), 0.85);  // dark logo -> light tile

            using (var surface = SKSurface.Create(new SKImageInfo(side, side, SKColorType.Rgba8888, SKAlphaType.Premul)))
            using (var paint = new SKPaint { FilterQuality = SKFilterQuality.High, IsAntialias = true })
            {
                var canvas = surface.Canvas;
                canvas.Clear(background);
                var fit = side * coverage / Math.Max(src.Width, src.Height);
                var fitW = src.Width * fit;
                var fitH = src.Height * fit;
                canvas.DrawImage(image, src, SKRect.Create((side - fitW) / 2f, (side - fitH) / 2f, fitW, fitH), paint);
                return surface.Snapshot();
            }
        }

        private static SKColor Blend(SKColor a, SKColor b, double towardB) => new SKColor(
            (byte)(a.Red + (b.Red - a.Red) * towardB),
            (byte)(a.Green + (b.Green - a.Green) * towardB),
            (byte)(a.Blue + (b.Blue - a.Blue) * towardB));

        private static byte[] EncodePng(SKImage tile)
        {
            using (tile)
            using (var encoded = tile.Encode(SKEncodedImageFormat.Png, 90))
            using (var stream = new MemoryStream())
            {
                encoded.SaveTo(stream);
                return stream.ToArray();
            }
        }

        public static byte[] FileToPng(string path, int maxSide = 1024)
        {
            return ConvertToPng(File.ReadAllBytes(path), maxSide);
        }

        /// <summary>PNG-convert a user-picked file. The broker-backed StorageFile
        /// stream is tried first: direct System.IO reads of picked files come back
        /// "Access denied" when broadFileSystemAccess isn't effectively granted
        /// (common on sideloaded machines) or when the picker grant can't be ACL'd
        /// (e.g. exFAT drives) — the WinRT stream always works. Direct path access
        /// stays as the fallback.</summary>
        public static async Task<byte[]> FileToPngAsync(Windows.Storage.StorageFile file, int maxSide = 1024)
        {
            byte[] data;
            try
            {
                using (var stream = await file.OpenReadAsync())
                using (var mem = new MemoryStream())
                {
                    await stream.AsStreamForRead().CopyToAsync(mem);
                    data = mem.ToArray();
                }
            }
            catch (Exception streamEx)
            {
                // stream read failed (should not happen for picker-granted files) —
                // last resort: direct path access; surface BOTH reasons, the path
                // error alone ("Access to the path ... is denied") is misleading
                try
                {
                    return FileToPng(file.Path, maxSide);
                }
                catch (Exception pathEx)
                {
                    throw new UnauthorizedAccessException(
                        $"Could not read '{file.Name}': {streamEx.Message} / {pathEx.Message}", pathEx);
                }
            }
            // conversion errors (unsupported/corrupt image) surface as-is; picked files
            // get the same opaque square-tile treatment as SteamGridDB art
            return ConvertToSquarePng(data, maxSide);
        }
    }
}
