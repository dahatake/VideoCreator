using VideoCreator.Models;

namespace VideoCreator.App;

/// <summary>Free-space checks made before work is admitted (NFR-PERF-06, E-DISK-SPACE): a run that would fill the drive is refused up front
/// instead of failing midway and leaving partial files behind.</summary>
public static class DiskSpace
{
    /// <summary>Headroom kept free on every drive the work writes to.</summary>
    public const long Reserve = 1L << 30;
    /// <summary>Upper bound of the encoded export bit rate (20 Mbps), used to estimate the size of an export from its length.</summary>
    const double ExportBytesPerSecond = 20_000_000 / 8.0;
    /// <summary>Inserts (opening, cards, closing) are not on the body timeline; this allowance covers them.</summary>
    const double InsertAllowanceSeconds = 60;

    /// <summary>Free bytes on the drive holding <paramref name="path"/>; null when the drive cannot be read (the check is then skipped).</summary>
    public static long? Free(string path)
    {
        try { return Path.GetPathRoot(Path.GetFullPath(path)) is { Length: > 0 } root ? new DriveInfo(root).AvailableFreeSpace : null; }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { return null; }
    }

    /// <summary>Working space of a generation: up to 1.5× the size of its source files plus the reserve, in the data folder (proxies, audio, analysis caches).</summary>
    public static long GenerationNeed(IEnumerable<SourceAsset> assets)
    {
        long input = 0;
        foreach (var a in assets)
            try { input += new FileInfo(a.Path).Length; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        return (long)(input * 1.5) + Reserve;
    }

    /// <summary>Space of one export: the encoded video (bounded by its length) plus the reserve, in the project folder.</summary>
    public static long ExportNeed(EditPlan plan)
    {
        double seconds = InsertAllowanceSeconds;
        foreach (var c in plan.Timeline) seconds += Math.Max(0, c.SrcOut - c.SrcIn) / (c.Speed > 0 ? c.Speed : 1);
        return (long)(seconds * ExportBytesPerSecond) + Reserve;
    }

    public static string Size(long bytes) => bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GB" : $"{Math.Max(1, bytes >> 20)} MB";
}
