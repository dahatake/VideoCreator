#if WINDOWS
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace VideoCreator.App;

/// <summary>
/// The resident app's presence in the notification area: open the app, see how much is still running, turn the sign-in auto start
/// on or off, open the log folder and quit (asking first while work is running). A hidden top-level window takes part in Windows
/// sign-out / shutdown: work in flight is stopped cleanly (interrupted exports are queued again on the next start).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class TrayIcon(ActivityHub hub, AutoStart autoStart, IHostApplicationLifetime life, IHostEnvironment env, AppOptions options, ILogger<TrayIcon> log)
{
    WinForms.NotifyIcon? _icon;
    WinForms.ToolStripMenuItem? _status, _autoStart;
    SessionWindow? _window;
    SynchronizationContext? _ui;
    string _url = "";
    string? _balloonTarget;

    public void Start(string url)
    {
        _url = url;
        var thread = new Thread(Run) { IsBackground = true, Name = "Tray" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    void Run()
    {
        try
        {
            FolderPicker.EnsureUiInitialized();
            _ui = new WinForms.WindowsFormsSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(_ui);
            _window = new SessionWindow(this);
            var menu = new WinForms.ContextMenuStrip();
            var open = new WinForms.ToolStripMenuItem(Text.Open, null, (_, _) => OpenBrowser());
            open.Font = new Drawing.Font(open.Font, Drawing.FontStyle.Bold);
            _status = new WinForms.ToolStripMenuItem("") { Enabled = false };
            _autoStart = new WinForms.ToolStripMenuItem(Text.AutoStart, null, (_, _) => ToggleAutoStart());
            menu.Items.AddRange([open, _status, new WinForms.ToolStripSeparator(), _autoStart,
                new WinForms.ToolStripMenuItem(Text.Logs, null, (_, _) => OpenFolder(FileLogProvider.LogDirectory(options.ResolvedDataDir))),
                new WinForms.ToolStripSeparator(), new WinForms.ToolStripMenuItem(Text.Quit, null, (_, _) => Quit())]);
            menu.Opening += (_, _) => RefreshMenu();
            _icon = new WinForms.NotifyIcon { Icon = LoadIcon(), ContextMenuStrip = menu };
            _icon.MouseClick += (_, e) => { if (e.Button == WinForms.MouseButtons.Left) OpenBrowser(); };
            Show(hub.Current);
            _icon.Visible = true;
            hub.BusyChanged += OnBusy;
            hub.Completed += OnCompleted;
            _icon.BalloonTipClicked += (_, _) => { if (_balloonTarget is { } t) Shell(_url.TrimEnd('/') + "/" + t); };
            _icon.BalloonTipClosed += (_, _) => _balloonTarget = null;
            life.ApplicationStopping.Register(() => _ui.Post(_ => { if (_icon != null) _icon.Visible = false; WinForms.Application.ExitThread(); }, null));
            FirstRunTip();
            WinForms.Application.Run();
        }
        catch (Exception ex) { log.LogWarning(ex, "The notification-area icon could not be shown"); }
        finally
        {
            hub.BusyChanged -= OnBusy;
            hub.Completed -= OnCompleted;
            _icon?.Dispose();
            _window?.DestroyHandle();
        }
    }

    void OnBusy(ActivitySnapshot s) => _ui?.Post(_ => Show(s), null);

    void OnCompleted(ActivityCompletion c) => _ui?.Post(_ => Notify(c), null);

    void Show(ActivitySnapshot s)
    {
        if (_icon == null) return;
        _icon.Text = s.Busy > 0 ? Trim($"VideoCreator — {string.Format(Text.Running, s.Busy)}") : "VideoCreator";
        _window?.SetBusy(s.Busy);
    }

    /// <summary>One balloon per finished step of one video (not per internal stage, and not whenever everything happens to go idle); a click opens its page.</summary>
    void Notify(ActivityCompletion c)
    {
        if (_icon == null) return;
        var text = Text.Completed(c.Step, Shorten(c.ProjectName), c.Ok);
        log.LogInformation("Notified: {Text}", text);
        _balloonTarget = c.Target;
        _icon.ShowBalloonTip(8000, "VideoCreator", text, c.Ok ? WinForms.ToolTipIcon.Info : WinForms.ToolTipIcon.Warning);
    }

    static string Shorten(string name)
    {
        name = name.Trim();
        return name.Length <= 60 ? name : name[..59] + "…";
    }

    void RefreshMenu()
    {
        var s = hub.Current;
        if (_status != null) _status.Text = s.Busy > 0 ? string.Format(Text.Running, s.Busy) : Text.Idle;
        if (_autoStart != null)
        {
            var a = autoStart.Get();
            _autoStart.Checked = a.Enabled;
            _autoStart.Text = a.Blocked ? Text.AutoStart + " " + Text.Blocked : Text.AutoStart;
        }
    }

    void ToggleAutoStart()
    {
        try
        {
            var now = autoStart.Set(!autoStart.Get().Enabled, LaunchArgs.Command(env.ContentRootPath, options.DataDir));
            log.LogInformation("Start at sign-in: {Enabled}", now.Enabled);
            if (now.Blocked) _icon?.ShowBalloonTip(8000, "VideoCreator", Text.BlockedTip, WinForms.ToolTipIcon.Warning);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            log.LogWarning(ex, "Changing the start at sign-in failed");
        }
    }

    void Quit()
    {
        var busy = hub.Refresh().Busy;
        if (busy > 0 && WinForms.MessageBox.Show(string.Format(Text.QuitBusy, busy), "VideoCreator", WinForms.MessageBoxButtons.YesNo,
                WinForms.MessageBoxIcon.Warning, WinForms.MessageBoxDefaultButton.Button2) != WinForms.DialogResult.Yes)
            return;
        log.LogInformation("Quit from the notification area ({Count} task(s) running)", busy);
        life.StopApplication();
    }

    void OpenBrowser() => Shell(_url);

    void OpenFolder(string dir)
    {
        Directory.CreateDirectory(dir);
        Shell(dir);
    }

    void Shell(string target)
    {
        try { using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { log.LogWarning(ex, "Could not open {Target}", target); }
    }

    /// <summary>Shown once per data folder: where the app went when the browser is closed.</summary>
    void FirstRunTip()
    {
        var marker = Path.Combine(options.ResolvedDataDir, "tray-tip-shown");
        if (File.Exists(marker)) return;
        _icon?.ShowBalloonTip(10000, "VideoCreator", Text.FirstRun, WinForms.ToolTipIcon.Info);
        try { File.WriteAllText(marker, DateTimeOffset.Now.ToString("O")); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    Drawing.Icon LoadIcon()
    {
        var file = Path.Combine(env.ContentRootPath, "wwwroot", "favicon.ico");
        try
        {
            if (File.Exists(file)) return new Drawing.Icon(file, WinForms.SystemInformation.SmallIconSize);
            if (Environment.ProcessPath is { } exe && Drawing.Icon.ExtractAssociatedIcon(exe) is { } icon) return icon;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException) { }
        return Drawing.SystemIcons.Application;
    }

    static string Trim(string s) => s.Length <= 120 ? s : s[..120];

    void SessionEnding(long flags) =>
        log.LogInformation("Windows is ending the session (flags 0x{Flags:X}); {Count} task(s) running", flags, hub.Current.Busy);

    void StopNow()
    {
        log.LogInformation("Windows is ending the session: stopping");
        life.StopApplication();
        life.ApplicationStopped.WaitHandle.WaitOne(TimeSpan.FromSeconds(4.5));
    }

    /// <summary>Sign-out, restart and shutdown: say why we need a moment while work is running, then stop cleanly before Windows ends the process.</summary>
    sealed class SessionWindow : WinForms.NativeWindow
    {
        const int WmQueryEndSession = 0x0011, WmEndSession = 0x0016;
        readonly TrayIcon _owner;
        bool _reason;

        public SessionWindow(TrayIcon owner)
        {
            _owner = owner;
            CreateHandle(new WinForms.CreateParams { Caption = "VideoCreator session" });
        }

        public void SetBusy(int busy)
        {
            if (busy > 0) { ShutdownBlockReasonCreate(Handle, string.Format(Text.Running, busy)); _reason = true; }
            else if (_reason) { ShutdownBlockReasonDestroy(Handle); _reason = false; }
        }

        protected override void WndProc(ref WinForms.Message m)
        {
            if (m.Msg == WmQueryEndSession)
            {
                _owner.SessionEnding((long)m.LParam);
                m.Result = 1;   // never veto: interrupted exports are queued again on the next start
                return;
            }
            if (m.Msg == WmEndSession && m.WParam != 0)
            {
                // the process is ended as soon as this returns: stop the host now and give it the few seconds it has
                _owner.StopNow();
                m.Result = 0;
                return;
            }
            base.WndProc(ref m);
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool ShutdownBlockReasonCreate(IntPtr hWnd, string reason);
        [DllImport("user32.dll")] static extern bool ShutdownBlockReasonDestroy(IntPtr hWnd);
    }

    /// <summary>The tray follows the Windows display language (the browser UI has its own language switch).</summary>
    static class Text
    {
        static readonly string Lang = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
        static string T(string ja, string en, string zh, string ko) => Lang switch { "ja" => ja, "zh" => zh, "ko" => ko, _ => en };

        public static string Open => T("VideoCreator を開く", "Open VideoCreator", "打开 VideoCreator", "VideoCreator 열기");
        public static string Running => T("実行中の処理 {0} 件", "{0} task(s) running", "正在运行 {0} 项处理", "실행 중인 작업 {0}개");
        public static string Idle => T("実行中の処理はありません", "Nothing is running", "没有正在运行的处理", "실행 중인 작업 없음");
        public static string AutoStart => T("Windows のサインイン時に起動", "Start when I sign in to Windows", "登录 Windows 时启动", "Windows 로그인 시 시작");
        public static string Blocked => T("（タスク マネージャーで無効）", "(turned off in Task Manager)", "（已在任务管理器中禁用）", "(작업 관리자에서 사용 안 함)");
        public static string BlockedTip => T("タスク マネージャーの [スタートアップ アプリ] で VideoCreator が無効になっています。有効にするとサインイン時に起動します。",
            "VideoCreator is turned off in Task Manager › Startup apps. Turn it on there to start it at sign-in.",
            "VideoCreator 已在任务管理器的“启动应用”中禁用。在那里启用后即可在登录时启动。",
            "작업 관리자의 [시작 앱]에서 VideoCreator가 사용 안 함으로 되어 있습니다. 그곳에서 켜면 로그인 시 시작됩니다.");
        public static string Logs => T("ログのフォルダーを開く", "Open the log folder", "打开日志文件夹", "로그 폴더 열기");
        public static string Quit => T("終了", "Quit", "退出", "종료");
        public static string QuitBusy => T("{0} 件の処理を実行中です。終了すると中断されます（書き出しは次回の起動時にやり直します）。終了しますか？",
            "{0} task(s) are running. Quitting interrupts them (exports start again the next time VideoCreator starts). Quit anyway?",
            "有 {0} 项处理正在运行。退出会中断它们（导出会在下次启动时重新开始）。仍要退出吗？",
            "작업 {0}개가 실행 중입니다. 종료하면 중단됩니다(내보내기는 다음 시작 시 다시 실행). 종료할까요?");
        /// <summary>「…」動画の分析／書き出しが終わりました (or could not be completed). An empty name falls back to just the step.</summary>
        public static string Completed(string step, string name, bool ok)
        {
            bool analysis = step == "analysis";
            string ja = name.Length > 0 ? $"「{name}」動画の" : "動画の", en = name.Length > 0 ? $" of “{name}”" : "",
                zh = name.Length > 0 ? $"“{name}”视频的" : "视频的", ko = name.Length > 0 ? $"「{name}」 동영상의 " : "동영상의 ";
            return (analysis, ok) switch
            {
                (true, true) => T($"{ja}分析が終わりました。", $"The analysis{en} has finished.", $"{zh}分析已完成。", $"{ko}분석이 끝났습니다."),
                (true, false) => T($"{ja}分析を完了できませんでした。", $"The analysis{en} could not be completed.", $"{zh}分析未能完成。", $"{ko}분석을 완료하지 못했습니다."),
                (false, true) => T($"{ja}書き出しが終わりました。", $"The export{en} has finished.", $"{zh}导出已完成。", $"{ko}내보내기가 끝났습니다."),
                _ => T($"{ja}書き出しを完了できませんでした。", $"The export{en} could not be completed.", $"{zh}导出未能完成。", $"{ko}내보내기를 완료하지 못했습니다."),
            };
        }
        public static string FirstRun => T("VideoCreator は通知領域で動いています。ブラウザーを閉じても生成・書き出しは続きます。終了はこのアイコンの右クリック メニューから。",
            "VideoCreator keeps running in the notification area: generation and exports go on after you close the browser. Quit from this icon's menu.",
            "VideoCreator 在通知区域中运行：关闭浏览器后生成和导出仍会继续。可通过此图标的右键菜单退出。",
            "VideoCreator는 알림 영역에서 실행됩니다. 브라우저를 닫아도 생성·내보내기는 계속됩니다. 종료는 이 아이콘의 오른쪽 클릭 메뉴에서 합니다.");
    }
}
#endif
