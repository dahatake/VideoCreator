#:project ..\..\src\VideoCreator.Core\VideoCreator.Core.csproj
#:property PublishAot=false
#:property JsonSerializerIsReflectionEnabledByDefault=true

using System.Security.Cryptography;
using System.Text;
using VideoCreator;
using VideoCreator.Asr;
using VideoCreator.Media;
using VideoCreator.Models;
using VideoCreator.Storage;

if (args.Length != 1)
    throw new ArgumentException("Usage from repository root: dotnet run --file users-guide\\tools\\seed.cs -- <empty capture directory>");
var root = Directory.GetCurrentDirectory();
var capture = Path.GetFullPath(args[0]);
if (Directory.Exists(capture) && Directory.EnumerateFileSystemEntries(capture).Any())
    throw new InvalidOperationException("The capture directory must be empty; existing data is never overwritten.");
var data = Path.Combine(capture, "data");
var projectDir = Path.Combine(capture, "projects", "guide-demo");
Directory.CreateDirectory(data);
Directory.CreateDirectory(projectDir);
var video = Path.Combine(projectDir, "guide-synthetic.mp4");
var ff = FFmpeg.Locate(start: root);
await ff.RunFfmpegCheckedAsync([
    "-hide_banner", "-loglevel", "error", "-nostdin", "-y",
    "-f", "lavfi", "-i", "testsrc2=s=1280x720:r=30:d=260",
    "-f", "lavfi", "-i", "sine=f=330:d=260,volume=0.3",
    "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-shortest", video
], CancellationToken.None);
var media = await new MediaProbe(ff).ProbeAsync(video);
await using var stream = File.OpenRead(video);
var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream));
using var store = new Store(Path.Combine(data, "videocreator.db"));
var project = new Project { Id = "guide-demo", Name = "操作ガイド用の合成動画", Directory = projectDir };
var asset = new SourceAsset { Id = "guide-asset", ProjectId = project.Id, Path = video, Sha256 = hash, Media = media };
store.Put(Kinds.Project, project.Id, null, project);
store.Put(Kinds.Asset, asset.Id, project.Id, asset);
var original = AzureFastTranscriber.Parse(
    File.ReadAllText(Path.Combine(root, "tests", "VideoCreator.Tests", "Fixtures", "talk_transcript.json")),
    125, "documentation-fixture");
var transcript = original with
{
    Duration = 260,
    Words = [.. original.Words, .. original.Words.Select(w => w with { Id = w.Id + "-repeat", T0 = w.T0 + 130, T1 = w.T1 + 130 })],
    Sentences = [.. original.Sentences, .. original.Sentences.Select(s => s with
    {
        Index = s.Index + original.Sentences.Count, T0 = s.T0 + 130, T1 = s.T1 + 130,
        FirstWord = s.FirstWord + original.Words.Count, LastWord = s.LastWord + original.Words.Count,
    })],
};
var cache = Path.Combine(data, "cache", hash[..16]);
Directory.CreateDirectory(cache);
var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("azure-fast-transcription|")))[..12];
File.WriteAllText(Path.Combine(cache, $"transcript_{key}.json"), Json.Serialize(transcript));
Console.WriteLine($"Seed ready: {capture}");
Console.WriteLine("Synthetic test pattern + sine tone; captions are a fixture, NOT transcription of this tone.");
