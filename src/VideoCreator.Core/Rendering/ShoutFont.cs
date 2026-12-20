using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;

namespace VideoCreator.Rendering;

/// <summary>
/// The display face of shouted retorts in the variety look (Dela Gothic One, OFL, tools/fonts; docs/IMPLEMENTATION.md §27).
/// libass silently substitutes another font for a missing file or glyph, so the writer switches face only when the file is there
/// and every character of the line is in its character map (read from the file itself, not from a copied table).
/// </summary>
public sealed class ShoutFont
{
    public const string FileName = "DelaGothicOne-Regular.ttf", Family = "Dela Gothic One";

    readonly HashSet<int> codepoints;
    ShoutFont(HashSet<int> codepoints) => this.codepoints = codepoints;

    public int Count => codepoints.Count;

    public bool Covers(string text) => text.EnumerateRunes().All(r => Rune.IsWhiteSpace(r) || codepoints.Contains(r.Value));

    static readonly ConcurrentDictionary<(string Path, long Length, DateTime Written), ShoutFont?> Cache = new();

    /// <summary>The face in <paramref name="fontsDir"/>, or null when the file is missing or unreadable (captions then keep M PLUS 1p).</summary>
    public static ShoutFont? Load(string? fontsDir)
    {
        if (string.IsNullOrEmpty(fontsDir)) return null;
        var file = new FileInfo(Path.Combine(fontsDir, FileName));
        if (!file.Exists) return null;
        return Cache.GetOrAdd((file.FullName, file.Length, file.LastWriteTimeUtc), k =>
        {
            try { var cps = ReadCmap(File.ReadAllBytes(k.Path)); return cps.Count == 0 ? null : new ShoutFont(cps); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException or IndexOutOfRangeException) { return null; }
        });
    }

    /// <summary>Unicode code points mapped to a glyph: the Windows Unicode subtable of the TrueType 'cmap' (format 12, else format 4).</summary>
    public static HashSet<int> ReadCmap(byte[] font)
    {
        ushort U16(int o) => BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(o));
        uint U32(int o) => BinaryPrimitives.ReadUInt32BigEndian(font.AsSpan(o));
        int cmap = -1;
        for (int i = 0, n = U16(4); i < n; i++)
            if (Encoding.ASCII.GetString(font, 12 + 16 * i, 4) == "cmap") cmap = (int)U32(12 + 16 * i + 8);
        var result = new HashSet<int>();
        if (cmap < 0) return result;
        int best = -1, bestFormat = 0;
        for (int i = 0, n = U16(cmap + 2); i < n; i++)
        {
            int rec = cmap + 4 + 8 * i, platform = U16(rec), encoding = U16(rec + 2), sub = cmap + (int)U32(rec + 4), format = U16(sub);
            if (platform == 3 && (encoding == 10 && format == 12 || encoding == 1 && format == 4) && format > bestFormat) { best = sub; bestFormat = format; }
        }
        if (best < 0) return result;
        if (bestFormat == 12)
        {
            for (uint g = 0, groups = U32(best + 12); g < groups; g++)
            {
                int o = best + 16 + 12 * (int)g;
                for (uint c = U32(o), end = U32(o + 4), glyph = U32(o + 8); c <= end; c++, glyph++)
                    if (glyph != 0) result.Add((int)c);
            }
            return result;
        }
        int segs = U16(best + 6) / 2, ends = best + 14, starts = ends + 2 * segs + 2, deltas = starts + 2 * segs, offsets = deltas + 2 * segs;
        for (int i = 0; i < segs; i++)
        {
            int end = U16(ends + 2 * i), start = U16(starts + 2 * i), delta = (short)U16(deltas + 2 * i), ro = U16(offsets + 2 * i);
            for (int c = start; c <= end && c != 0xFFFF; c++)
            {
                int glyph = ro == 0 ? (c + delta) & 0xFFFF : U16(offsets + 2 * i + ro + 2 * (c - start));
                if (ro != 0 && glyph != 0) glyph = (glyph + delta) & 0xFFFF;
                if (glyph != 0) result.Add(c);
            }
        }
        return result;
    }
}
