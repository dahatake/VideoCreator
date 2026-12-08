using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.Configuration.Json;
using VideoCreator.App;
using VideoCreator.Audio;
using VideoCreator.Media;
using VideoCreator.Pipeline;

var prepareAudio = args.Contains("--prepare-audio", StringComparer.OrdinalIgnoreCase);
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args.Where(a => !a.Equals("--prepare-audio", StringComparison.OrdinalIgnoreCase)).ToArray(),
    // Published content (including a self-extracted bundle) must not depend on the caller's working directory.
    ContentRootPath = Directory.Exists(Path.Combine(AppContext.BaseDirectory, "wwwroot")) ? AppContext.BaseDirectory : null,
});
// A single-file build runs from its extraction folder, so the user's own settings live next to the executable:
// they override the bundled appsettings.json, and environment variables / command-line arguments still override them.
var userSettings = Path.GetDirectoryName(Environment.ProcessPath) is { } exeDir
    && Path.GetFullPath(builder.Environment.ContentRootPath).TrimEnd(Path.DirectorySeparatorChar) == Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar)
    && !string.Equals(Path.GetFullPath(exeDir).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)
    ? Path.Combine(exeDir, "appsettings.json") : null;
if (userSettings != null)
{
    var sources = builder.Configuration.Sources;
    var after = sources.Select((s, i) => s is JsonConfigurationSource ? i + 1 : 0).DefaultIfEmpty(0).Max();
    var json = new JsonConfigurationSource { Path = userSettings, Optional = true, ReloadOnChange = false };
    json.ResolveFileProvider();
    sources.Insert(after, json);
}
var options = builder.Configuration.GetSection(AppOptions.Section).Get<AppOptions>() ?? new AppOptions();
builder.Services.AddSingleton(options);

var instance = SingleInstance.TryAcquire(options.ResolvedDataDir);
if (prepareAudio)
{
    if (instance == null)
    {
        Console.Error.WriteLine("Stop VideoCreator before preparing audio repair for the same data folder.");
        Environment.ExitCode = 1;
        return;
    }
    using (instance)
    {
        try
        {
            options.AudioRepair.AutoSetup = true;
            var ff = FFmpeg.Locate(options.FfmpegBin, options.FontsDir, AppContext.BaseDirectory);
            var repairer = new PythonAudioRepairer(ff, options.AudioRepair, Path.Combine(options.ResolvedDataDir, "audio-repair"),
                Runtime.FindUp("audio-repair"), Console.WriteLine);
            await repairer.EnsureReadyAsync(null, CancellationToken.None);
            Console.WriteLine("Audio repair is ready.");
        }
        // Any failure (including an HttpClient timeout, which surfaces as TaskCanceledException) is reported as a
        // one-line message with exit code 1, so setup.ps1 / get-audio-repair.ps1 show FAIL instead of a crash.
        catch (Exception ex)
        {
            var reason = ex is OperationCanceledException ? "a download timed out. Check the network and run it again." : ex.Message;
            Console.Error.WriteLine("Audio repair setup failed: " + reason);
            Environment.ExitCode = 1;
        }
    }
    return;
}
if (instance == null)
{
    using var probe = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
    var running = await SingleInstance.RunningUrlAsync(options.ResolvedDataDir, probe);
    if (running == null)
    {
        Console.Error.WriteLine($"Another VideoCreator is using the data folder {options.ResolvedDataDir}. Close it, or start with a different VideoCreator:DataDir.");
        Environment.ExitCode = 1;
        return;
    }
    Console.WriteLine($"VideoCreator is already running at {running} (data folder {options.ResolvedDataDir}). Opening it instead of starting a second copy.");
    if (options.OpenBrowser && (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()))
    {
        try { using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(running) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { Console.WriteLine($"Open {running} in your web browser."); }
    }
    return;
}

// NFR-SEC-01: loopback only. No authentication by design (single local user).
var endpoint = new IPEndPoint(IPAddress.Loopback, options.Port);
builder.WebHost.ConfigureKestrel(k =>
{
    k.Listen(endpoint);
    k.Limits.MaxRequestBodySize = 64 * 1024 * 1024;   // the upload endpoint lifts this per request
});
var usedFallbackPort = false;
if (options.AllowPortFallback && endpoint.Port != 0)
{
    builder.Services.Configure<SocketTransportOptions>(transport =>
    {
        var bind = transport.CreateBoundListenSocket;
        transport.CreateBoundListenSocket = address =>
        {
            if (!ReferenceEquals(address, endpoint))
                return bind(address);

            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                socket.Bind(endpoint);
                return socket;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                socket.Dispose();
                // Bind the actual listening socket to port 0: no probe-and-release race.
                var fallback = bind(new IPEndPoint(IPAddress.Loopback, 0));
                usedFallbackPort = true;
                return fallback;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        };
    });
}
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = VideoCreator.Json.Options.PropertyNamingPolicy;
    foreach (var c in VideoCreator.Json.Options.Converters) o.SerializerOptions.Converters.Add(c);
});
builder.Services.AddSingleton<Runtime>();
builder.Services.AddSingleton<JobEvents>();
builder.Services.AddSingleton<BrandKitWorker>();
builder.Services.AddSingleton<IFolderPicker, FolderPicker>();
builder.Services.AddSingleton<SceneCardService>();
builder.Services.AddSingleton<ProjectsLocation>();
builder.Services.AddSingleton<ProjectSnapshots>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ProjectSnapshots>());
builder.Services.AddSingleton<RemoveFolder>(ProjectDeletion.SendToRecycleBin);
builder.Services.AddSingleton(sp => new JobQueue(sp.GetRequiredService<Runtime>().Store, () => sp.GetRequiredService<Runtime>().CreateRunner(), sp.GetRequiredService<JobEvents>(), sp.GetRequiredService<ILogger<JobQueue>>()));
builder.Services.AddHostedService(sp => sp.GetRequiredService<JobQueue>());

var app = builder.Build();
app.Lifetime.ApplicationStopped.Register(instance.Dispose);

// Never show stack traces: bad requests and unexpected errors become the same JSON error shape as the API.
app.UseExceptionHandler(e => e.Run(async ctx =>
{
    var ex = ctx.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Error;
    var bad = ex is BadHttpRequestException;
    ctx.Response.StatusCode = bad ? 400 : 500;
    await ctx.Response.WriteAsJsonAsync(new { error = new { code = bad ? "E-VALIDATION" : "E-INTERNAL", message = bad ? "リクエストの形式が正しくありません" : "予期しないエラーが発生しました" } });
}));

// DNS-rebinding protection + CSRF guard for an unauthenticated localhost API:
// only loopback Host headers, and state-changing requests must carry a custom header (forces a CORS preflight cross-site).
app.Use(async (ctx, next) =>
{
    var host = ctx.Request.Host.Host;
    if (host is not ("127.0.0.1" or "localhost" or "[::1]")) { ctx.Response.StatusCode = 421; await ctx.Response.WriteAsync("Misdirected request"); return; }
    if (ctx.Request.Path.StartsWithSegments("/api") && !HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method)
        && ctx.Request.Headers["X-VideoCreator"] != "1")
    {
        ctx.Response.StatusCode = 403;
        await ctx.Response.WriteAsJsonAsync(new { error = new { code = "E-CSRF", message = "X-VideoCreator: 1 ヘッダーのない変更リクエストは受け付けません" } });
        return;
    }
    // while the projects folder is being moved, nothing else may write into it (the move itself already holds the lock)
    if (ctx.Request.Path.StartsWithSegments("/api") && !HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method)
        && !ctx.Request.Path.StartsWithSegments("/api/settings/projects-dir") && ctx.RequestServices.GetRequiredService<ProjectsLocation>().IsMoving)
    {
        ctx.Response.StatusCode = 409;
        await ctx.Response.WriteAsJsonAsync(new { error = new { code = "E-PROJECTS-MOVING", message = "プロジェクトの保存先を移動しています。完了してからもう一度お試しください" } });
        return;
    }
    ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
    ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
    ctx.Response.Headers["Content-Security-Policy"] = "default-src 'self'; img-src 'self' data:; media-src 'self' blob:; style-src 'self' 'unsafe-inline'; script-src 'self'; connect-src 'self'; frame-ancestors 'none'";
    await next();
});
// Errors ASP.NET Core answers without a body (a malformed JSON body in production, an unknown route or method) get the API's JSON error shape too.
app.UseStatusCodePages(async status =>
{
    var http = status.HttpContext;
    if (!http.Request.Path.StartsWithSegments("/api")) return;
    var (code, message) = http.Response.StatusCode switch
    {
        400 => ("E-VALIDATION", "リクエストの形式が正しくありません"),
        404 => ("E-NOT-FOUND", "この API はありません"),
        405 => ("E-METHOD", "この API はこの操作（HTTP メソッド）に対応していません"),
        415 => ("E-VALIDATION", "Content-Type: application/json で送信してください"),
        var other => ("E-HTTP", $"HTTP {other}"),
    };
    await http.Response.WriteAsJsonAsync(new { error = new { code, message } });
});
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        if (Path.GetExtension(ctx.File.Name) is ".html" or ".js" or ".css")
            ctx.Context.Response.Headers.CacheControl = "no-cache";
    },
});
Api.Map(app);

_ = app.Services.GetRequiredService<Runtime>();   // fail fast on missing ffmpeg/presets
{
    var rt = app.Services.GetRequiredService<Runtime>();
    var n = RenderMaintenance.RemoveDuplicateFinals(rt.Store, rt.Options.ResolvedDataDir);
    if (n > 0) app.Logger.LogInformation("removed {Count} duplicate export records", n);
    var pending = RenderMaintenance.MarkLegacyPreviewChecksPending(rt.Store);
    if (pending > 0) app.Logger.LogInformation("marked final-only checks pending in {Count} legacy preview records", pending);
    app.Services.GetRequiredService<ProjectsLocation>().Recover();
    app.Services.GetRequiredService<ProjectSnapshots>().Restore();
}
app.Lifetime.ApplicationStarted.Register(() =>
{
    var address = app.Urls.FirstOrDefault(address => address.StartsWith("http://127.0.0.1:", StringComparison.Ordinal));
    if (address is null)
        return;
    var url = address.TrimEnd('/') + "/";
    instance.Publish(url);
    if (usedFallbackPort)
        app.Logger.LogWarning("Port {Port} is already in use; using {Url} instead", options.Port, url);
    app.Logger.LogInformation("VideoCreator {Version} is running at {Url}", AppVersion.InformationalVersion, url);
    if (userSettings != null)
        app.Logger.LogInformation("User settings file: {Path} ({State})", userSettings, File.Exists(userSettings) ? "loaded" : "not found; using bundled defaults");
    if (options.OpenBrowser && (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()))
    {
        try
        {
            using var browser = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
            app.Logger.LogInformation("Opened {Url} in the default web browser", url);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            app.Logger.LogWarning(ex, "Could not open the default web browser. Open {Url} manually", url);
        }
    }
});
app.Run();

public partial class Program;
