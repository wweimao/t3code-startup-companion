using Microsoft.Win32;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        using var instance = new System.Threading.Mutex(true, @"Local\T3BootCompanion", out bool created);
        if (!created)
        {
            if (!Array.Exists(args, x => x == "--background"))
            {
                try { using var signal = System.Threading.EventWaitHandle.OpenExisting(@"Local\T3BootCompanion.ShowSettings"); signal.Set(); }
                catch (System.Threading.WaitHandleCannotBeOpenedException) { }
            }
            return;
        }
        using var showSignal = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.AutoReset, @"Local\T3BootCompanion.ShowSettings");
        using var iconStream = typeof(Program).Assembly.GetManifestResourceStream("Companion.TrayIcon")!;
        using var trayIcon = new System.Drawing.Icon(iconStream, Forms.SystemInformation.SmallIconSize);
        string? explicitName = args.Length == 2 && args[0] == "--exe"
            ? Path.GetFileNameWithoutExtension(args[1]) : null;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var icon = new Forms.NotifyIcon
        {
            Icon = trayIcon,
            Text = "T3 Code 启动动画",
            ContextMenuStrip = new Forms.ContextMenuStrip(),
            Visible = true
        };
        var menu = icon.ContextMenuStrip!;
        var mediaDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "T3CodeStartupCompanion", "Media");
        var videoPath = Path.Combine(mediaDir, "Startup.mp4");
        var mutePath = Path.Combine(mediaDir, "Muted");
        bool muted = File.Exists(mutePath);
        string loopPath = Path.Combine(mediaDir, "Loop.mp4");
        string optionsPath = Path.Combine(mediaDir, "Options.json");
        var options = new PlaybackOptions();
        try
        {
            if (File.Exists(optionsPath)) options = JsonSerializer.Deserialize<PlaybackOptions>(File.ReadAllText(optionsPath)) ?? options;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        options.Opacity = Math.Clamp(options.Opacity, 5, 45);
        Window? settings = null;
        Window? background = null;
        nint backgroundTarget = 0;
        nint failedTarget = 0;
        byte appliedOpacity = 0;
        long nextBackgroundAttempt = 0;
        long backgroundMissingSince = 0;
        bool backgroundReady = false;

        void SaveOptions()
        {
            try
            {
                Directory.CreateDirectory(mediaDir);
                string next = optionsPath + ".tmp";
                File.WriteAllText(next, JsonSerializer.Serialize(options));
                File.Move(next, optionsPath, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { System.Windows.MessageBox.Show(ex.Message, "无法保存设置"); }
        }
        void ChooseIntro()
        {
            using var pick = new Forms.OpenFileDialog { Filter = "MP4 视频|*.mp4", CheckFileExists = true };
            if (pick.ShowDialog() != Forms.DialogResult.OK) return;
            try
            {
                Directory.CreateDirectory(mediaDir);
                if (!string.Equals(Path.GetFullPath(pick.FileName), videoPath, StringComparison.OrdinalIgnoreCase))
                {
                    string pending = Path.Combine(mediaDir, Guid.NewGuid() + ".tmp");
                    try { File.Copy(pick.FileName, pending); File.Move(pending, videoPath, true); }
                    finally { if (File.Exists(pending)) File.Delete(pending); }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { Forms.MessageBox.Show(ex.Message, "无法保存启动视频"); }
        }
        void ResetIntro()
        {
            try { File.Delete(videoPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { Forms.MessageBox.Show(ex.Message, "无法恢复内置动画"); }
        }
        menu.Items.Add("选择启动视频（MP4）…", null, (_, _) => ChooseIntro());
        menu.Items.Add("恢复内置动画", null, (_, _) => ResetIntro());
        var audio = new Forms.ToolStripMenuItem("播放视频声音") { Checked = !muted };
        audio.Click += (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(mediaDir);
                if (muted) File.Delete(mutePath); else File.WriteAllText(mutePath, "");
                muted = !muted;
                audio.Checked = !muted;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { Forms.MessageBox.Show(ex.Message, "无法保存声音设置"); }
        };
        menu.Items.Add(audio);
        menu.Items.Add("退出启动动画伴侣", null, (_, _) => app.Shutdown());
        // Track real top-level windows rather than Process.MainWindowHandle, which
        // can point at a stale or different Electron window in the same process.
        var seen = new HashSet<(uint, nint)>();
        var live = new HashSet<(uint, nint)>();
        var matching = new Dictionary<uint, bool>();
        Window? overlay = null;
        nint target = 0;
        bool initialized = false;
        bool checking = false;
        bool ending = false;
        string? lastNotified = null;
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(150) };
        long nextProcessRefresh = 0;
        timer.Tick += (_, _) => { Scan(); if (showSignal.WaitOne(0)) OpenSettings(); };
        menu.Items.Insert(0, new Forms.ToolStripMenuItem("预览启动动画", null, (_, _) =>
        {
            if (overlay is not null) overlay.Close();
            ShowOverlay(0);
        }));

        menu.Items.Insert(0, new Forms.ToolStripMenuItem("设置…", null, (_, _) => OpenSettings()));
        icon.DoubleClick += (_, _) => OpenSettings();

        void ChooseLoop()
        {
            using var pick = new Forms.OpenFileDialog { Filter = "MP4 视频|*.mp4", CheckFileExists = true };
            if (pick.ShowDialog() != Forms.DialogResult.OK) return;
            background?.Close();
            try
            {
                Directory.CreateDirectory(mediaDir);
                if (string.Equals(Path.GetFullPath(pick.FileName), loopPath, StringComparison.OrdinalIgnoreCase)) return;
                string pending = Path.Combine(mediaDir, Guid.NewGuid() + ".tmp");
                try { File.Copy(pick.FileName, pending); File.Move(pending, loopPath, true); }
                finally { if (File.Exists(pending)) File.Delete(pending); }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { System.Windows.MessageBox.Show(ex.Message, "无法保存背景视频"); }
        }

        const string runKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string runName = "T3CodeStartupCompanion";
        bool LaunchAtLogin()
        {
            using var key = Registry.CurrentUser.OpenSubKey(runKey);
            return key?.GetValue(runName) is string value && value.Length > 0;
        }
        void SetLaunchAtLogin(bool enabled)
        {
            using var key = Registry.CurrentUser.CreateSubKey(runKey);
            if (enabled) key.SetValue(runName, $"\"{Environment.ProcessPath}\" --background", RegistryValueKind.String);
            else key.DeleteValue(runName, false);
        }
        async void CheckUpdate(bool interactive)
        {
            if (checking || ending) return;
            string source = options.UpdateSource ?? "";
            if (source.Length == 0)
            {
                if (interactive) System.Windows.MessageBox.Show("请先在设置里保存更新目录。", "软件更新");
                return;
            }
            checking = true;
            bool shown = false;
            string? staged = null;
            bool handedOff = false;
            try
            {
                var release = await System.Threading.Tasks.Task.Run(() => SoftwareUpdate.Check(source));
                if (release is null)
                {
                    if (interactive) System.Windows.MessageBox.Show("已经是此更新渠道的最新版。", "软件更新");
                    return;
                }
                if (!interactive)
                {
                    if (lastNotified != release.Version)
                    {
                        lastNotified = release.Version;
                        icon.ShowBalloonTip(5000, "T3 启动伴侣有新版", $"版本 {release.Version}。从托盘菜单选择「检查软件更新」。", Forms.ToolTipIcon.Info);
                    }
                    return;
                }
                shown = System.Windows.MessageBox.Show($"发现新版 {release.Version}。下载并校验后会打开安装向导，设置和视频不会被清除。现在安装？",
                    "软件更新", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes;
                if (!shown) return;
                staged = await System.Threading.Tasks.Task.Run(() => SoftwareUpdate.Stage(source, release));
                SoftwareUpdate.RunInstaller(staged);
                handedOff = true;
                ending = true;
                app.Shutdown();
            }
            catch (Exception ex)
            {
                Note("Software update: " + ex.GetType().Name);
                if (interactive) System.Windows.MessageBox.Show(ex.Message, "更新未安装");
            }
            finally
            {
                if (!handedOff && staged is not null)
                    try { Directory.Delete(Path.GetDirectoryName(staged)!, true); } catch { }
                checking = false;
            }
        }
        menu.Items.Insert(1, new Forms.ToolStripMenuItem("检查软件更新…", null, (_, _) => CheckUpdate(true)));
        icon.BalloonTipClicked += (_, _) => CheckUpdate(true);
        var updates = new DispatcherTimer { Interval = TimeSpan.FromHours(2) };
        updates.Tick += (_, _) => CheckUpdate(false);

        void OpenSettings()
        {
            if (settings is not null) { settings.Activate(); return; }
            var window = new Window
            {
                Title = "T3 Code 启动伴侣 · 设置", Width = 620, Height = 600,
                MinWidth = 470, MinHeight = 430, WindowStartupLocation = WindowStartupLocation.CenterScreen
            };
            window.Icon = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(trayIcon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            settings = window;
            window.Closed += (_, _) => settings = null;
            var panel = new StackPanel { Margin = new Thickness(26) };
            window.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            void Label(string value, double size, bool heavy = false)
            {
                panel.Children.Add(new TextBlock { Text = value, FontSize = size, TextWrapping = TextWrapping.Wrap,
                    FontWeight = heavy ? FontWeights.SemiBold : FontWeights.Normal, Margin = new Thickness(0, 3, 0, 9) });
            }
            void Toggle(string title, bool initial, Action<bool> apply)
            {
                var box = new CheckBox { Content = title, IsChecked = initial, Margin = new Thickness(0, 3, 0, 10), FontSize = 14 };
                box.Click += (_, _) => apply(box.IsChecked == true);
                panel.Children.Add(box);
            }
            WrapPanel Row()
            {
                var row = new WrapPanel { Margin = new Thickness(0, 0, 0, 9) };
                panel.Children.Add(row); return row;
            }
            void ActionButton(WrapPanel row, string title, Action action)
            {
                var b = new Button { Content = title, Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 8, 5) };
                b.Click += (_, _) => action(); row.Children.Add(b);
            }
            Label("T3  /  启动伴侣", 27, true);
            Label("只在 T3 窗口上播放，不修改 T3 Code 本体。", 13);
            Label($"常规 · {SoftwareUpdate.VersionText}", 18, true);
            var autostart = new CheckBox { Content = "登录 Windows 后自动启动伴侣", Margin = new Thickness(0, 3, 0, 10), FontSize = 14 };
            try { autostart.IsChecked = LaunchAtLogin(); }
            catch (Exception ex) { Note("Login startup read: " + ex.GetType().Name); autostart.IsEnabled = false; }
            autostart.Click += (_, _) =>
            {
                try { SetLaunchAtLogin(autostart.IsChecked == true); }
                catch (Exception ex) { autostart.IsChecked = autostart.IsChecked != true; System.Windows.MessageBox.Show(ex.Message, "无法设置开机启动"); }
            };
            panel.Children.Add(autostart);
            Label("软件更新目录（支持 HTTPS 或 NAS 共享文件夹；留空关闭）", 13);
            var sourceInput = new TextBox { Text = options.UpdateSource ?? "", Margin = new Thickness(0,0,0,6) };
            panel.Children.Add(sourceInput);
            var updateRow = Row();
            ActionButton(updateRow, "保存更新目录", () =>
            {
                try { options.UpdateSource = SoftwareUpdate.ValidateSource(sourceInput.Text); SaveOptions(); sourceInput.Text = options.UpdateSource; CheckUpdate(false); }
                catch (Exception ex) { System.Windows.MessageBox.Show(ex.Message, "更新目录无效"); }
            });
            ActionButton(updateRow, "检查软件更新", () => CheckUpdate(true));
            Label("启动动画", 18, true);
            var introStatus = new TextBlock { Margin = new Thickness(0,0,0,8) };
            panel.Children.Add(introStatus);
            void Refresh() => introStatus.Text = File.Exists(videoPath) ? "当前：自定义 MP4" : "当前：内置双刃动画";
            Refresh();
            var introRow = Row();
            ActionButton(introRow, "选择开屏 MP4…", () => { ChooseIntro(); Refresh(); });
            ActionButton(introRow, "预览", () => { overlay?.Close(); ShowOverlay(0); });
            ActionButton(introRow, "恢复内置", () => { ResetIntro(); Refresh(); });
            Toggle("播放开屏原声", !muted, _ => audio.PerformClick());
            Toggle("Windows 关闭动画时，仍在 T3 播放", options.OverrideMotion, value => { options.OverrideMotion = value; SaveOptions(); });
            Label("动态背景", 18, true);
            Toggle("在 T3 窗口上显示静音动态背景", options.Background, value =>
            { options.Background = value; failedTarget = 0; if (!value) background?.Close(); SaveOptions(); });
            var strength = new TextBlock { Text = $"不透明度：{options.Opacity}%" };
            panel.Children.Add(strength);
            var slider = new Slider { Minimum = 5, Maximum = 45, Value = options.Opacity, TickFrequency = 1, IsSnapToTickEnabled = true,
                Margin = new Thickness(0, 3, 0, 9) };
            var saveSlider = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
            bool pendingSave = false;
            saveSlider.Tick += (_, _) => { saveSlider.Stop(); pendingSave = false; SaveOptions(); };
            window.Closed += (_, _) => { saveSlider.Stop(); if (pendingSave) SaveOptions(); };
            slider.ValueChanged += (_, _) => { options.Opacity = (int)slider.Value; strength.Text = $"不透明度：{options.Opacity}%"; pendingSave = true; saveSlider.Stop(); saveSlider.Start(); };
            panel.Children.Add(slider);
            var bgStatus = new TextBlock { Margin = new Thickness(0,0,0,8) };
            panel.Children.Add(bgStatus);
            void RefreshBg() => bgStatus.Text = File.Exists(loopPath) ? "当前：自定义循环 MP4" : "当前：内置星光背景";
            RefreshBg();
            var bgRow = Row();
            ActionButton(bgRow, "选择循环 MP4…", () => { ChooseLoop(); failedTarget = 0; RefreshBg(); });
            ActionButton(bgRow, "恢复内置背景", () =>
            {
                background?.Close();
                try { File.Delete(loopPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { System.Windows.MessageBox.Show(ex.Message); }
                failedTarget = 0; RefreshBg();
            });
            Label("背景不会接收点击；不需要 T3 获得焦点；其他应用会正常盖住 T3 和背景。", 13);
            window.Show();
        }

        void ShowBackground(nint hwnd)
        {
            var card = new Grid { Background = Brushes.Transparent, IsHitTestVisible = false, Opacity = 0 };
            var window = new Window { WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
                Width = 800, Height = 450, ShowActivated = false, ShowInTaskbar = false,
                AllowsTransparency = true, Topmost = false, Background = Brushes.Transparent,
                Content = card, Title = "T3 动态背景" };
            background = window;
            backgroundTarget = hwnd;
            appliedOpacity = 0;
            backgroundMissingSince = 0;
            backgroundReady = false;
            MediaElement? video = null;
            var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            var reveal = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(120) };
            void Reveal()
            {
                reveal.Stop();
                if (background != window) return;
                backgroundReady = true;
                if (backgroundMissingSince == 0 && IsWindowVisible(hwnd) && !IsIconic(hwnd))
                    ApplyBackgroundAlpha(window);
            }
            reveal.Tick += (_, _) => Reveal();
            window.Closed += (_, _) => { timeout.Stop(); reveal.Stop(); video?.Close(); if (background == window) background = null; };
            void Stars()
            {
                timeout.Stop();
                video?.Close();
                card.Children.Clear();
                var glow = new RadialGradientBrush(Color.FromRgb(119, 80, 255), Color.FromRgb(8, 13, 28))
                { Center = new Point(.22, .35), GradientOrigin = new Point(.22, .35), RadiusX = .72, RadiusY = .85 };
                card.Background = glow;
                reveal.Start();
                glow.BeginAnimation(RadialGradientBrush.CenterProperty,
                    new PointAnimation(new Point(.22,.35), new Point(.72,.60), TimeSpan.FromSeconds(6))
                    { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
                glow.BeginAnimation(RadialGradientBrush.GradientOriginProperty,
                    new PointAnimation(new Point(.22,.35), new Point(.72,.60), TimeSpan.FromSeconds(6))
                    { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
            }
            if (File.Exists(loopPath))
            {
                var player = new MediaElement { LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Close,
                    IsMuted = true, Stretch = Stretch.UniformToFill };
                video = player;
                card.ClipToBounds = true;
                card.Children.Add(player);
                player.MediaOpened += (_, _) => { timeout.Stop(); reveal.Start(); };
                player.MediaFailed += (_, _) => { Note("Loop MP4 failed; using built-in background"); Stars(); };
                player.MediaEnded += (_, _) => { player.Position = TimeSpan.Zero; player.Play(); };
                timeout.Tick += (_, _) => Stars();
            }
            else Stars();

            // WPF owns this per-pixel layered window. Never mix
            // SetLayeredWindowAttributes with its UpdateLayeredWindow renderer.
            var handle = new WindowInteropHelper(window).EnsureHandle();
            DisableWindowTransition(handle);
            const int clickThroughFlags = 0x00080020;
            const int noActivateFlags = 0x08000080;
            SetWindowLong(handle, -20, GetWindowLong(handle, -20) | clickThroughFlags | noActivateFlags);
            if ((GetWindowLong(handle, -20) & (clickThroughFlags | noActivateFlags)) != (clickThroughFlags | noActivateFlags))
            {
                Note("Background styles rejected before show; overlay not displayed");
                failedTarget = hwnd;
                window.Close();
                return;
            }
            // Show transparent first so WPF has created the composition surface.
            // Never fail solely because T3 is temporarily not the foreground window.
            window.Show();
            if ((GetWindowLong(handle, -20) & (clickThroughFlags | noActivateFlags)) != (clickThroughFlags | noActivateFlags))
            {
                Note("Background click-through flags lost after show");
                failedTarget = hwnd;
                window.Close();
                return;
            }
            if (!PositionLayer(handle, hwnd, out string reason))
            {
                Note("Background placement failed: " + reason);
                window.Close();
                return;
            }
            Note("Background positioned; waiting for animation");
            if (video is not null) { timeout.Start(); video.Source = new Uri(loopPath); video.Play(); }
        }

        bool ApplyBackgroundAlpha(Window window)
        {
            byte next = (byte)Math.Round(options.Opacity * 255 / 100.0);
            var handle = new WindowInteropHelper(window).Handle;
            if ((GetWindowLong(handle, -20) & 0x00080020) != 0x00080020) return false;
            if (!backgroundReady || next == appliedOpacity) return true;
            var card = (Grid)window.Content;
            var from = card.Opacity;
            var to = options.Opacity / 100.0;
            card.Opacity = to;
            card.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(160)) { FillBehavior = FillBehavior.Stop });
            appliedOpacity = next;
            return true;
        }

        bool Matches(uint pid)
        {
            if (pid == 0) return false;
            if (matching.TryGetValue(pid, out bool value)) return value;
            value = false;
            try
            {
                using var process = Process.GetProcessById((int)pid);
                string name = process.ProcessName;
                value = explicitName is null
                    ? name.Replace(" ", "").Replace("-", "").ToLowerInvariant()
                        is "t3code" or "t3code(beta)" or "t3codebeta" or "t3desktop"
                    : name.Equals(explicitName, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
            return matching[pid] = value;
        }

        void Note(string message)
        {
            try
            {
                var dir = Path.GetDirectoryName(mediaDir)!;
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, "playback.log");
                var info = new FileInfo(path);
                if (info.Exists && info.Length > 262144) File.Move(path, path + ".old", true);
                File.AppendAllText(path, DateTime.Now.ToString("s") + " " + message + Environment.NewLine);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        menu.Items.Insert(1, new Forms.ToolStripMenuItem("打开播放日志", null, (_, _) =>
        {
            Note("Log opened");
            try { Process.Start(new ProcessStartInfo(Path.Combine(Path.GetDirectoryName(mediaDir)!, "playback.log")) { UseShellExecute = true }); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            { Forms.MessageBox.Show(ex.Message, "无法打开日志"); }
        }));

        void Scan()
        {
            if (overlay is not null && target != 0 && !Position(overlay, target)) overlay.Close();
            var foreground = GetForegroundWindow();
            nint firstVisibleT3 = 0;
            live.Clear();
            var now = Environment.TickCount64;
            if (now >= nextProcessRefresh)
            {
                matching.Clear();
                nextProcessRefresh = now + 5000;
            }
            EnumWindows((hwnd, _) =>
            {
                if (GetWindow(hwnd, 4) != 0) return true;
                GetWindowThreadProcessId(hwnd, out uint pid);
                if (Matches(pid))
                {
                    live.Add((pid, hwnd));
                    if (firstVisibleT3 == 0 && IsWindowVisible(hwnd) && !IsIconic(hwnd)) firstVisibleT3 = hwnd;
                }
                return true;
            }, 0);
            // An existing HWND can disappear from enumeration briefly when Electron
            // switches visibility/ownership. Do not replay until it is truly gone.
            seen.RemoveWhere(x => !IsWindow(x.Item2) || GetWindowThreadProcessId(x.Item2, out uint actualPid) == 0 || actualPid != x.Item1);
            if (!initialized)
            {
                seen.UnionWith(live);
                initialized = true;
                Note($"Companion {SoftwareUpdate.VersionText} ready; existing T3 windows: " + live.Count);
            }
            GetWindowThreadProcessId(foreground, out uint fgPid);
            var key = (fgPid, foreground);
            nint candidate = live.Contains(key) && IsWindowVisible(foreground) && !IsIconic(foreground) ? foreground
                : background is not null && IsWindowVisible(backgroundTarget) && !IsIconic(backgroundTarget)
                    ? backgroundTarget : firstVisibleT3;
            if (candidate != failedTarget) failedTarget = 0;
            if (background is { } activeBackground)
            {
                if (overlay is not null || !options.Background || (candidate != 0 && backgroundTarget != candidate))
                    activeBackground.Close();
                else if (!PositionLayer(new WindowInteropHelper(activeBackground).Handle, backgroundTarget, out _))
                {
                    if (backgroundMissingSince == 0)
                    {
                        backgroundMissingSince = now;
                        var card = (Grid)activeBackground.Content;
                        card.BeginAnimation(UIElement.OpacityProperty, null);
                        card.Opacity = 0;
                        appliedOpacity = 0;
                    }
                    // Preserve the already-open decoder through transient visibility changes.
                    if (!IsWindow(backgroundTarget) || now - backgroundMissingSince > 1500)
                        activeBackground.Close();
                }
                else
                {
                    backgroundMissingSince = 0;
                    if (!ApplyBackgroundAlpha(activeBackground))
                    {
                        Note("Background lost click-through; closing");
                        failedTarget = backgroundTarget;
                        activeBackground.Close();
                    }
                }
            }
            if (overlay is not null || candidate == 0) return;
            GetWindowThreadProcessId(candidate, out uint pid);
            if (seen.Add((pid, candidate)))
            {
                if (options.OverrideMotion || SystemParameters.ClientAreaAnimation)
                {
                    background?.Close();
                    Note("T3 visible window detected");
                    ShowOverlay(candidate);
                    return;
                }
                Note("Auto playback skipped: Windows animation effects are disabled");
            }
            if (options.Background && background is null && candidate != failedTarget && Environment.TickCount64 >= nextBackgroundAttempt)
            {
                nextBackgroundAttempt = Environment.TickCount64 + 1500;
                ShowBackground(candidate);
            }
        }

        void ShowOverlay(nint hwnd)
        {
            bool preview = hwnd == 0;
            Note((preview ? "Manual preview" : "Startup playback") + (File.Exists(videoPath) ? ": MP4" : ": built-in animation"));
            var window = new Window
            {
                WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
                AllowsTransparency = false, ShowActivated = preview, ShowInTaskbar = preview,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Width = 800, Height = 450,
                Topmost = false, Background = System.Windows.Media.Brushes.Black,
                Content = XamlReader.Parse(Scene), Title = "T3 Code 启动动画"
            };
            var content = (Grid)window.Content;
            overlay = window;
            target = hwnd;
            var end = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.3) };
            end.Tick += (_, _) => { end.Stop(); if (overlay == window) window.Close(); };
            window.Closed += (_, _) => { end.Stop(); if (overlay == window) overlay = null; };
            ((Button)content.FindName("Skip")).Click += (_, _) => { Note("Skip button clicked"); window.Close(); };
            window.SourceInitialized += (_, _) =>
            {
                if (preview) return;
                var handle = new WindowInteropHelper(window).Handle;
                DisableWindowTransition(handle);
                SetWindowLong(handle, -20, GetWindowLong(handle, -20) | 0x08000000 | 0x80);
                HwndSource.FromHwnd(handle)?.AddHook((nint _, int message, nint wParam, nint lParam, ref bool handled) =>
                {
                    if (message != 0x0021) return 0; // WM_MOUSEACTIVATE
                    handled = true;
                    return 3; // MA_NOACTIVATE: deliver button click without taking focus.
                });
                Position(window, hwnd);
            };
            void ShowPositioned()
            {
                window.Show();
                if (!preview && !Position(window, hwnd)) { Note("Could not attach to T3 window"); window.Close(); }
            }
            if (File.Exists(videoPath))
            {
                var video = new MediaElement
                {
                    LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Close,
                    Stretch = System.Windows.Media.Stretch.Uniform, IsMuted = muted,
                    IsHitTestVisible = false, Visibility = Visibility.Visible
                };
                content.Children.Insert(0, video);
                foreach (UIElement child in content.Children)
                    if (child != video && child != content.FindName("Skip")) child.Visibility = Visibility.Hidden;
                // Install a dark matte before creating the native window. Avoid showing
                // the built-in scene for a frame before the MP4 controls are in place.
                content.Background = Brushes.Black;
                ShowPositioned();
                if (overlay != window) return;
                var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
                var limit = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
                bool active = true;
                void Fallback()
                {
                    if (!active || overlay != window) return;
                    active = false;
                    timeout.Stop();
                    limit.Stop();
                    video.Close();
                    content.Children.Remove(video);
                    foreach (UIElement child in content.Children) child.Visibility = Visibility.Visible;
                    PlayBuiltIn();
                }
                timeout.Tick += (_, _) => { Note("MP4 timed out; using fallback"); Fallback(); };
                limit.Tick += (_, _) => { limit.Stop(); if (overlay == window) window.Close(); };
                window.Closed += (_, _) => { active = false; timeout.Stop(); limit.Stop(); video.Close(); };
                video.MediaOpened += (_, _) =>
                {
                    if (!active) return;
                    timeout.Stop();
                    Note("MP4 loaded");
                    limit.Start();
                };
                video.MediaFailed += (_, e) => { Note("MP4 playback failed, HRESULT 0x" + (e.ErrorException?.HResult ?? 0).ToString("X8")); Fallback(); };
                video.MediaEnded += (_, _) =>
                {
                    if (!active || overlay != window) return;
                    var fade = new DoubleAnimation(1, 0, TimeSpan.FromSeconds(.25));
                    fade.Completed += (_, _) => { if (overlay == window) window.Close(); };
                    content.BeginAnimation(UIElement.OpacityProperty, fade);
                };
                timeout.Start();
                video.Source = new Uri(videoPath);
                video.Play();
            }
            else { ShowPositioned(); if (overlay == window) PlayBuiltIn(); }

            void PlayBuiltIn()
            {
            Animate(content, "BladeLeft", 0, 0.5);
            Animate(content, "BladeRight", 0.13, 0.5);
            Animate(content, "Brand", 0.9, 0.38);
            var star = (FrameworkElement)content.FindName("Flare");
            var spark = new DoubleAnimationUsingKeyFrames { BeginTime = TimeSpan.FromSeconds(.62) };
            spark.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            spark.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(.15))));
            spark.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(.62))));
            star.BeginAnimation(UIElement.OpacityProperty, spark);
            var exit = new DoubleAnimation(1, 0, TimeSpan.FromSeconds(.38))
            { BeginTime = TimeSpan.FromSeconds(1.55) };
            exit.Completed += (_, _) => { if (overlay == window) window.Close(); };
            content.BeginAnimation(UIElement.OpacityProperty, exit);
            end.Start();
            }
        }

        Scan();
        timer.Start();
        app.Dispatcher.BeginInvoke(() =>
        {
            if (!Array.Exists(args, x => x == "--background" || x == "--exe")) OpenSettings();
            CheckUpdate(false);
        });
        updates.Start();
        try { app.Run(); }
        finally { updates.Stop(); timer.Stop(); icon.Visible = false; icon.Dispose(); }
    }

    private sealed class PlaybackOptions
    {
        public bool Background { get; set; }
        public string? UpdateSource { get; set; }
        public bool OverrideMotion { get; set; }
        public int Opacity { get; set; } = 18;
    }


    private static void Animate(Grid content, string name, double delay, double duration) =>
        ((FrameworkElement)content.FindName(name)).BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromSeconds(duration))
            { BeginTime = TimeSpan.FromSeconds(delay), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });

    private static bool Position(Window overlay, nint hwnd) =>
        PositionLayer(new WindowInteropHelper(overlay).Handle, hwnd, out _);

    private static bool PositionLayer(nint layer, nint target, out string reason)
    {
        if (layer == 0 || !IsWindowVisible(target) || IsIconic(target))
        {
            reason = "target hidden or minimized";
            return false;
        }
        if (DwmGetWindowAttribute(target, 9, out Rect rect, Marshal.SizeOf<Rect>()) != 0
            && !GetWindowRect(target, out rect))
        {
            reason = "could not read target bounds, Win32 " + Marshal.GetLastWin32Error();
            return false;
        }
        if (rect.Right <= rect.Left || rect.Bottom <= rect.Top)
        {
            reason = "invalid target bounds";
            return false;
        }

        // Put the overlay directly above T3, not above the entire desktop.
        // HWND_TOP is the top of the normal band for our non-topmost window.
        // An unrelated topmost predecessor must never promote our overlay.
        nint previous = GetWindow(target, 3); // GW_HWNDPREV
        const uint noActivate = 0x0010;
        const uint noOwnerZOrder = 0x0200;
        uint flags = noActivate | noOwnerZOrder;
        if (previous == layer) flags |= 0x0004; // already adjacent: SWP_NOZORDER
        else if (previous != 0 && (GetWindowLong(previous, -20) & 0x00000008) != 0)
            previous = 0;
        if (GetWindowRect(layer, out Rect current))
        {
            if (current.Left == rect.Left && current.Top == rect.Top) flags |= 0x0002; // SWP_NOMOVE
            if (current.Right - current.Left == rect.Right - rect.Left &&
                current.Bottom - current.Top == rect.Bottom - rect.Top) flags |= 0x0001; // SWP_NOSIZE
            if ((flags & 0x0007) == 0x0007)
            {
                reason = "";
                return true;
            }
        }
        if (!SetWindowPos(layer, previous, rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top, flags))
        {
            reason = "SetWindowPos Win32 " + Marshal.GetLastWin32Error();
            return false;
        }
        reason = "";
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    private delegate bool EnumWindow(nint hwnd, nint data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindow callback, nint data);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint hwnd, uint command);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetWindowRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong(nint hwnd, int index, int value);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, int attr, out Rect rect, int size);

    private static void DisableWindowTransition(nint hwnd)
    {
        int enabled = 1;
        _ = DwmSetWindowAttribute(hwnd, 3, ref enabled, sizeof(int)); // DWMWA_TRANSITIONS_FORCEDISABLED
    }
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int value, int size);

    private const string Scene = """
<Grid xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
      xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" ClipToBounds="True">
  <Grid.Background>
    <RadialGradientBrush>
      <GradientStop Color="#231C55" Offset="0"/>
      <GradientStop Color="#090B19" Offset="0.65"/>
      <GradientStop Color="#03040A" Offset="1"/>
    </RadialGradientBrush>
  </Grid.Background>
  <Viewbox MaxWidth="440" MaxHeight="320" Margin="32">
    <Canvas Width="420" Height="230">
      <Ellipse Canvas.Left="136" Canvas.Top="24" Width="148" Height="148" Stroke="#40B8BAFF"/>
      <Ellipse Canvas.Left="122" Canvas.Top="10" Width="176" Height="176" Stroke="#30B8BAFF" StrokeDashArray="1,7"/>
      <Path x:Name="BladeLeft" Opacity="0" Stroke="#9CE7FF" Data="M58,175 L156,132 259,48 280,41 267,62 163,146 66,181 Z">
        <Path.Fill><LinearGradientBrush StartPoint="0,1" EndPoint="1,0">
          <GradientStop Color="#225EA7FF" Offset="0"/><GradientStop Color="#E9FBFF" Offset="1"/>
        </LinearGradientBrush></Path.Fill>
      </Path>
      <Path x:Name="BladeRight" Opacity="0" Stroke="#DFB5FF" Data="M362,175 L264,132 161,48 140,41 153,62 257,146 354,181 Z">
        <Path.Fill><LinearGradientBrush StartPoint="1,1" EndPoint="0,0">
          <GradientStop Color="#227968FF" Offset="0"/><GradientStop Color="#F3DDFF" Offset="1"/>
        </LinearGradientBrush></Path.Fill>
      </Path>
      <Canvas x:Name="Flare" Opacity="0">
        <Ellipse Canvas.Left="150" Canvas.Top="44" Width="120" Height="120">
          <Ellipse.Fill><RadialGradientBrush>
            <GradientStop Color="#BDE8E3FF" Offset="0"/><GradientStop Color="#00A58CFF" Offset="1"/>
          </RadialGradientBrush></Ellipse.Fill>
        </Ellipse>
        <Path Fill="#FFF8F5FF" Data="M210,66 L216,97 248,104 216,110 210,142 204,110 172,104 204,97 Z"/>
      </Canvas>
      <TextBlock x:Name="Brand" Opacity="0" Canvas.Top="192" Width="420" Text="T3 CODE"
                 TextAlignment="Center" Foreground="#F0F4FF" FontWeight="SemiBold" FontSize="20"/>
    </Canvas>
  </Viewbox>
  <Button x:Name="Skip" Content="跳过" AutomationProperties.Name="跳过启动动画"
          HorizontalAlignment="Right" VerticalAlignment="Top" Margin="16" Padding="12,5"/>
</Grid>
""";
}
