using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace VideoCreator.App;

/// <summary>How the app was started: <c>--background</c> (sign-in auto start, restart after a Windows update) never opens the browser.</summary>
public static class LaunchArgs
{
    public const string Background = "--background";
    public const string Console = "--console";

    public static bool Has(string[] args, string flag) => args.Contains(flag, StringComparer.OrdinalIgnoreCase);

    /// <summary>False when the app is hosted by something else (the test host): no tray, restart registration or sleep guard then.</summary>
    public static bool IsAppProcess => Assembly.GetEntryAssembly() == typeof(LaunchArgs).Assembly;

    public static string[] Strip(string[] args) =>
        args.Where(a => !a.Equals(Background, StringComparison.OrdinalIgnoreCase) && !a.Equals(Console, StringComparison.OrdinalIgnoreCase)).ToArray();

    /// <summary>
    /// The arguments that start this same app again in the background. A build run from the source tree keeps its content
    /// (wwwroot, appsettings.json) in the project folder, not next to the executable, so it is passed along, as is a data folder
    /// set by the caller (the remembered settings of <see cref="BackgroundLaunch"/> live there).
    /// </summary>
    public static string RestartArguments(string contentRoot, string? dataDir = null)
    {
        var args = Background;
        if (!SamePath(contentRoot, AppContext.BaseDirectory)) args += $" --contentRoot {Quote(contentRoot)}";
        if (!string.IsNullOrWhiteSpace(dataDir)) args += $" --VideoCreator:DataDir {Quote(Path.GetFullPath(dataDir))}";
        return args;
    }

    /// <summary>The full command line for the sign-in auto start (HKCU Run).</summary>
    public static string Command(string contentRoot, string? dataDir = null)
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("the executable path is unknown");
        var program = Quote(exe);
        // `dotnet VideoCreator.App.dll` runs through the host: the app is its entry assembly
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            && Assembly.GetEntryAssembly()?.Location is { Length: > 0 } dll)
            program += " " + Quote(dll);
        return $"{program} {RestartArguments(contentRoot, dataDir)}";
    }

    static string Quote(string s) => "\"" + s.TrimEnd('\\') + "\"";

    static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// run.cmd passes settings made by setup (Foundry endpoints, …) as <c>VideoCreator__*</c> environment variables, which a start at
/// sign-in or after a Windows update does not have. An interactive start remembers them in the data folder and a background start
/// uses them as defaults (real environment variables and arguments still win). Names that look like secrets are never written.
/// </summary>
public static class BackgroundLaunch
{
    public const string FileName = "background-launch.json";
    const string Prefix = "VideoCreator__";

    public static bool IsSecret(string name) =>
        new[] { "key", "secret", "token", "password", "connectionstring" }.Any(s => name.Contains(s, StringComparison.OrdinalIgnoreCase));

    /// <summary>The settings to remember: the non-secret <c>VideoCreator__*</c> variables of this process.</summary>
    public static SortedDictionary<string, string> Capture(System.Collections.IDictionary environment)
    {
        var values = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry e in environment)
            if (e.Key is string name && e.Value is string value && name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) && !IsSecret(name))
                values[name] = value;
        return values;
    }

    public static void Remember(string dataDir, IReadOnlyDictionary<string, string> values)
    {
        var path = Path.Combine(dataDir, FileName);
        var json = System.Text.Json.JsonSerializer.Serialize(values, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        if (File.Exists(path) && File.ReadAllText(path) == json) return;
        Directory.CreateDirectory(dataDir);
        File.WriteAllText(path, json);
    }

    /// <summary>The remembered settings as configuration keys (<c>VideoCreator:Llm:Endpoint</c>).</summary>
    public static Dictionary<string, string?> Recall(string dataDir)
    {
        var path = Path.Combine(dataDir, FileName);
        var config = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path)) return config;
        var values = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? [];
        foreach (var (name, value) in values)
            if (name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) && !IsSecret(name)) config[name.Replace("__", ":")] = value;
        return config;
    }
}

/// <summary>
/// The Windows build is a GUI program (closing a console window must not end the resident app), so it has no console unless it was
/// started with redirected output or with <c>--console</c>. Startup failures are then shown in a message box instead.
/// </summary>
public static class DesktopConsole
{
    public static bool HasOutput => !OperatingSystem.IsWindows() || GetStdHandle(StdOutput) is var h && h != IntPtr.Zero && h != new IntPtr(-1);

    /// <summary>Opens a console window for the log when there is nowhere else to write it.</summary>
    public static void Ensure()
    {
        if (OperatingSystem.IsWindows() && !HasOutput && AllocConsole())
            SetConsoleCtrlHandler(IntPtr.Zero, false); // a launcher's "ignore Ctrl+C" is inherited; the new console must stop on Ctrl+C
    }

    /// <summary>
    /// Started from a terminal: by <c>dotnet run</c> (or <c>dotnet watch</c>), or with its output handed over to a file or pipe. Join
    /// that terminal's console so the log shows there and Ctrl+C or closing the terminal stops the app as it would a console program.
    /// Explorer, the Start menu, sign-in and <c>start</c> in run.cmd are unaffected and keep the app resident.
    /// </summary>
    public static void AttachToLauncher()
    {
        if (!OperatingSystem.IsWindows() || GetConsoleWindow() != IntPtr.Zero || !(HasOutput || ParentIsDotnetHost())) return;
        // AttachConsole points the standard handles at the console; keep the ones handed over (a file or pipe stays the output)
        var handles = new[] { StdInput, StdOutput, StdError }.Select(n => (n, h: GetStdHandle(n))).ToArray();
        if (!AttachConsole(AttachParentProcess)) return;
        foreach (var (n, h) in handles)
            if (h != IntPtr.Zero && h != new IntPtr(-1)) SetStdHandle(n, h);
        SetConsoleCtrlHandler(IntPtr.Zero, false);
    }

    static bool ParentIsDotnetHost()
    {
        try
        {
            var info = new ProcessBasicInformation();
            if (NtQueryInformationProcess(System.Diagnostics.Process.GetCurrentProcess().Handle, 0, ref info, Marshal.SizeOf(info), out _) != 0) return false;
            using var parent = System.Diagnostics.Process.GetProcessById((int)info.InheritedFromUniqueProcessId);
            return parent.ProcessName.Equals("dotnet", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ProcessBasicInformation
    {
        public IntPtr ExitStatus, PebBaseAddress, AffinityMask, BasePriority, UniqueProcessId, InheritedFromUniqueProcessId;
    }
    [DllImport("ntdll.dll")] static extern int NtQueryInformationProcess(IntPtr process, int infoClass, ref ProcessBasicInformation info, int size, out int returned);

    /// <summary>Reports a reason the app cannot start: on the console when there is one, otherwise in a message box (Windows).</summary>
    public static void Fail(string message, bool quiet = false)
    {
        System.Console.Error.WriteLine(message);
        if (OperatingSystem.IsWindows() && !quiet && !HasOutput)
            MessageBoxW(IntPtr.Zero, message, "VideoCreator", 0x10 /* MB_ICONERROR */ | 0x10000 /* MB_SETFOREGROUND */);
    }

    const int StdInput = -10, StdOutput = -11, StdError = -12;
    const uint AttachParentProcess = unchecked((uint)-1);
    [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int handle);
    [DllImport("kernel32.dll")] static extern bool SetStdHandle(int handle, IntPtr value);
    [DllImport("kernel32.dll")] static extern IntPtr GetConsoleWindow();
    [DllImport("kernel32.dll")] static extern bool AttachConsole(uint processId);
    [DllImport("kernel32.dll")] static extern bool AllocConsole();
    [DllImport("kernel32.dll")] static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);
}

/// <summary>State of the sign-in auto start. <see cref="Blocked"/>: registered, but turned off in Task Manager › Startup apps.</summary>
public sealed record AutoStartState(bool Supported, bool Enabled, bool Blocked, string? Command);

/// <summary>Start at Windows sign-in (off by default): the per-user Run key, which needs no administrator rights.</summary>
public sealed class AutoStart(string runKey = AutoStart.RunKey, string approvedKey = AutoStart.ApprovedKey, string valueName = AutoStart.ValueName)
{
    public const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    public const string ValueName = "VideoCreator";

    public AutoStartState Get()
    {
        if (!OperatingSystem.IsWindows()) return new(false, false, false, null);
        using var run = Registry.CurrentUser.OpenSubKey(runKey);
        var command = run?.GetValue(valueName) as string;
        return new(true, command != null, command != null && DisabledByUser(), command);
    }

    public AutoStartState Set(bool enabled, string command)
    {
        if (!OperatingSystem.IsWindows()) return Get();
        using (var run = Registry.CurrentUser.CreateSubKey(runKey))
        {
            if (enabled) run.SetValue(valueName, command, RegistryValueKind.String);
            else run.DeleteValue(valueName, false);
        }
        return Get();
    }

    /// <summary>Task Manager stores its on/off switch per Run value; an odd first byte means "disabled".</summary>
    [SupportedOSPlatform("windows")]
    bool DisabledByUser()
    {
        using var approved = Registry.CurrentUser.OpenSubKey(approvedKey);
        return approved?.GetValue(valueName) is byte[] { Length: > 0 } b && (b[0] & 1) == 1;
    }
}

/// <summary>
/// Keeps Windows from going to sleep on its own while the app is working (PowerRequestSystemRequired). The screen may still turn off,
/// and closing the lid or pressing the power button still sleeps — that is the user's choice.
/// </summary>
public sealed class PowerGuard : IDisposable
{
    readonly Lock _gate = new();
    IntPtr _request;
    IntPtr _reason;

    public bool Active { get; private set; }

    public void Set(bool busy)
    {
        if (!OperatingSystem.IsWindows()) return;
        lock (_gate)
        {
            if (busy == Active) return;
            if (_request == IntPtr.Zero)
            {
                _reason = Marshal.StringToHGlobalUni("VideoCreator is generating or exporting videos");
                var context = new ReasonContext { Version = 0, Flags = 0x1 /* POWER_REQUEST_CONTEXT_SIMPLE_STRING */, SimpleReasonString = _reason };
                _request = PowerCreateRequest(ref context);
                if (_request == IntPtr.Zero || _request == new IntPtr(-1)) { _request = IntPtr.Zero; return; }
            }
            Active = busy ? PowerSetRequest(_request, SystemRequired) : !PowerClearRequest(_request, SystemRequired);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_request != IntPtr.Zero)
            {
                if (Active) PowerClearRequest(_request, SystemRequired);
                CloseHandle(_request);
                _request = IntPtr.Zero;
            }
            if (_reason != IntPtr.Zero) { Marshal.FreeHGlobal(_reason); _reason = IntPtr.Zero; }
            Active = false;
        }
    }

    const int SystemRequired = 1;   // POWER_REQUEST_TYPE.PowerRequestSystemRequired

    [StructLayout(LayoutKind.Sequential)]
    struct ReasonContext { public uint Version; public uint Flags; public IntPtr SimpleReasonString; }

    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr PowerCreateRequest(ref ReasonContext context);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool PowerSetRequest(IntPtr request, int type);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool PowerClearRequest(IntPtr request, int type);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(IntPtr handle);
}

/// <summary>
/// Windows-only process integration: restart after a Windows update reboot (<c>RegisterApplicationRestart</c>, never after a crash or hang)
/// and the sleep guard that follows the activity count.
/// </summary>
public sealed class DesktopIntegration(ActivityHub hub, IHostEnvironment env, AppOptions options, ILogger<DesktopIntegration> log) : IHostedService, IDisposable
{
    readonly PowerGuard _power = new();

    public bool SleepBlocked => _power.Active;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows() || !LaunchArgs.IsAppProcess) return Task.CompletedTask;
        var args = LaunchArgs.RestartArguments(env.ContentRootPath, options.DataDir);
        var hr = RegisterApplicationRestart(args, RestartNoCrash | RestartNoHang);
        if (hr != 0) log.LogWarning("RegisterApplicationRestart failed (0x{Hr:X8})", hr);
        else log.LogInformation("Registered to restart after a Windows update with: {Args}", args);
        hub.BusyChanged += OnBusy;
        return Task.CompletedTask;
    }

    void OnBusy(ActivitySnapshot s)
    {
        _power.Set(s.Busy > 0);
        log.LogInformation("{Count} task(s) running; keeping the PC awake: {Awake}", s.Busy, _power.Active);
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        hub.BusyChanged -= OnBusy;
        _power.Set(false);
        return Task.CompletedTask;
    }

    public void Dispose() => _power.Dispose();

    const int RestartNoCrash = 1, RestartNoHang = 2;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern int RegisterApplicationRestart(string commandLine, int flags);
}
