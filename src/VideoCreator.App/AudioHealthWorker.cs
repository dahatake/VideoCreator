using System.Collections.Concurrent;
using VideoCreator.Audio;
using VideoCreator.Models;
using VideoCreator.Pipeline;
using VideoCreator.Storage;

namespace VideoCreator.App;

/// <summary>
/// The sound check made in the background right after a file is registered (a minute or less for a long recording: one decode, no files written),
/// so the registration request returns at once. Its result is kept on the asset and shown as warnings next to the file: damaged sound is repaired
/// automatically when a video is generated, and the user hears about it (and about any extra preparation) before that.
/// </summary>
public sealed class AudioHealthWorker(Runtime rt, ILogger logger)
{
    readonly ConcurrentDictionary<string, byte> _running = new();

    public bool IsChecking(string assetId) => _running.ContainsKey(assetId);

    public void Start(SourceAsset asset)
    {
        if (asset.Media.AudioChannels == 0 || asset.MeetingRecording || !_running.TryAdd(asset.Id, 0)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var report = await rt.CreateRunner().AudioHealthAsync(asset, rt.Stopping);
                Apply(asset, report);
            }
            catch (OperationCanceledException) when (rt.Stopping.IsCancellationRequested) { }
            catch (Exception ex) when (ex is IOException or Media.FFmpegException or PipelineException or System.Text.Json.JsonException)
            {
                logger.LogWarning("sound check of {File} failed: {Message}", asset.Path, ex.Message);
            }
            finally { _running.TryRemove(asset.Id, out _); }
        });
    }

    /// <summary>Keeps the report on the asset and replaces the earlier sound-check warnings by the current ones.</summary>
    void Apply(SourceAsset asset, AudioHealthReport report) => rt.Store.Atomic(() =>
    {
        if (rt.Store.Get<SourceAsset>(Kinds.Asset, asset.Id) is not { } cur || cur.Sha256 != asset.Sha256) return false;
        var warnings = cur.Warnings.Where(w => !w.StartsWith("E-AUDIO-", StringComparison.Ordinal)).ToList();
        warnings.AddRange(AudioRepair.Warnings(report, rt.AudioRepairer?.SetupNeeded, rt.BalanceChannels));
        rt.Store.Put(Kinds.Asset, cur.Id, cur.ProjectId, cur with { AudioHealth = report, Warnings = warnings });
        return true;
    });
}
