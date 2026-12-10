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
        string? explicitName = null;
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--exe" && !string.IsNullOrWhiteSpace(args[i + 1]))
            {
                explicitName = Path.GetFileNameWithoutExtension(args[i + 1]);
                break;
            }
        }
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var menu = new Forms.ContextMenuStrip
        {
            ShowImageMargin = true,
            ShowCheckMargin = true,
            Font = new System.Drawing.Font("Segoe UI", 9.5f),
            BackColor = System.Drawing.Color.FromArgb(250, 250, 252),
            Padding = new Forms.Padding(4, 6, 4, 6),
            Renderer = new MacTrayRenderer()
        };
        var icon = new Forms.NotifyIcon
        {
            Icon = trayIcon,
            Text = "T3 Code 启动伴侣",
            ContextMenuStrip = menu,
            Visible = true
        };
        var mediaDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "T3CodeStartupCompanion", "Media");
        var videoPath = Path.Combine(mediaDir, "Startup.mp4");
        var mutePath = Path.Combine(mediaDir, "Muted");
        bool muted = File.Exists(mutePath);
        string loopPath = Path.Combine(mediaDir, "Loop.mp4");
        string optimizedLoopPath = Path.Combine(mediaDir, "Loop.Light.mp4");
        var loopShutdown = new System.Threading.CancellationTokenSource();
        app.Exit += (_, _) => loopShutdown.Cancel();
        bool optimizingLoop = false;
        bool importingLoop = false;
        bool lightPlaybackFailed = false;

        bool HasLightLoop() => File.Exists(loopPath) && File.Exists(optimizedLoopPath) &&
            File.GetLastWriteTimeUtc(optimizedLoopPath) >= File.GetLastWriteTimeUtc(loopPath);

        string optionsPath = Path.Combine(mediaDir, "Options.json");
        var options = new PlaybackOptions();
        try
        {
            if (File.Exists(optionsPath)) options = JsonSerializer.Deserialize<PlaybackOptions>(File.ReadAllText(optionsPath)) ?? options;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        try { options.UpdateSource = SoftwareUpdate.ValidateSource(options.UpdateSource ?? ""); }
        catch (ArgumentException) { options.UpdateSource = ""; }
        options.Opacity = Math.Clamp(options.Opacity, 5, 45);
        Window? settings = null;
        CheckBox? soundToggle = null;
        CheckBox? autostartToggle = null;
        Window? background = null;
        nint backgroundTarget = 0;
        nint failedTarget = 0;
        byte appliedOpacity = 0;
        long nextBackgroundAttempt = 0;
        long backgroundMissingSince = 0;
        bool backgroundReady = false;

        async void OptimizeLoop(Action onChanged)
        {
            if (optimizingLoop || importingLoop || !File.Exists(loopPath)) return;
            static string Snapshot(FileInfo file) => file.Length + "/" + file.LastWriteTimeUtc.Ticks;
            optimizingLoop = true;
            onChanged();
            string pending = Path.Combine(mediaDir, Guid.NewGuid() + ".loop.tmp.mp4");
            try
            {
                string original = Snapshot(new FileInfo(loopPath));
                using (File.Create(pending)) { }
                await LoopOptimizer.RunAsync(loopPath, pending, loopShutdown.Token);
                if (loopShutdown.IsCancellationRequested) return;
                if (Snapshot(new FileInfo(loopPath)) != original)
                    throw new IOException("转换期间原视频发生变化，未替换。");
                background?.Close();
                File.Move(pending, optimizedLoopPath, true);
                options.UseOriginalLoop = false;
                options.StaticBackground = false;
                lightPlaybackFailed = false;
                SaveOptions();
                failedTarget = 0;
                nextBackgroundAttempt = 0;
                Note("Light loop conversion completed");
                Scan();
            }
            catch (OperationCanceledException) when (loopShutdown.IsCancellationRequested) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                Note("Light loop conversion failed: " + ex.GetType().Name);
                if (!loopShutdown.IsCancellationRequested)
                    System.Windows.MessageBox.Show(ex.Message, "未能优化背景视频");
            }
            finally
            {
                optimizingLoop = false;
                try { File.Delete(pending); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                if (!loopShutdown.IsCancellationRequested) onChanged();
            }
        }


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
        async void ChooseIntro(Action? onDone = null)
        {
            using var pick = new Forms.OpenFileDialog { Filter = "MP4 视频|*.mp4", CheckFileExists = true };
            if (pick.ShowDialog() != Forms.DialogResult.OK) return;
            string sourceFile = pick.FileName;
            try
            {
                await System.Threading.Tasks.Task.Run(() =>
                {
                    Directory.CreateDirectory(mediaDir);
                    if (!string.Equals(Path.GetFullPath(sourceFile), videoPath, StringComparison.OrdinalIgnoreCase))
                    {
                        string pending = Path.Combine(mediaDir, Guid.NewGuid() + ".tmp");
                        try { File.Copy(sourceFile, pending); File.Move(pending, videoPath, true); }
                        finally { if (File.Exists(pending)) File.Delete(pending); }
                    }
                });
                onDone?.Invoke();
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
        async void ChooseLoop(Action? onDone = null)
        {
            if (optimizingLoop || importingLoop) return;
            using var pick = new Forms.OpenFileDialog { Filter = "MP4 视频|*.mp4", CheckFileExists = true };
            if (pick.ShowDialog() != Forms.DialogResult.OK) return;
            string sourceFile = pick.FileName;
            importingLoop = true;
            onDone?.Invoke();
            background?.Close();
            try
            {
                if (string.Equals(Path.GetFullPath(sourceFile), loopPath, StringComparison.OrdinalIgnoreCase)) return;
                File.Delete(optimizedLoopPath);
                await System.Threading.Tasks.Task.Run(() =>
                {
                    Directory.CreateDirectory(mediaDir);
                    string pending = Path.Combine(mediaDir, Guid.NewGuid() + ".tmp");
                    try { File.Copy(sourceFile, pending); File.Move(pending, loopPath, true); }
                    finally { if (File.Exists(pending)) File.Delete(pending); }
                });
                failedTarget = 0;
                lightPlaybackFailed = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { System.Windows.MessageBox.Show(ex.Message, "无法保存背景视频"); }
            finally { importingLoop = false; onDone?.Invoke(); }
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
            if (enabled)
            {
                if (string.IsNullOrWhiteSpace(Environment.ProcessPath))
                    throw new InvalidOperationException("无法确定当前程序路径。");
                key.SetValue(runName, $"\"{Environment.ProcessPath}\" --background", RegistryValueKind.String);
            }
            else key.DeleteValue(runName, false);
        }

        // Track real top-level windows rather than Process.MainWindowHandle, which
        // can point at a stale or different Electron window in the same process.
        var seen = new HashSet<(uint, nint)>();
        var live = new HashSet<(uint, nint)>();
        var matching = new Dictionary<uint, bool>();
        Window? overlay = null;
        nint target = 0;
        bool initialized = false;
        Grid? warmIntroScene = null;
        bool checking = false;
        bool ending = false;
        string? lastNotified = null;
        var idleScanInterval = TimeSpan.FromMilliseconds(1000);
        var activeScanInterval = TimeSpan.FromMilliseconds(150);
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = idleScanInterval };
        long nextProcessRefresh = 0;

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

        void OpenLog()
        {
            Note("Log opened");
            try { Process.Start(new ProcessStartInfo(Path.Combine(Path.GetDirectoryName(mediaDir)!, "playback.log")) { UseShellExecute = true }); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            { Forms.MessageBox.Show(ex.Message, "无法打开日志"); }
        }

        // Unified macOS-style tray menu
        var settingsItem = new Forms.ToolStripMenuItem("设置…");
        var previewItem = new Forms.ToolStripMenuItem("预览启动动画", null, (_, _) =>
        {
            if (overlay is not null) overlay.Close();
            ShowOverlay(0);
        });
        var audioItem = new Forms.ToolStripMenuItem("播放开屏声音") { Checked = !muted };
        var updateMenuItem = new Forms.ToolStripMenuItem("检查软件更新…");
        updateMenuItem.Click += (_, _) => CheckUpdate(true);
        var loginItem = new Forms.ToolStripMenuItem("登录时启动");
        var logItem = new Forms.ToolStripMenuItem("打开播放日志", null, (_, _) => OpenLog());
        var quitItem = new Forms.ToolStripMenuItem("退出启动伴侣", null, (_, _) => app.Shutdown());
        settingsItem.Click += (_, _) => OpenSettings();

        void ToggleAudio()
        {
            try
            {
                Directory.CreateDirectory(mediaDir);
                if (muted) File.Delete(mutePath); else File.WriteAllText(mutePath, "");
                muted = !muted;
                audioItem.Checked = !muted;
                if (soundToggle is not null) soundToggle.IsChecked = !muted;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { Forms.MessageBox.Show(ex.Message, "无法保存声音设置"); }
        }
        audioItem.Click += (_, _) => ToggleAudio();

        void SyncLoginControls()
        {
            try
            {
                bool enabled = LaunchAtLogin();
                loginItem.Checked = enabled;
                if (autostartToggle is not null) autostartToggle.IsChecked = enabled;
            }
            catch (Exception ex)
            {
                Note("Login startup read: " + ex.GetType().Name);
                loginItem.Enabled = false;
                if (autostartToggle is not null) autostartToggle.IsEnabled = false;
            }
        }
        loginItem.Click += (_, _) =>
        {
            try { SetLaunchAtLogin(!LaunchAtLogin()); SyncLoginControls(); }
            catch (Exception ex) { System.Windows.MessageBox.Show(ex.Message, "无法设置开机启动"); SyncLoginControls(); }
        };
        menu.Opening += (_, _) => SyncLoginControls();

        menu.Items.Add(settingsItem);
        menu.Items.Add(previewItem);
        menu.Items.Add(audioItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(updateMenuItem);
        menu.Items.Add(loginItem);
        menu.Items.Add(logItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(quitItem);
        icon.DoubleClick += (_, _) => OpenSettings();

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
                if (!string.Equals(options.UpdateSource ?? "", source, StringComparison.Ordinal)) return;
                if (release is null)
                {
                    updateMenuItem.Text = "检查软件更新…";
                    if (interactive) System.Windows.MessageBox.Show("已经是此更新渠道的最新版。", "软件更新");
                    return;
                }
                updateMenuItem.Text = $"安装更新 {release.Version}…";
                if (!interactive)
                {
                    if (lastNotified != release.Version)
                    {
                        lastNotified = release.Version;
                        icon.ShowBalloonTip(5000, "T3 启动伴侣有新版", $"版本 {release.Version}。从托盘菜单选择「安装更新 {release.Version}…」。", Forms.ToolTipIcon.Info);
                    }
                    return;
                }
                shown = System.Windows.MessageBox.Show($"发现新版 {release.Version}。下载并校验后会打开安装向导，设置和视频不会被清除。现在安装？",
                    "软件更新", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes;
                if (!shown) return;
                staged = await System.Threading.Tasks.Task.Run(() => SoftwareUpdate.Stage(source, release));
                if (!string.Equals(options.UpdateSource ?? "", source, StringComparison.Ordinal)) return;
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
        icon.BalloonTipClicked += (_, _) => CheckUpdate(true);
        var updates = new DispatcherTimer { Interval = TimeSpan.FromHours(2) };
        updates.Tick += (_, _) => CheckUpdate(false);

        void OpenSettings()
        {
            if (settings is not null)
            {
                if (soundToggle is not null) soundToggle.IsChecked = !muted;
                SyncLoginControls();
                settings.Activate();
                return;
            }
            var surfaceBrush = new SolidColorBrush(Color.FromRgb(245, 245, 247));
            var cardBrush = Brushes.White;
            var borderBrush = new SolidColorBrush(Color.FromRgb(229, 229, 234));
            var dividerBrush = new SolidColorBrush(Color.FromRgb(236, 236, 240));
            var primaryText = new SolidColorBrush(Color.FromRgb(29, 29, 31));
            var secondaryText = new SolidColorBrush(Color.FromRgb(110, 110, 115));
            var pillBg = new SolidColorBrush(Color.FromRgb(235, 235, 240));
            var uiFont = new FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI");
            var switchTemplate = (ControlTemplate)XamlReader.Parse(MacSwitchTemplate);
            var secondaryBtnStyle = (Style)XamlReader.Parse(MacSecondaryButtonStyle);
            var primaryBtnStyle = (Style)XamlReader.Parse(MacPrimaryButtonStyle);

            var window = new Window
            {
                Title = "T3 Code 启动伴侣 · 设置",
                Width = 540, Height = 640, MinWidth = 480, MinHeight = 460,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Background = surfaceBrush,
                FontFamily = uiFont,
                Foreground = primaryText
            };
            var iconSource = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(trayIcon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            window.Icon = iconSource;
            settings = window;
            window.Closed += (_, _) => { settings = null; soundToggle = null; autostartToggle = null; };

            var root = new StackPanel { Margin = new Thickness(22, 18, 22, 22) };
            window.Content = new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

            // Header card
            var headerGrid = new Grid();
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var appImg = new Image { Source = iconSource, Width = 40, Height = 40, Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(appImg, 0);
            var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            titleStack.Children.Add(new TextBlock { Text = "T3 Code 启动伴侣", FontSize = 17, FontWeight = FontWeights.SemiBold, Foreground = primaryText });
            titleStack.Children.Add(new TextBlock { Text = "独立伴侣，不修改 T3 Code 本体", FontSize = 12, Foreground = secondaryText, Margin = new Thickness(0, 2, 0, 0) });
            Grid.SetColumn(titleStack, 1);
            var versionPill = new Border
            {
                Background = pillBg, CornerRadius = new CornerRadius(10),
                Padding = new Thickness(9, 3, 9, 3), VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = $"v{SoftwareUpdate.VersionText}", FontSize = 11.5, FontWeight = FontWeights.Medium, Foreground = secondaryText }
            };
            Grid.SetColumn(versionPill, 2);
            headerGrid.Children.Add(appImg);
            headerGrid.Children.Add(titleStack);
            headerGrid.Children.Add(versionPill);
            root.Children.Add(new Border
            {
                Background = cardBrush, BorderBrush = borderBrush, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 14, 16, 14),
                Margin = new Thickness(0, 0, 0, 16), Child = headerGrid
            });

            StackPanel AddSection(string title)
            {
                root.Children.Add(new TextBlock
                {
                    Text = title, FontSize = 12.5, FontWeight = FontWeights.SemiBold,
                    Foreground = secondaryText, Margin = new Thickness(6, 0, 0, 6)
                });
                var body = new StackPanel();
                root.Children.Add(new Border
                {
                    Background = cardBrush, BorderBrush = borderBrush, BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(10), Margin = new Thickness(0, 0, 0, 16),
                    Child = body
                });
                return body;
            }
            void AddDivider(StackPanel card) =>
                card.Children.Add(new Border { Height = 1, Background = dividerBrush, Margin = new Thickness(16, 0, 16, 0) });

            void AddRow(StackPanel card, string title, string? subtitle, UIElement right, TextBlock? subtitleRef = null)
            {
                var row = new Grid { Margin = new Thickness(16, 11, 16, 11) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
                left.Children.Add(new TextBlock { Text = title, FontSize = 13.5, Foreground = primaryText });
                if (subtitleRef is not null)
                {
                    subtitleRef.FontSize = 11.5;
                    subtitleRef.Foreground = secondaryText;
                    subtitleRef.Margin = new Thickness(0, 2, 0, 0);
                    subtitleRef.TextWrapping = TextWrapping.Wrap;
                    left.Children.Add(subtitleRef);
                }
                else if (!string.IsNullOrEmpty(subtitle))
                {
                    left.Children.Add(new TextBlock { Text = subtitle, FontSize = 11.5, Foreground = secondaryText, Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap });
                }
                Grid.SetColumn(left, 0);
                if (right is FrameworkElement fe) fe.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(right, 1);
                row.Children.Add(left);
                row.Children.Add(right);
                card.Children.Add(row);
            }

            CheckBox MakeSwitch(bool initial, Action<bool> onChanged)
            {
                var sw = new CheckBox { IsChecked = initial, Template = switchTemplate, Cursor = System.Windows.Input.Cursors.Hand };
                sw.Click += (_, _) => onChanged(sw.IsChecked == true);
                return sw;
            }

            Button MakeButton(string text, Action action, bool primary = false)
            {
                var b = new Button { Content = text, Style = primary ? primaryBtnStyle : secondaryBtnStyle, Margin = new Thickness(6, 0, 0, 0) };
                b.Click += (_, _) => action();
                return b;
            }

            // Section 1: Startup Animation
            var introCard = AddSection("启动动画");
            var introStatus = new TextBlock();
            void RefreshIntro() => introStatus.Text = File.Exists(videoPath) ? "当前：自定义 MP4" : "当前：内置双刃动画";
            RefreshIntro();
            var introButtons = new StackPanel { Orientation = Orientation.Horizontal };
            introButtons.Children.Add(MakeButton("选择 MP4…", () => ChooseIntro(RefreshIntro)));
            introButtons.Children.Add(MakeButton("预览", () => { overlay?.Close(); ShowOverlay(0); }));
            introButtons.Children.Add(MakeButton("恢复默认", () => { ResetIntro(); RefreshIntro(); }));
            AddRow(introCard, "开屏素材", null, introButtons, introStatus);
            AddDivider(introCard);
            soundToggle = MakeSwitch(!muted, _ => ToggleAudio());
            AddRow(introCard, "播放开屏声音", "播放自定义 MP4 时保留原声", soundToggle);
            AddDivider(introCard);
            AddRow(introCard, "无视系统减少动态效果", "Windows 关闭动画时仍在 T3 播放",
                MakeSwitch(options.OverrideMotion, value => { options.OverrideMotion = value; SaveOptions(); }));

            // Section 2: Dynamic Background
            var bgCard = AddSection("动态背景");
            AddRow(bgCard, "在 T3 窗口上显示动态背景", "静音悬浮且不拦截点击，其他窗口会正常遮挡",
                MakeSwitch(options.Background, value => { options.Background = value; failedTarget = 0; if (!value) background?.Close(); SaveOptions(); }));
            AddDivider(bgCard);
            var freezeSwitch = MakeSwitch(options.StaticBackground, value =>
                {
                    options.StaticBackground = value;
                    failedTarget = 0;
                    nextBackgroundAttempt = 0;
                    background?.Close();
                    SaveOptions();
                    Scan();
                });
            AddRow(bgCard, "定格背景（省资源）", "保留背景画面，但不持续播放；不影响开屏动画", freezeSwitch);
            AddDivider(bgCard);
            var bgStatus = new TextBlock();
            Button? chooseLoopButton = null, resetLoopButton = null, optimizeLoopButton = null, swapLoopButton = null;
            void RefreshBg()
            {
                bool busy = optimizingLoop || importingLoop;
                bool sourceExists = File.Exists(loopPath);
                bool canSwap = HasLightLoop();
                bgStatus.Text = optimizingLoop ? "正在生成省资源版，原片仍可播放…" : importingLoop ? "正在导入…"
                    : !sourceExists ? "当前：内置星光背景"
                    : canSwap && !options.UseOriginalLoop && !lightPlaybackFailed ? "当前：省资源循环视频"
                    : "当前：原始循环视频";
                freezeSwitch.IsChecked = options.StaticBackground;
                if (chooseLoopButton is not null) chooseLoopButton.IsEnabled = !busy;
                if (resetLoopButton is not null) resetLoopButton.IsEnabled = !busy && sourceExists;
                if (optimizeLoopButton is not null) optimizeLoopButton.IsEnabled = !busy && sourceExists;
                if (swapLoopButton is not null)
                {
                    swapLoopButton.IsEnabled = !busy && canSwap;
                    swapLoopButton.Content = options.UseOriginalLoop || lightPlaybackFailed ? "用省资源版" : "用原片";
                }
            }
            var bgButtons = new StackPanel { Orientation = Orientation.Horizontal };
            chooseLoopButton = MakeButton("选择 MP4…", () => ChooseLoop(RefreshBg));
            resetLoopButton = MakeButton("恢复内置", () =>
            {
                if (optimizingLoop || importingLoop) return;
                background?.Close();
                try { File.Delete(loopPath); File.Delete(optimizedLoopPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { System.Windows.MessageBox.Show(ex.Message); }
                failedTarget = 0; RefreshBg();
            });
            bgButtons.Children.Add(chooseLoopButton);
            bgButtons.Children.Add(resetLoopButton);
            AddRow(bgCard, "背景素材", null, bgButtons, bgStatus);
            AddDivider(bgCard);
            var loopActions = new StackPanel { Orientation = Orientation.Horizontal };
            optimizeLoopButton = MakeButton("生成省资源版", () => OptimizeLoop(RefreshBg), primary: true);
            swapLoopButton = MakeButton("用原片", () =>
            {
                options.UseOriginalLoop = !options.UseOriginalLoop && !lightPlaybackFailed;
                lightPlaybackFailed = false;
                background?.Close();
                failedTarget = 0;
                nextBackgroundAttempt = 0;
                SaveOptions();
                RefreshBg();
                Scan();
            });
            loopActions.Children.Add(optimizeLoopButton);
            loopActions.Children.Add(swapLoopButton);
            AddRow(bgCard, "循环播放优化", "最多 720p / 24 帧，保留原片，不影响开屏", loopActions);
            RefreshBg();
            AddDivider(bgCard);
            var alphaValue = new TextBlock { Text = $"{options.Opacity}%", FontSize = 12.5, Foreground = secondaryText, Width = 34, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            var slider = new Slider
            {
                Minimum = 5, Maximum = 45, Value = options.Opacity, Width = 150,
                TickFrequency = 1, IsSnapToTickEnabled = true, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0)
            };
            var saveSlider = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
            bool pendingSave = false;
            saveSlider.Tick += (_, _) => { saveSlider.Stop(); pendingSave = false; SaveOptions(); };
            window.Closed += (_, _) => { saveSlider.Stop(); if (pendingSave) SaveOptions(); };
            slider.ValueChanged += (_, _) =>
            {
                options.Opacity = (int)slider.Value;
                alphaValue.Text = $"{options.Opacity}%";
                pendingSave = true; saveSlider.Stop(); saveSlider.Start();
            };
            var sliderPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            sliderPanel.Children.Add(slider);
            sliderPanel.Children.Add(alphaValue);
            AddRow(bgCard, "背景不透明度", "控制动态背景叠加在 T3 上的显色强度", sliderPanel);

            // Section 3: General & Updates
            var genCard = AddSection("通用与更新");
            autostartToggle = MakeSwitch(false, enabled =>
            {
                try { SetLaunchAtLogin(enabled); SyncLoginControls(); }
                catch (Exception ex) { System.Windows.MessageBox.Show(ex.Message, "无法设置开机启动"); SyncLoginControls(); }
            });
            SyncLoginControls();
            AddRow(genCard, "登录 Windows 时自动启动", "随系统静默启动到托盘", autostartToggle);
            AddDivider(genCard);

            var updateBlock = new StackPanel { Margin = new Thickness(16, 11, 16, 12) };
            updateBlock.Children.Add(new TextBlock { Text = "软件更新目录", FontSize = 13.5, Foreground = primaryText });
            updateBlock.Children.Add(new TextBlock { Text = "支持 HTTPS 目录地址或受信任的本机/NAS 共享目录，留空关闭自动检查", FontSize = 11.5, Foreground = secondaryText, Margin = new Thickness(0, 2, 0, 8), TextWrapping = TextWrapping.Wrap });
            var sourceInput = new TextBox
            {
                Text = options.UpdateSource ?? "", FontSize = 12.5, Padding = new Thickness(8, 5, 8, 5),
                BorderBrush = borderBrush, BorderThickness = new Thickness(1), Background = new SolidColorBrush(Color.FromRgb(250, 250, 252))
            };
            updateBlock.Children.Add(sourceInput);
            var updateActions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 9, 0, 0) };
            updateActions.Children.Add(MakeButton("保存目录", () =>
            {
                try { options.UpdateSource = SoftwareUpdate.ValidateSource(sourceInput.Text); SaveOptions(); sourceInput.Text = options.UpdateSource; CheckUpdate(false); }
                catch (Exception ex) { System.Windows.MessageBox.Show(ex.Message, "更新目录无效"); }
            }));
            updateActions.Children.Add(MakeButton("检查更新", () => CheckUpdate(true), primary: true));
            updateBlock.Children.Add(updateActions);
            genCard.Children.Add(updateBlock);
            AddDivider(genCard);
            AddRow(genCard, "诊断日志", "查看启动动画与动态背景的运行记录", MakeButton("打开日志", OpenLog));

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
            bool playingLight = !options.UseOriginalLoop && !lightPlaybackFailed && HasLightLoop();
            bool staticBackground = options.StaticBackground;
            bool frozen = false;
            var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            var reveal = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(120) };
            void Reveal()
            {
                reveal.Stop();
                if (background != window) return;
                backgroundReady = true;
                if (staticBackground && video is not null)
                {
                    video.Pause();
                    frozen = true;
                    Note("Loop MP4 frozen in low-resource mode");
                }
                if (backgroundMissingSince == 0 && IsWindowVisible(hwnd) && !IsIconic(hwnd))
                    ApplyBackgroundAlpha(window);
            }
            reveal.Tick += (_, _) => Reveal();
            window.Closed += (_, _) => { timeout.Stop(); reveal.Stop(); video?.Close(); if (background == window) background = null; };
            void Stars()
            {
                timeout.Stop();
                var previousPlayer = video;
                video = null;
                previousPlayer?.Close();
                card.Children.Clear();
                var glow = new RadialGradientBrush(Color.FromRgb(119, 80, 255), Color.FromRgb(8, 13, 28))
                { Center = new Point(.22, .35), GradientOrigin = new Point(.22, .35), RadiusX = .72, RadiusY = .85 };
                card.Background = glow;
                reveal.Start();
                if (!staticBackground)
                {
                    var shift = new PointAnimation(new Point(.22, .35), new Point(.72, .60), TimeSpan.FromSeconds(6))
                    { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever };
                    Timeline.SetDesiredFrameRate(shift, 24);
                    glow.BeginAnimation(RadialGradientBrush.CenterProperty, shift);
                    glow.BeginAnimation(RadialGradientBrush.GradientOriginProperty, shift);
                }
            }
            void LoopFailed()
            {
                if (playingLight && video is not null)
                {
                    playingLight = false;
                    lightPlaybackFailed = true;
                    Note("Light loop playback failed; retrying original");
                    reveal.Stop();
                    timeout.Stop();
                    video.Close();
                    video.Source = new Uri(loopPath);
                    timeout.Start();
                    video.Play();
                    return;
                }
                Note("Loop MP4 failed; using built-in background");
                Stars();
            }
            if (File.Exists(loopPath))
            {
                var player = new MediaElement { LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Close,
                    IsMuted = true, Stretch = Stretch.UniformToFill };
                video = player;
                card.ClipToBounds = true;
                card.Children.Add(player);
                player.MediaOpened += (_, _) =>
                {
                    if (video != player || background != window) return;
                    timeout.Stop();
                    reveal.Start();
                };
                player.MediaFailed += (_, _) =>
                {
                    if (video != player || background != window) return;
                    LoopFailed();
                };
                player.MediaEnded += (_, _) =>
                {
                    if (video != player || background != window || frozen) return;
                    player.Position = TimeSpan.Zero;
                    player.Play();
                };
                timeout.Tick += (_, _) => LoopFailed();
            }
            else Stars();

            // WPF owns this per-pixel layered window. Never mix
            // SetLayeredWindowAttributes with its UpdateLayeredWindow renderer.
            var handle = new WindowInteropHelper(window).EnsureHandle();
            DisableWindowTransition(handle);
            HwndSource.FromHwnd(handle)?.AddHook((nint _, int message, nint _, nint _, ref bool handled) =>
            {
                if (message == 0x0021) { handled = true; return 3; } // WM_MOUSEACTIVATE -> MA_NOACTIVATE
                return 0;
            });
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
            if (!PositionLayer(handle, hwnd, out string reason, backgroundLayer: true))
            {
                Note("Background placement failed: " + reason);
                window.Close();
                return;
            }
            Note("Background positioned; waiting for animation");
            if (video is not null) { timeout.Start(); video.Source = new Uri(playingLight ? optimizedLoopPath : loopPath); video.Play(); }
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

        void Scan(nint justShown = 0)
        {
            if (overlay is not null && target != 0 && !Position(overlay, target)) overlay.Close();
            var foreground = GetForegroundWindow();
            nint firstVisibleT3 = 0;
            nint firstNewT3 = 0;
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
                    if (IsWindowVisible(hwnd) && !IsIconic(hwnd))
                    {
                        if (firstVisibleT3 == 0) firstVisibleT3 = hwnd;
                        if (firstNewT3 == 0 && !seen.Contains((pid, hwnd))) firstNewT3 = hwnd;
                    }
                }
                return true;
            }, 0);
            // An existing HWND can disappear from enumeration briefly when Electron
            // switches visibility/ownership. Do not replay until it is truly gone.
            seen.RemoveWhere(x => !IsWindow(x.Item2) || GetWindowThreadProcessId(x.Item2, out uint actualPid) == 0 || actualPid != x.Item1);
            if (!initialized)
            {
                firstNewT3 = 0;
                seen.UnionWith(live);
                initialized = true;
                Note($"Companion {SoftwareUpdate.VersionText} ready; existing T3 windows: " + live.Count);
            }
            GetWindowThreadProcessId(foreground, out uint fgPid);
            var key = (fgPid, foreground);
            bool foregroundIsT3 = live.Contains(key) && IsWindowVisible(foreground) && !IsIconic(foreground);
            // Only intro selection prioritizes a new window; keep the proven background stacking policy.
            nint candidate = foregroundIsT3 ? foreground
                : background is not null && IsWindowVisible(backgroundTarget) && !IsIconic(backgroundTarget)
                    ? backgroundTarget : firstVisibleT3;
            GetWindowThreadProcessId(justShown, out uint shownPid);
            var shownKey = (shownPid, justShown);
            nint introTarget = overlay is not null ? 0
                : foregroundIsT3 && !seen.Contains(key) ? foreground
                : live.Contains(shownKey) && !seen.Contains(shownKey) && IsWindowVisible(justShown) && !IsIconic(justShown) ? justShown
                : firstNewT3;
            if (candidate != failedTarget) failedTarget = 0;
            if (background is { } activeBackground)
            {
                if (overlay is not null || !options.Background || (candidate != 0 && backgroundTarget != candidate))
                    activeBackground.Close();
                else if (!PositionLayer(new WindowInteropHelper(activeBackground).Handle, backgroundTarget, out _, backgroundLayer: true))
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
            if (introTarget != 0 && GetWindowThreadProcessId(introTarget, out uint pid) != 0 &&
                seen.Add((pid, introTarget)))
            {
                if (options.OverrideMotion || SystemParameters.ClientAreaAnimation)
                {
                    background?.Close();
                    Note(justShown == introTarget ? "T3 window shown (Windows event)" : "T3 visible window detected (scan)");
                    ShowOverlay(introTarget);
                    return;
                }
                Note("Auto playback skipped: Windows animation effects are disabled");
            }
            if (options.Background && !importingLoop && background is null && candidate != failedTarget && Environment.TickCount64 >= nextBackgroundAttempt)
            {
                nextBackgroundAttempt = Environment.TickCount64 + 1500;
                ShowBackground(candidate);
            }
        }

        void QueueIntroWarmup() => app.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            if (!ending && warmIntroScene is null) warmIntroScene = (Grid)XamlReader.Parse(Scene);
        });

        void ShowOverlay(nint hwnd)
        {
            bool preview = hwnd == 0;
            long started = Environment.TickCount64;
            var content = warmIntroScene ?? (Grid)XamlReader.Parse(Scene);
            warmIntroScene = null;
            QueueIntroWarmup();
            Note((preview ? "Manual preview" : "Startup playback") + (File.Exists(videoPath) ? ": MP4" : ": built-in animation"));
            var window = new Window
            {
                WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
                AllowsTransparency = false, ShowActivated = preview, ShowInTaskbar = preview,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Width = 800, Height = 450,
                Topmost = false, Background = System.Windows.Media.Brushes.Black,
                Content = content, Title = "T3 Code 启动动画"
            };
            overlay = window;
            target = hwnd;
            var end = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.3) };
            end.Tick += (_, _) => { end.Stop(); if (overlay == window) window.Close(); };
            window.Closed += (_, _) => { end.Stop(); if (overlay == window) overlay = null; };
            ((Button)content.FindName("Skip")).Click += (_, _) => { Note("Skip button clicked"); window.Close(); };
            window.SourceInitialized += (_, _) =>
            {
                var handle = new WindowInteropHelper(window).Handle;
                HwndSource.FromHwnd(handle)?.AddHook((nint _, int message, nint wParam, nint lParam, ref bool handled) =>
                {
                    if (preview || message != 0x0021) return 0; // WM_MOUSEACTIVATE
                    handled = true;
                    return 3; // MA_NOACTIVATE: deliver button click without taking focus.
                });
                if (preview) return;
                DisableWindowTransition(handle);
                SetWindowLong(handle, -20, GetWindowLong(handle, -20) | 0x08000000 | 0x80);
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
                    Note($"MP4 loaded (+{Environment.TickCount64 - started} ms from overlay request)");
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

        // React on foreground changes with coalesced Render-priority dispatch so
        // focusing T3 immediately places the background above T3 and leaving T3
        // immediately demotes it beneath the newly focused window.
        bool foregroundSyncQueued = false;
        WinEventProc foregroundHookProc = (_, _, _, _, _, _, _) =>
        {
            if (foregroundSyncQueued || background is null || overlay is not null || !options.Background)
                return;
            foregroundSyncQueued = true;
            app.Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
            {
                foregroundSyncQueued = false;
                if (background is { } active && overlay is null && options.Background) Scan();
            });
        };
        nint foregroundHook = SetWinEventHook(0x0003, 0x0003, 0, foregroundHookProc, 0, 0, 0x0002);

        // EVENT_OBJECT_SHOW for a top-level T3 window avoids waiting for the
        // dispatcher polling tick. Limit the hook to real, unplayed app windows.
        WinEventProc windowShownProc = (_, _, hwnd, idObject, idChild, _, _) =>
        {
            if (ending || !initialized || hwnd == 0 || idObject != 0 || idChild != 0 ||
                !IsWindowVisible(hwnd) || IsIconic(hwnd) || GetAncestor(hwnd, 2) != hwnd || GetWindow(hwnd, 4) != 0)
                return;
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (seen.Contains((pid, hwnd)) || !Matches(pid)) return;
            app.Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
            {
                if (!ending && overlay is null && !seen.Contains((pid, hwnd))) Scan(hwnd);
            });
        };
        nint windowShownHook = SetWinEventHook(0x8002, 0x8002, 0, windowShownProc, 0, 0, 0x0002);
        if (windowShownHook == 0) Note("Window show hook unavailable; using polling");
        QueueIntroWarmup();

        _ = System.Threading.Tasks.Task.Run(SoftwareUpdate.CleanupStaleStaging);
        Scan();
        // New-window detection is event-driven. Keep the rapid fallback only
        // while a layer needs position tracking, or if the show hook failed.
        void RefreshScanCadence()
        {
            var interval = windowShownHook == 0 || overlay is not null || background is not null
                ? activeScanInterval : idleScanInterval;
            if (timer.Interval != interval) timer.Interval = interval;
        }
        RefreshScanCadence();
        timer.Tick += (_, _) => { Scan(); RefreshScanCadence(); };
        timer.Start();
        var settingsWait = System.Threading.ThreadPool.RegisterWaitForSingleObject(showSignal, (_, _) =>
        {
            if (app.Dispatcher.HasShutdownStarted) return;
            app.Dispatcher.BeginInvoke(DispatcherPriority.Normal, () => { if (!ending) OpenSettings(); });
        }, null, System.Threading.Timeout.Infinite, executeOnlyOnce: false);
        app.Dispatcher.BeginInvoke(() =>
        {
            if (!Array.Exists(args, x => x == "--background" || x == "--exe")) OpenSettings();
            CheckUpdate(false);
        });
        updates.Start();
        try { app.Run(); }
        finally
        {
            settingsWait.Unregister(null);
            if (foregroundHook != 0) UnhookWinEvent(foregroundHook);
            if (windowShownHook != 0) UnhookWinEvent(windowShownHook);
            GC.KeepAlive(windowShownProc);
            GC.KeepAlive(foregroundHookProc);
            updates.Stop();
            timer.Stop();
            icon.Visible = false;
            icon.Dispose();
        }
    }

    private sealed class PlaybackOptions
    {
        public bool Background { get; set; }
        public bool StaticBackground { get; set; }
        public bool UseOriginalLoop { get; set; }
        public string? UpdateSource { get; set; }
        public bool OverrideMotion { get; set; }
        public int Opacity { get; set; } = 18;
    }

    private sealed class MacTrayColorTable : Forms.ProfessionalColorTable
    {
        public override System.Drawing.Color MenuItemSelected => System.Drawing.Color.FromArgb(232, 240, 254);
        public override System.Drawing.Color MenuItemBorder => System.Drawing.Color.FromArgb(210, 227, 252);
        public override System.Drawing.Color ToolStripDropDownBackground => System.Drawing.Color.FromArgb(250, 250, 252);
        public override System.Drawing.Color ImageMarginGradientBegin => System.Drawing.Color.FromArgb(250, 250, 252);
        public override System.Drawing.Color ImageMarginGradientMiddle => System.Drawing.Color.FromArgb(250, 250, 252);
        public override System.Drawing.Color ImageMarginGradientEnd => System.Drawing.Color.FromArgb(250, 250, 252);
        public override System.Drawing.Color SeparatorDark => System.Drawing.Color.FromArgb(229, 229, 234);
        public override System.Drawing.Color SeparatorLight => System.Drawing.Color.Transparent;
        public override System.Drawing.Color MenuBorder => System.Drawing.Color.FromArgb(216, 216, 222);
    }

    private sealed class MacTrayRenderer : Forms.ToolStripProfessionalRenderer
    {
        public MacTrayRenderer() : base(new MacTrayColorTable()) { RoundedEdges = true; }
    }

    private static void Animate(Grid content, string name, double delay, double duration) =>
        ((FrameworkElement)content.FindName(name)).BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromSeconds(duration))
            { BeginTime = TimeSpan.FromSeconds(delay), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });

    private static bool Position(Window overlay, nint hwnd) =>
        PositionLayer(new WindowInteropHelper(overlay).Handle, hwnd, out _);

    private static bool PositionLayer(nint layer, nint target, out string reason, bool backgroundLayer = false)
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

        const uint noActivate = 0x0010;
        const uint noOwnerZOrder = 0x0200;
        const int exTopmost = 0x00000008;
        bool isTargetForeground = backgroundLayer && GetForegroundWindow() == target;
        bool isLayerTopmost = (GetWindowLong(layer, -20) & exTopmost) != 0;

        // When T3 is no longer foreground, immediately demote our layer out of the topmost
        // band so other apps cleanly cover both T3 and the background.
        if (!isTargetForeground && isLayerTopmost)
        {
            if (!SetWindowPos(layer, (nint)(-2), 0, 0, 0, 0, noActivate | noOwnerZOrder | 0x0001 | 0x0002))
            {
                reason = "Background demotion failed: " + Marshal.GetLastWin32Error();
                return false;
            }
            isLayerTopmost = false;
        }

        // Find the first visible window above target (skipping invisible IME/helper windows).
        nint previous = GetWindow(target, 3); // GW_HWNDPREV
        for (int steps = 0; steps < 256 && previous != 0 && previous != layer && !IsWindowVisible(previous); steps++)
            previous = GetWindow(previous, 3);

        uint flags = noActivate | noOwnerZOrder;
        nint insertAfter = previous;
        if (isTargetForeground)
        {
            // When T3 is the active foreground window, HWND_TOP with SWP_NOACTIVATE can
            // leave an unowned WS_EX_NOACTIVATE overlay behind T3. Place it at the bottom
            // of the topmost band (below any existing topmost window, or HWND_TOPMOST)
            // so it reliably stays above T3 while T3 has focus.
            if (previous == layer)
            {
                if (isLayerTopmost) flags |= 0x0004;
                else insertAfter = (nint)(-1); // Never try to insert a window after itself.
            }
            else if (previous != 0 && (GetWindowLong(previous, -20) & exTopmost) != 0)
                insertAfter = previous;
            else
                insertAfter = (nint)(-1); // HWND_TOPMOST
        }
        else
        {
            // Put the overlay directly above background T3 and below whatever covers T3.
            if (previous == layer) flags |= 0x0004; // already adjacent: SWP_NOZORDER
            else if (previous != 0 && (GetWindowLong(previous, -20) & exTopmost) != 0)
                insertAfter = 0; // HWND_TOP of normal band
        }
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
        if (!SetWindowPos(layer, insertAfter, rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top, flags))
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
    private delegate void WinEventProc(nint hook, uint eventType, nint hwnd, int idObject, int idChild, uint thread, uint time);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindow callback, nint data);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint hwnd, uint command);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetWindowRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong(nint hwnd, int index, int value);
    [DllImport("user32.dll")] private static extern nint SetWinEventHook(uint min, uint max, nint module, WinEventProc callback, uint process, uint thread, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(nint hook);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, int attr, out Rect rect, int size);

    private static void DisableWindowTransition(nint hwnd)
    {
        int enabled = 1;
        _ = DwmSetWindowAttribute(hwnd, 3, ref enabled, sizeof(int)); // DWMWA_TRANSITIONS_FORCEDISABLED
    }
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int value, int size);

    private const string MacSwitchTemplate = """
<ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                 xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="CheckBox">
  <Border x:Name="Track" Width="38" Height="22" CornerRadius="11" Background="#D1D1D6" SnapsToDevicePixels="True">
    <Border x:Name="Thumb" Width="18" Height="18" CornerRadius="9" Background="White"
            HorizontalAlignment="Left" Margin="2,0,0,0">
      <Border.Effect>
        <DropShadowEffect BlurRadius="3" ShadowDepth="1" Opacity="0.18"/>
      </Border.Effect>
    </Border>
  </Border>
  <ControlTemplate.Triggers>
    <Trigger Property="IsChecked" Value="True">
      <Setter TargetName="Track" Property="Background" Value="#007AFF"/>
      <Setter TargetName="Thumb" Property="HorizontalAlignment" Value="Right"/>
      <Setter TargetName="Thumb" Property="Margin" Value="0,0,2,0"/>
    </Trigger>
    <Trigger Property="IsEnabled" Value="False">
      <Setter TargetName="Track" Property="Opacity" Value="0.45"/>
    </Trigger>
  </ControlTemplate.Triggers>
</ControlTemplate>
""";

    private const string MacSecondaryButtonStyle = """
<Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
       xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="Button">
  <Setter Property="Foreground" Value="#1D1D1F"/>
  <Setter Property="FontSize" Value="12"/>
  <Setter Property="Padding" Value="11,4.5"/>
  <Setter Property="Cursor" Value="Hand"/>
  <Setter Property="Template">
    <Setter.Value>
      <ControlTemplate TargetType="Button">
        <Border x:Name="Bg" Background="White" BorderBrush="#D1D1D6" BorderThickness="1" CornerRadius="6" Padding="{TemplateBinding Padding}">
          <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
        </Border>
        <ControlTemplate.Triggers>
          <Trigger Property="IsMouseOver" Value="True">
            <Setter TargetName="Bg" Property="Background" Value="#F2F2F7"/>
          </Trigger>
          <Trigger Property="IsPressed" Value="True">
            <Setter TargetName="Bg" Property="Background" Value="#E5E5EA"/>
          </Trigger>
        </ControlTemplate.Triggers>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>
""";

    private const string MacPrimaryButtonStyle = """
<Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
       xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="Button">
  <Setter Property="Foreground" Value="White"/>
  <Setter Property="FontSize" Value="12"/>
  <Setter Property="FontWeight" Value="Medium"/>
  <Setter Property="Padding" Value="12,4.5"/>
  <Setter Property="Cursor" Value="Hand"/>
  <Setter Property="Template">
    <Setter.Value>
      <ControlTemplate TargetType="Button">
        <Border x:Name="Bg" Background="#007AFF" CornerRadius="6" Padding="{TemplateBinding Padding}">
          <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
        </Border>
        <ControlTemplate.Triggers>
          <Trigger Property="IsMouseOver" Value="True">
            <Setter TargetName="Bg" Property="Background" Value="#0066D6"/>
          </Trigger>
          <Trigger Property="IsPressed" Value="True">
            <Setter TargetName="Bg" Property="Background" Value="#0055B3"/>
          </Trigger>
        </ControlTemplate.Triggers>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>
""";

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
