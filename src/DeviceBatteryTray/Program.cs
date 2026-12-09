using System.Drawing;
using System.Runtime.InteropServices;
using DeviceBatteryTray.Devices;
using DeviceBatteryTray.Tray;
using DeviceBatteryTray.Ui;

namespace DeviceBatteryTray;

public static class Program
{
    public const string ExitEventName = @"Local\DeviceBatteryTray.Exit";
    public const string ShowEventName = @"Local\DeviceBatteryTray.Show";
    public const string ShowAckEventName = @"Local\DeviceBatteryTray.ShowAck";
    const string MutexName = @"Local\DeviceBatteryTray";
    public const string TaskName = "DeviceBatteryTray";

    /// <summary>
    /// 启动参数：
    ///   （无）            双击启动：常驻任务栏并打开主页面；已在运行则让它打开主页面
    ///   --background     开机自启用：只常驻任务栏，不打开主页面
    ///   --exit           让正在运行的实例退出
    ///   --restore-taskbar 还原任务栏（程序被强制结束后任务按钮区仍是缩窄的）
    ///   --dump out.txt   读一遍所有设备写出收发记录，并输出界面预览图
    ///   --no-elevate     不请求管理员权限
    ///   --wait-pid N     （自动更新内部用）等旧进程退出后再启动
    /// 仅 Debug 编译（本地开发测试）：
    ///   --demo           演示模式：用模拟设备显示任务栏电量条、弹出面板和主页面
    ///   --demo-ui ...    用演示数据打开主页面 / 弹出面板，可渲染成图片
    /// </summary>
    [STAThread]
    static void Main(string[] args)
    {
        // 安装、更新、卸载由安装包（src/Setup）负责：它会先用退出事件让本程序正常退出（还原任务栏），
        // 再替换 / 删除文件；被强制结束时它会用 --restore-taskbar 还原任务栏。
        if (args.Length == 2 && args[0] == "--dump") { Dump(args[1]); return; }

#if DEBUG
        // 开发用：--demo-ui [home|settings|about|empty|flyout|strip] [light|dark|system] [out.png] [--clean]（system：使用设置里的主题） 用演示数据打开主页面（不读设备、不挂任务栏）
        // --clean：README 截图用，不显示演示 / 更新横幅和演示专用设备，图片背景透明、主页面带圆角
        if (args.Length >= 1 && args[0] == "--demo-ui")
        {
            bool clean = args.Contains("--clean");
            var a = args.Where(x => x != "--clean").ToArray();
            ApplicationConfiguration.Initialize();
            if (a.Length > 1 && a[1] == "strip" && a.Length > 3) { SaveStripPreview(a[3]); return; }
            if (a.Length > 2 && a[2] is "light" or "dark") AppSettings.Current.Theme = a[2] == "dark" ? ThemeMode.Dark : ThemeMode.Light;
            Views.WpfHost.EnsureApp();
            System.Windows.Window w;
            if (a.Length > 1 && a[1] == "flyout")
            {
                var f = new Views.FlyoutWindow(new DemoModel(clean));
                var wa = Screen.PrimaryScreen!.WorkingArea;
                f.ShowNear(new Point(wa.Right - 300, wa.Bottom));
                w = f;
            }
            else
            {
                w = new Views.MainWindow(new DemoModel(clean, empty: a.Length > 1 && a[1] == "empty"),
                    a.Length > 1 && a[1] == "settings" ? MainPage.Settings : MainPage.Home);
                if (clean) w.Height = 470; // 截图只有 4 台设备，去掉下面的空白
                if (a.Length > 1 && a[1] == "about") Views.MainWindow.ViewModel!.AboutOpen = true;
                Views.WpfHost.Show(w);
            }
            w.Closed += (_, _) => Application.Exit();
            if (a.Length > 3) // 第 4 个参数：渲染成图片后退出（锁屏 / 远程时也能出图）
            {
                var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
                t.Tick += (_, _) => { t.Stop(); Views.WpfHost.SaveSnapshot(w, a[3], transparent: clean); w.Close(); };
                t.Start();
            }
            Application.Run();
            return;
        }
#endif

        if (args.Contains("--restore-taskbar")) { TaskbarWidget.RestoreTaskbarLayout(); return; } // 程序异常退出后手动还原

        if (args.Contains("--exit"))
        {
            if (EventWaitHandle.TryOpenExisting(ExitEventName, out var ev)) using (ev) ev.Set();
            return;
        }

        int wi = Array.IndexOf(args, "--wait-pid");
        if (wi >= 0 && wi + 1 < args.Length && int.TryParse(args[wi + 1], out int pid))
        {
            try { using var old = System.Diagnostics.Process.GetProcessById(pid); old.WaitForExit(15000); }
            catch (ArgumentException) { } // 已经退出
        }

        if (args.Contains("--restart-stale"))
        {
            TryKillOtherInstances(out _);
            TaskbarWidget.RestoreTaskbarLayout();
        }

        bool background = args.Contains(AutoStart.BackgroundArg);

        // 已在运行：让它打开主页面（开机自启重复触发时什么都不做）
        if (SignalRunning(showMain: !background, args)) return;

        // 飞智黑武士要经内核过滤驱动通讯，需要管理员权限。只有「设置里开着 + 装了飞智空间站 + 插着接收器」
        // 时才请求提权，其他情况直接以普通权限运行、不弹 UAC。
        // 用户在 UAC 里点了「否」就照常以普通权限运行，黑武士显示「需要管理员权限」。
        // 已开启开机自启时，存在一个「最高权限」计划任务，通过它启动自己就不会弹 UAC。
        if (!FlydigiVader.IsElevated() && !args.Contains("--no-elevate") && FlydigiVader.NeedsElevation)
        {
            if (TryRunScheduledTask())
            {
                // 计划任务固定带 --background 启动；双击启动的话等它起来后通知它打开主页面
                if (!background) SignalWhenReady(TimeSpan.FromSeconds(15));
                return;
            }
            if (TryRelaunchElevated(args)) return;
        }

        using var single = new Mutex(true, MutexName, out bool first);
        if (!first) return; // 只允许一个实例

        ApplicationConfiguration.Initialize();
        Log.W($"启动 v{Updater.CurrentText}，管理员={FlydigiVader.IsElevated()}，参数={string.Join(" ", args)}");
        Application.ThreadException += (_, e) => Log.W("UI 线程异常: " + e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.W("未处理异常: " + e.ExceptionObject);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => AppSettings.Flush(); // 自动更新等直接结束进程时补写设置

        Application.Run(new TrayApp(CreateProviders(), showMain: !background, demo: DemoData.Available && args.Contains("--demo")));
    }

    /// <summary>已有实例在运行时返回 true；需要的话通知它打开主页面。若旧实例僵死无响应，尝试自动清理并接管启动。</summary>
    static bool SignalRunning(bool showMain, string[] args, bool recoverStale = true)
    {
        if (EventWaitHandle.TryOpenExisting(ShowEventName, out var ev))
        {
            using (ev)
            {
                if (!showMain) return true;

                // 若旧实例支持存活回执，则等待确认；3 秒内无回执视为已僵死
                if (EventWaitHandle.TryOpenExisting(ShowAckEventName, out var ack))
                {
                    using (ack)
                    {
                        ack.Reset();
                        AllowSetForegroundWindow(-1);
                        ev.Set();
                        if (ack.WaitOne(TimeSpan.FromSeconds(3))) return true;
                    }
                    return !recoverStale || !TryRecoverStaleInstance(args);
                }

                AllowSetForegroundWindow(-1); // 允许那个实例把主页面切到前台
                ev.Set();
            }
            return true;
        }
        // 旧版本实例没有 Show 事件，只能靠互斥体判断
        try { if (Mutex.TryOpenExisting(MutexName, out var m)) { m.Dispose(); return true; } }
        catch (UnauthorizedAccessException) { return true; } // 管理员实例创建的互斥体，存在但打不开
        return false;
    }

    /// <summary>尝试结束僵死的旧实例并还原任务栏；返回 true 表示旧实例已清理、当前进程可以继续启动。</summary>
    static bool TryRecoverStaleInstance(string[] args)
    {
        Log.W("检测到已有实例无响应（超过 3 秒未回执），尝试清理旧进程");
        if (TryKillOtherInstances(out bool accessDenied))
        {
            TaskbarWidget.RestoreTaskbarLayout();
            return true;
        }
        if (accessDenied && !FlydigiVader.IsElevated() && !args.Contains("--no-elevate"))
        {
            ApplicationConfiguration.Initialize();
            var r = MessageBox.Show(
                "检测到后台运行的设备电量监控已无响应，且当前以管理员权限运行。\n\n是否请求管理员权限以结束旧进程并重新启动？",
                "设备电量", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (r == DialogResult.Yes)
                TryRelaunchElevated(args.Where(a => a != "--restart-stale").Append("--restart-stale").ToArray());
        }
        return false;
    }

    static bool TryKillOtherInstances(out bool accessDenied)
    {
        accessDenied = false;
        int self = Environment.ProcessId;
        var name = Path.GetFileNameWithoutExtension(Application.ExecutablePath);
        var others = System.Diagnostics.Process.GetProcessesByName(name).Where(p => p.Id != self).ToList();
        if (others.Count == 0) return true;

        bool allExited = true;
        foreach (var p in others)
        {
            try
            {
                p.Kill();
                if (!p.WaitForExit(5000)) allExited = false;
            }
            catch (System.ComponentModel.Win32Exception) { accessDenied = true; allExited = false; }
            catch (UnauthorizedAccessException) { accessDenied = true; allExited = false; }
            catch (InvalidOperationException) { } // 已退出
            finally { p.Dispose(); }
        }
        return allExited;
    }

    static void SignalWhenReady(TimeSpan timeout)
    {
        var until = DateTime.Now + timeout;
        while (DateTime.Now < until)
        {
            if (SignalRunning(showMain: true, Array.Empty<string>(), recoverStale: false)) return;
            Thread.Sleep(200);
        }
    }

    /// <summary>计划任务存在且指向本 exe 时，用 schtasks /run 以最高权限启动（无 UAC）。</summary>
    static bool TryRunScheduledTask()
    {
        try
        {
            var xml = RunSchtasks($"/query /tn {TaskName} /xml", out int code);
            if (code != 0) return false;
            var cmd = System.Xml.Linq.XDocument.Parse(xml).Descendants().FirstOrDefault(e => e.Name.LocalName == "Command")?.Value.Trim('"');
            if (cmd == null || !string.Equals(Path.GetFullPath(cmd), Application.ExecutablePath, StringComparison.OrdinalIgnoreCase))
                return false; // 任务指向别的 exe（比如换了位置），走 UAC
            RunSchtasks($"/run /tn {TaskName}", out code);
            return code == 0;
        }
        catch { return false; }
    }

    public static string RunSchtasks(string args, out int exitCode)
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("schtasks.exe", args)
        { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit(10000);
        exitCode = p.ExitCode;
        return output;
    }

    static bool TryRelaunchElevated(string[] args)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Application.ExecutablePath)
            {
                UseShellExecute = true,
                Verb = "runas",
                Arguments = string.Join(" ", args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a)),
            });
            return true;
        }
        catch (System.ComponentModel.Win32Exception) { return false; } // 用户取消了 UAC
    }

    static List<BatteryProvider> CreateProviders() => Providers.Create();

    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int pid);

    // ---------- --dump ----------

    /// <summary>调试：读一遍所有设备写到文件，并用演示数据输出界面预览图（WinExe 没有控制台）。</summary>
    static void Dump(string file)
    {
        var trace = new List<string>();
        Hid.HidConnection.Debug = s => { lock (trace) trace.Add("    " + s); };
        var lines = CreateProviders().Select(p =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            BatteryReading r;
            try { r = p.Read(); } catch (Exception e) { r = BatteryReading.Fail(e.Message); }
            string t; lock (trace) { t = string.Join("\n", trace); trace.Clear(); }
            return $"{p.DisplayName}\t{r.State}\t{r.Percent}%\tcharging={r.Charging}\t{r.Detail}\t{sw.ElapsedMilliseconds}ms\n{t}";
        }).ToList();
        File.WriteAllLines(file, lines);

        // 任务栏内嵌条预览（演示数据）；面板和主页面的预览用 --demo-ui
        using var strip = TaskbarWidget.Render(DeviceList.Build(DemoData.Raw).Where(d => d.Shown)
            .Select(d => new TaskbarWidget.Item(d.Kind, d.Name, d.Reading!)).ToList(), 40, Color.White);
        using var sheet = new Bitmap(strip.Width * 2 + 32, strip.Height * 2 + 16);
        using (var g = Graphics.FromImage(sheet))
        {
            g.Clear(Color.FromArgb(32, 32, 32));
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
            g.DrawImage(strip, 16, 8, strip.Width * 2, strip.Height * 2);
        }
        sheet.Save(Path.ChangeExtension(file, ".png"));
    }

#if DEBUG
    /// <summary>README 截图用的设备：每个支持的型号一台（不含演示专用的假设备）。</summary>
    static List<DeviceStatus> ReadmeDevices() =>
        DeviceList.Build(DemoData.Raw.Where(r => r.Key is "" or "demo-a" && !r.Model.Contains("演示")));

    /// <summary>任务栏电量条预览（深色任务栏，2 倍大小）。</summary>
    static void SaveStripPreview(string file)
    {
        using var strip = TaskbarWidget.Render(ReadmeDevices().Where(d => d.Shown)
            .Select(d => new TaskbarWidget.Item(d.Kind, d.Name, d.Reading!)).ToList(), 80, Color.White);
        using var bmp = new Bitmap(strip.Width + 48, strip.Height);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(0x20, 0x20, 0x20));
            g.DrawImage(strip, 24, 0);
        }
        bmp.Save(file);
    }

    /// <summary>
    /// --demo-ui 用的模型。演示模式开着时显示模拟设备；关掉后和真实状态一样，没有任何模拟数据（显示为没有检测到设备）。
    /// empty：启动时就关着演示模式。clean：README 截图用，只显示 4 台设备，不显示演示 / 更新横幅（见 --clean）。
    /// </summary>
    sealed class DemoModel(bool clean = false, bool empty = false) : IAppModel
    {
        bool _demo = !empty;
        readonly DateTime _startedAt = DateTime.Now;
        public IReadOnlyList<DeviceStatus> Devices => !_demo ? Array.Empty<DeviceStatus>() : clean ? ReadmeDevices() : DeviceList.Build(DemoData.Raw)
            .Append(new DeviceStatus("demo-admin", DeviceKind.Gamepad, "飞智 黑武士 3 Pro（普通权限时）",
                new BatteryReading(ReadState.Error, Detail: FlydigiVader.NeedAdminDetail), Connection: ConnectionMode.Receiver24G)).ToList();
        public DateTime? UpdatedAt => _demo ? new DateTime(2026, 11, 24, 14, 32, 5) : _startedAt;
        public bool Refreshing => false;
        public UpdateState Update => _demo && !clean ? new(UpdateStatus.Available, new AppUpdate(new Version(0, 2, 0), "", 0)) : UpdateState.Idle;
        public bool AutoStart { get => true; set { } }
        public bool Elevated => true;
        // clean（截图）不显示演示横幅
        public bool Demo { get => _demo && !clean; set { if (_demo == value) return; _demo = value; Changed?.Invoke(); } }
        public event Action? Changed;
        public void Refresh() { }
        public void CheckUpdate() { }
        public void InstallUpdate() { }
        public void ShowMain(MainPage page) { }
        public void RestartElevated() { }
        public void Exit() { }
    }
#endif
}
