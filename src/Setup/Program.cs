using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows;

namespace DeviceBatteryTray.Setup;

/// <summary>
/// 一个 exe，三种模式：
///   （无参数）                              安装向导
///   Uninstall.exe / --uninstall [--dir D]   卸载向导（安装时把自己复制成安装目录里的 Uninstall.exe）
///   --update --dir D --wait-pid N [--background]
///                                            主程序自动更新：等它退出、替换文件、重新启动它
/// </summary>
static class Program
{
    const string TempPrefix = Product.Id + "-Temp-";

    [STAThread]
    static int Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += EmbeddedLibs.Resolve; // 必须最先注册，见 EmbeddedLibs
        try
        {
            Log.W($"Setup v{Product.Version} {string.Join(" ", args)}");
            string? dir = Arg(args, "--dir");
            if (dir != null) dir = Path.GetFullPath(dir.Trim().TrimEnd('\\', '/')); // 统一成标准路径（斜杠方向、末尾分隔符）
            bool update = args.Contains("--update") && dir != null;
            bool uninstall = !update && (args.Contains("--uninstall")
                || string.Equals(Path.GetFileName(Product.SelfPath), Product.UninstallExe, StringComparison.OrdinalIgnoreCase));
            bool fromTemp = args.Contains("--from-temp");

            // 必须在进入 RunUi（触发 JIT 加载 Wpf.Ui）之前切到独立临时目录：
            // 1. 卸载要删除安装目录里的 Uninstall.exe 自己；
            // 2. 安装目录里有主程序的 .NET 8 版 Wpf.Ui.dll（与 net48 版强名称相同），CLR 会先于 AssemblyResolve 加载它导致闪退。
            if (uninstall)
            {
                dir ??= Path.GetDirectoryName(Product.SelfPath)!;
                if (!fromTemp)
                {
                    RelaunchFromTemp($"--uninstall --dir {QuoteArg(dir)} --from-temp");
                    return 0;
                }
            }
            else if (!fromTemp && HasConflictingSiblingDll())
            {
                RelaunchFromTemp(string.Join(" ", args.Select(QuoteArg).Append("--from-temp")));
                return 0;
            }

            int code = RunUi(args, dir, update, uninstall);
            if (fromTemp) DeleteSelfLater();
            return code;
        }
        catch (Exception e)
        {
            Log.W("启动异常: " + e);
            MessageBox.Show($"{e.Message}\n\n日志：{Log.FilePath}", $"{Product.Name} 安装程序", MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)] // 保证 WPF-UI 的类型在注册 AssemblyResolve 且切到临时目录之后才加载
    static int RunUi(string[] args, string? dir, bool update, bool uninstall)
    {
        // 先建好 Application 和主题资源，窗口创建时要用到
        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        bool dark = Wpf.Ui.Appearance.ApplicationThemeManager.GetSystemTheme() == Wpf.Ui.Appearance.SystemTheme.Dark;
        app.Resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ThemesDictionary
        {
            Theme = dark ? Wpf.Ui.Appearance.ApplicationTheme.Dark : Wpf.Ui.Appearance.ApplicationTheme.Light,
        });
        app.Resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ControlsDictionary());
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Setup;component/Styles.xaml") });
        DeviceBatteryTray.Views.Accent.Apply(dark);
        app.DispatcherUnhandledException += (_, e) =>
        {
            Log.W("界面异常: " + e.Exception);
            MessageBox.Show(e.Exception.Message, $"{Product.Name} 安装程序", MessageBoxButton.OK, MessageBoxImage.Error);
            e.Handled = true;
        };

        Window window;
#if DEBUG
        // 开发用：--preview <页面> [out.png] 显示某个页面（不执行任何安装操作）；给出 png 路径时渲染成图片后退出
        if (args.Length >= 2 && args[0] == "--preview") return Preview.Run(app, args[1], args.Length >= 3 ? args[2] : null);
#endif
        if (update)
        {
            int.TryParse(Arg(args, "--wait-pid"), out int pid);
            window = new UpdateWindow(dir!, pid, background: args.Contains(Product.BackgroundArg));
        }
        else if (uninstall) window = new WizardWindow(WizardMode.Uninstall, dir);
        else window = new WizardWindow(WizardMode.Install, null);
        return app.Run(window);
    }

    static bool HasConflictingSiblingDll()
    {
        if (typeof(Program).Assembly.GetManifestResourceInfo("libs.zip") == null) return false;
        var selfDir = Path.GetDirectoryName(Product.SelfPath);
        if (string.IsNullOrEmpty(selfDir)) return false;
        var wpfUi = Path.Combine(selfDir, "Wpf.Ui.dll");
        if (!File.Exists(wpfUi)) return false;
        try
        {
            return Assembly.ReflectionOnlyLoadFrom(wpfUi).GetReferencedAssemblies()
                .Any(r => r.Name == "System.Runtime" && r.Version?.Major >= 5);
        }
        catch { return true; }
    }

    static void RelaunchFromTemp(string argLine)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), TempPrefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var tempExe = Path.Combine(tempDir, Path.GetFileName(Product.SelfPath));
        File.Copy(Product.SelfPath, tempExe);
        Process.Start(new ProcessStartInfo(tempExe, argLine)
        {
            UseShellExecute = false,
            WorkingDirectory = tempDir,
        });
    }

    static string QuoteArg(string s)
    {
        if (s.Length > 0 && s.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return s;
        var sb = new StringBuilder("\"");
        int slashes = 0;
        foreach (char c in s)
        {
            if (c == '\\') { slashes++; }
            else if (c == '"') { sb.Append('\\', slashes * 2 + 1).Append('"'); slashes = 0; }
            else { sb.Append('\\', slashes).Append(c); slashes = 0; }
        }
        return sb.Append('\\', slashes * 2).Append('"').ToString();
    }

    static string? Arg(string[] args, string name)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    /// <summary>临时副本：退出后由 cmd 稍等片刻再删除自己（及专属临时目录）。</summary>
    static void DeleteSelfLater()
    {
        try
        {
            var selfDir = Path.GetDirectoryName(Product.SelfPath);
            var tempRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd('\\');
            bool ownTempDir = selfDir != null
                && Path.GetDirectoryName(selfDir)?.TrimEnd('\\').Equals(tempRoot, StringComparison.OrdinalIgnoreCase) == true
                && Path.GetFileName(selfDir).StartsWith(TempPrefix, StringComparison.OrdinalIgnoreCase);
            var cmd = ownTempDir
                ? $"/c ping 127.0.0.1 -n 3 >nul & rd /s /q \"{selfDir}\""
                : $"/c ping 127.0.0.1 -n 3 >nul & del /f /q \"{Product.SelfPath}\"";
            Process.Start(new ProcessStartInfo("cmd.exe", cmd)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = tempRoot,
            });
        }
        catch { }
    }
}
