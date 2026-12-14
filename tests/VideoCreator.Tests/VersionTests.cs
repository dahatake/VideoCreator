using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using VideoCreator.App;
using VideoCreator.Models;
using VideoCreator.Storage;

namespace VideoCreator.Tests;

public sealed class VersionTests
{
    [Fact]
    public void Web_root_is_found_from_build_output_and_prefers_published_assets()
    {
        var root = Path.Combine(Path.GetTempPath(), "vc-webroot-" + Guid.NewGuid().ToString("N"));
        var output = Path.Combine(root, "bin", "Release", "net10.0-windows");
        var sourceWebRoot = Path.Combine(root, "wwwroot");
        var publishedWebRoot = Path.Combine(output, "wwwroot");
        try
        {
            Directory.CreateDirectory(output);
            Assert.Null(Runtime.FindUp("wwwroot", output));
            Directory.CreateDirectory(sourceWebRoot);
            Assert.Equal(sourceWebRoot, Runtime.FindUp("wwwroot", output));
            Directory.CreateDirectory(publishedWebRoot);
            Assert.Equal(publishedWebRoot, Runtime.FindUp("wwwroot", output));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Assemblies_share_the_central_version_and_file_metadata()
    {
        var props = XDocument.Load(Path.Combine(Fixtures.RepoRoot, "Directory.Build.props"));
        var prefix = Assert.Single(props.Descendants("VersionPrefix")).Value;
        Assert.Matches(@"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$", prefix);
        Assert.Matches($"^{System.Text.RegularExpressions.Regex.Escape(prefix)}(-[0-9A-Za-z.-]+)?$", AppVersion.Version);
        Assert.Equal(AppVersion.InformationalVersion.Split('+', 2)[0], AppVersion.Version);

        foreach (var assembly in new[] { typeof(AppVersion).Assembly, typeof(Project).Assembly })
        {
            var info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
            Assert.NotNull(info);
            Assert.Equal(AppVersion.InformationalVersion, info.InformationalVersion);
            Assert.Equal(new Version(prefix + ".0"), assembly.GetName().Version);
            var file = FileVersionInfo.GetVersionInfo(assembly.Location);
            Assert.Equal(prefix + ".0", file.FileVersion);
            Assert.Equal(AppVersion.InformationalVersion, file.ProductVersion);
        }
    }

    [Fact]
    public async Task Health_reports_the_running_build_version_without_changing_existing_fields()
    {
        var root = Path.Combine(Path.GetTempPath(), "vc-version-" + Guid.NewGuid().ToString("N"));
        Store? store = null;
        try
        {
            await using var app = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            {
                b.UseSetting("VideoCreator:DataDir", Path.Combine(root, "data"));
                b.UseSetting("VideoCreator:ProjectsDir", Path.Combine(root, "projects"));
                b.UseSetting("VideoCreator:OpenBrowser", "false");
                b.UseSetting("VideoCreator:LocalOnly", "true");
                b.UseSetting("VideoCreator:Asr:Provider", "none");
            });
            using var http = app.CreateClient(new() { BaseAddress = new Uri("http://127.0.0.1") });
            store = app.Services.GetRequiredService<Runtime>().Store;
            var health = await http.GetFromJsonAsync<JsonElement>("/api/health", TestContext.Current.CancellationToken);
            Assert.Equal(AppVersion.Version, health.GetProperty("version").GetString());
            Assert.Equal(AppVersion.InformationalVersion, health.GetProperty("informational_version").GetString());
            Assert.NotEmpty(health.GetProperty("ffmpeg").GetString()!);
            Assert.Equal(JsonValueKind.Array, health.GetProperty("missing_filters").ValueKind);
            Assert.True(health.GetProperty("presets").GetInt32() > 0);
        }
        finally
        {
            store?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Kestrel_uses_an_alternate_loopback_port_only_when_the_requested_port_is_occupied(bool occupied)
    {
        var root = Path.Combine(Path.GetTempPath(), "vc-port-" + Guid.NewGuid().ToString("N"));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        if (!occupied)
            listener.Stop();

        Store? store = null;
        try
        {
            await using var factory = new WebApplicationFactory<Program>();
            await using var app = factory.WithWebHostBuilder(b =>
            {
                b.UseSetting("VideoCreator:Port", port.ToString(System.Globalization.CultureInfo.InvariantCulture));
                b.UseSetting("VideoCreator:AllowPortFallback", "true");
                b.UseSetting("VideoCreator:DataDir", Path.Combine(root, "data"));
                b.UseSetting("VideoCreator:ProjectsDir", Path.Combine(root, "projects"));
                b.UseSetting("VideoCreator:OpenBrowser", "false");
                b.UseSetting("VideoCreator:LocalOnly", "true");
                b.UseSetting("VideoCreator:Asr:Provider", "none");
            });
            app.UseKestrel();
            using var http = app.CreateClient();
            store = app.Services.GetRequiredService<Runtime>().Store;
            var address = http.BaseAddress;
            Assert.NotNull(address);
            Assert.Equal("127.0.0.1", address.Host);
            Assert.Equal(!occupied, address.Port == port);
            var health = await http.GetFromJsonAsync<JsonElement>("/api/health", TestContext.Current.CancellationToken);
            Assert.Equal(AppVersion.Version, health.GetProperty("version").GetString());
        }
        finally
        {
            store?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task A_second_start_on_the_same_data_folder_finds_the_running_app_instead_of_sharing_its_database()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "vc-single-" + Guid.NewGuid().ToString("N"));
        var data = Path.Combine(root, "data");
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        Store? store = null;
        try
        {
            await using (var factory = new WebApplicationFactory<Program>())
            await using (var app = factory.WithWebHostBuilder(b =>
            {
                b.UseSetting("VideoCreator:Port", "0");
                b.UseSetting("VideoCreator:DataDir", data);
                b.UseSetting("VideoCreator:ProjectsDir", Path.Combine(root, "projects"));
                b.UseSetting("VideoCreator:OpenBrowser", "false");
                b.UseSetting("VideoCreator:LocalOnly", "true");
                b.UseSetting("VideoCreator:Asr:Provider", "none");
            }))
            {
                app.UseKestrel();
                using var client = app.CreateClient();
                store = app.Services.GetRequiredService<Runtime>().Store;
                Assert.Null(SingleInstance.TryAcquire(data));
                var running = await SingleInstance.RunningUrlAsync(data, http, ct);
                Assert.Equal(client.BaseAddress!.GetLeftPart(UriPartial.Authority) + "/", running);
                // the test host must not put a tray icon (and its first-run balloon) on the desktop
                for (var i = 0; i < 10 && !File.Exists(Path.Combine(data, "tray-tip-shown")); i++) await Task.Delay(100, ct);
                Assert.False(File.Exists(Path.Combine(data, "tray-tip-shown")));
            }
            // stopping the app releases the folder for the next start
            using (var next = SingleInstance.TryAcquire(data))
            {
                Assert.NotNull(next);
                Assert.Null(await SingleInstance.RunningUrlAsync(data, http, ct));
                // the published URL is only followed to a loopback VideoCreator
                next.Publish("http://example.com/");
                Assert.Null(await SingleInstance.RunningUrlAsync(data, http, ct));
            }
        }
        finally
        {
            store?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}