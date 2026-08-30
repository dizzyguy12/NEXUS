namespace Nexus.App.Services;

using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using Nexus.Core.Indexing;
using Nexus.Storage;

/// <summary>One visually similar image match.</summary>
public sealed record ImageSimilarityMatch(IndexedFile File, double Similarity);

/// <summary>Options for a local image-similarity scan.</summary>
public sealed record ImageSimilarityOptions(double MinimumSimilarity = 0.82, int MaxCandidates = 5_000, int MaxResults = 50);

/// <summary>Finds visually similar local images without AI.</summary>
public interface IImageSimilarityService
{
    /// <summary>Finds images whose perceptual dHash is close to <paramref name="imagePath"/>.</summary>
    Task<IReadOnlyList<ImageSimilarityMatch>> FindSimilarAsync(
        string imagePath, ImageSimilarityOptions options, CancellationToken cancellationToken = default);
}

/// <summary>
/// Deterministic perceptual-hash image similarity. dHash catches resized/compressed
/// copies and near-identical screenshots; it does not infer semantic concepts.
/// </summary>
public sealed class ImageSimilarityService : IImageSimilarityService
{
    private readonly IIndexStore _index;

    /// <summary>Creates the service.</summary>
    public ImageSimilarityService(IIndexStore index) => _index = index;

    /// <inheritdoc />
    public async Task<IReadOnlyList<ImageSimilarityMatch>> FindSimilarAsync(
        string imagePath, ImageSimilarityOptions options, CancellationToken cancellationToken = default)
    {
        if (!TryComputeDHash(imagePath, out var targetHash))
        {
            return [];
        }

        var candidates = await _index.GetImageFilesAsync(Math.Max(2, options.MaxCandidates), cancellationToken);
        var matches = new List<ImageSimilarityMatch>();
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (candidate.Path.Equals(imagePath, StringComparison.OrdinalIgnoreCase)
                || !TryComputeDHash(candidate.Path, out var candidateHash))
            {
                continue;
            }

            var similarity = 1.0 - (HammingDistance(targetHash, candidateHash) / 64.0);
            if (similarity >= options.MinimumSimilarity)
            {
                matches.Add(new ImageSimilarityMatch(candidate, similarity));
            }
        }

        return matches
            .OrderByDescending(m => m.Similarity)
            .ThenByDescending(m => m.File.ModifiedUtc)
            .Take(Math.Max(1, options.MaxResults))
            .ToList();
    }

    internal static bool TryComputeDHash(string path, out ulong hash)
    {
        hash = 0;
        try
        {
            using var source = new Bitmap(path);
            using var scaled = new Bitmap(9, 8, PixelFormat.Format24bppRgb);
            using (var graphics = Graphics.FromImage(scaled))
            {
                graphics.CompositingQuality = CompositingQuality.HighSpeed;
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                graphics.SmoothingMode = SmoothingMode.None;
                graphics.PixelOffsetMode = PixelOffsetMode.HighSpeed;
                graphics.DrawImage(source, 0, 0, 9, 8);
            }

            var bit = 0;
            for (var y = 0; y < 8; y++)
            {
                for (var x = 0; x < 8; x++)
                {
                    var left = Brightness(scaled.GetPixel(x, y));
                    var right = Brightness(scaled.GetPixel(x + 1, y));
                    if (left > right)
                    {
                        hash |= 1UL << bit;
                    }

                    bit++;
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Runtime.InteropServices.ExternalException)
        {
            return false;
        }
    }

    internal static int HammingDistance(ulong first, ulong second) =>
        System.Numerics.BitOperations.PopCount(first ^ second);

    private static int Brightness(Color color) =>
        (color.R * 299 + color.G * 587 + color.B * 114) / 1000;
}
