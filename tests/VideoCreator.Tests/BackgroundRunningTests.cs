using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32;
using VideoCreator.App;

namespace VideoCreator.Tests;

/// <summary>Running on after the page is closed: detached work, sign-in auto start, the sleep guard and the file log.</summary>
public sealed class BackgroundRunningTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    sealed class Lifetime : IHostApplicationLifetime
    {
        public readonly CancellationTokenSource Stopping = new();
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => Stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => Stopping.Cancel();
    }

    [Fact]
    public async Task Work_outlives_the_request_joins_the_same_key_and_stops_with_the_app()
    {
        var life = new Lifetime();
        var bg = new BackgroundWork(life, NullLogger<BackgroundWork>.Instance);
        var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = bg.Run("k", "preview", "x", "p1", _ => gate.Task);

        using var closedPage = new CancellationTokenSource();
        var waiting = first.WaitAsync(closedPage.Token);
        closedPage.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.True(bg.IsRunning("k"));

        Assert.Same(first, bg.Run("k", "preview", "x", "p1", _ => Task.FromResult(2)));
        var busy = Assert.Throws<BackgroundWork.BusyException>(() => { _ = bg.Run("k", "preview", "x", "p1", _ => Task.FromResult(3), join: false); });
        Assert.Equal("p1", busy.Item.ProjectId);

        gate.SetResult(1);
        Assert.Equal(1, await first);
        var until = DateTime.UtcNow.AddSeconds(5);
        while (bg.IsRunning("k") && DateTime.UtcNow < until) await Task.Delay(10, Ct);
        Assert.Empty(bg.Running);

        var stopped = bg.Run("s", "qa-repair", "y", null, async stop => { await Task.Delay(Timeout.Infinite, stop); return 0; });
        life.StopApplication();
        await bg.StopAsync(Ct);
        Assert.True(stopped.IsCanceled);
    }

    [Fact]
    public void Restart_command_starts_in_the_background_and_keeps_a_separate_content_root()
    {
        Assert.Equal("--background", LaunchArgs.RestartArguments(AppContext.BaseDirectory));
        var source = Path.Combine(Path.GetTempPath(), "vc src", "App");
        Assert.Equal($"--background --contentRoot \"{source}\"", LaunchArgs.RestartArguments(source + Path.DirectorySeparatorChar));
        Assert.Equal(["--port", "1"], LaunchArgs.Strip(["--BACKGROUND", "--port", "--console", "1"]));
        Assert.True(LaunchArgs.Has(["--Background"], LaunchArgs.Background));
        Assert.False(LaunchArgs.IsAppProcess);
        var data = Path.Combine(Path.GetTempPath(), "vc data");
        Assert.Equal($"--background --VideoCreator:DataDir \"{data}\"", LaunchArgs.RestartArguments(AppContext.BaseDirectory, data));
    }

    [Fact]
    public void Background_start_recalls_the_settings_an_interactive_start_had_but_never_secrets()
    {
        var data = Path.Combine(Path.GetTempPath(), "vc-launch-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var captured = BackgroundLaunch.Capture(new Dictionary<string, string>
            {
                ["VideoCreator__Llm__Endpoint"] = "https://x.services.ai.azure.com/",
                ["VideoCreator__Llm__ApiKey"] = "secret",
                ["VideoCreator__Asr__AccessToken"] = "secret",
                ["PATH"] = @"C:\bin",
            });
            BackgroundLaunch.Remember(data, captured);
            Assert.DoesNotContain("secret", File.ReadAllText(Path.Combine(data, BackgroundLaunch.FileName)));
            var config = BackgroundLaunch.Recall(data);
            Assert.Equal("https://x.services.ai.azure.com/", Assert.Single(config, kv => kv.Key == "VideoCreator:Llm:Endpoint").Value);
            Assert.Single(config);
        }
        finally { if (Directory.Exists(data)) Directory.Delete(data, true); }
        Assert.Empty(BackgroundLaunch.Recall(data));
    }

    [Fact]
    public void Auto_start_writes_the_per_user_run_value_and_reads_the_task_manager_switch()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the Run key exists only on Windows");
        var root = @"Software\VideoCreator.Tests\" + Guid.NewGuid().ToString("N");
        var auto = new AutoStart(root + @"\Run", root + @"\Approved", "VideoCreator");
        try
        {
            Assert.Equal(new AutoStartState(true, false, false, null), auto.Get());
            var on = auto.Set(true, "\"C:\\x\\VideoCreator.exe\" --background");
            Assert.True(on is { Enabled: true, Blocked: false });
            Assert.Equal("\"C:\\x\\VideoCreator.exe\" --background", on.Command);

            using (var approved = Registry.CurrentUser.CreateSubKey(root + @"\Approved"))
            {
                approved.SetValue("VideoCreator", new byte[] { 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, RegistryValueKind.Binary);
                Assert.True(auto.Get().Blocked);
                approved.SetValue("VideoCreator", new byte[] { 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, RegistryValueKind.Binary);
                Assert.False(auto.Get().Blocked);
            }
            Assert.Equal(new AutoStartState(true, false, false, null), auto.Set(false, ""));
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(@"Software\VideoCreator.Tests", false); }
    }

    [Fact]
    public async Task Settings_api_turns_the_sign_in_start_on_and_off()
    {
        var root = Path.Combine(Path.GetTempPath(), "vc-bg-" + Guid.NewGuid().ToString("N")[..8]);
        var key = @"Software\VideoCreator.Tests\" + Guid.NewGuid().ToString("N");
        var app = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("VideoCreator:DataDir", Path.Combine(root, "data"));
            b.UseSetting("VideoCreator:ProjectsDir", Path.Combine(root, "projects"));
            b.UseSetting("VideoCreator:OpenBrowser", "false");
            b.UseSetting("VideoCreator:Port", "0");
            b.UseSetting("VideoCreator:Asr:Provider", "none");
            b.UseSetting("VideoCreator:Llm:Provider", "none");
            b.ConfigureServices(s => s.AddSingleton(new AutoStart(key + @"\Run", key + @"\Approved", "VideoCreator")));
        });
        VideoCreator.Storage.Store? store = null;
        try
        {
            using var http = app.CreateClient();
            store = app.Services.GetRequiredService<Runtime>().Store;
            http.DefaultRequestHeaders.Add("X-VideoCreator", "1");
            var before = await http.GetFromJsonAsync<JsonElement>("/api/settings/background", Ct);
            Assert.False(before.GetProperty("autostart").GetProperty("enabled").GetBoolean());
            Assert.EndsWith("logs", before.GetProperty("log_dir").GetString());

            using var on = await http.PutAsJsonAsync("/api/settings/background", new { autostart = true }, Ct);
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(HttpStatusCode.UnprocessableEntity, on.StatusCode);
                return;
            }
            on.EnsureSuccessStatusCode();
            Assert.True((await on.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("autostart").GetProperty("enabled").GetBoolean());
            using (var run = Registry.CurrentUser.OpenSubKey(key + @"\Run"))
                Assert.Contains(" --background", (string)run!.GetValue("VideoCreator")!);

            using var off = await http.PutAsJsonAsync("/api/settings/background", new { autostart = false }, Ct);
            off.EnsureSuccessStatusCode();
            Assert.False((await off.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("autostart").GetProperty("enabled").GetBoolean());
        }
        finally
        {
            // the app holds its log file open until it is disposed, and the store keeps pooled connections to the database
            await app.DisposeAsync();
            store?.Dispose();
            if (OperatingSystem.IsWindows()) Registry.CurrentUser.DeleteSubKeyTree(@"Software\VideoCreator.Tests", false);
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Sleep_guard_is_held_only_while_busy()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "power requests are Windows-only");
        using var guard = new PowerGuard();
        guard.Set(true);
        Assert.True(guard.Active);
        guard.Set(false);
        Assert.False(guard.Active);
        guard.Set(true);
        guard.Dispose();
        Assert.False(guard.Active);
    }

    [Fact]
    public void File_log_appends_to_a_daily_file_and_removes_week_old_ones()
    {
        var data = Path.Combine(Path.GetTempPath(), "vc-log-" + Guid.NewGuid().ToString("N")[..8]);
        var dir = FileLogProvider.LogDirectory(data);
        Directory.CreateDirectory(dir);
        var old = Path.Combine(dir, "app-20000101.log");
        var recent = Path.Combine(dir, "app-20000102.log");
        File.WriteAllText(old, "old");
        File.WriteAllText(recent, "recent");
        File.SetLastWriteTime(old, DateTime.Now.AddDays(-FileLogProvider.KeepDays - 1));
        try
        {
            using (var provider = new FileLogProvider(data))
            {
                provider.CreateLogger("Test").LogWarning("export {Id} resumed", "r1");
                Assert.False(File.Exists(old));
                Assert.True(File.Exists(recent));
            }
            var today = Path.Combine(dir, $"app-{DateTime.Now:yyyyMMdd}.log");
            Assert.Matches(@"^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3} warn Test: export r1 resumed\r?\n$", File.ReadAllText(today));
        }
        finally { Directory.Delete(data, true); }
    }
}
