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
        if (!created) return;
        string? explicitName = args.Length == 2 && args[0] == "--exe"
            ? Path.GetFileNameWithoutExtension(args[1]) : null;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var icon = new Forms.NotifyIcon
        {
            Icon = System.Drawing.SystemIcons.Application,
            Text = "T3 Code 启动动画",
            ContextMenuStrip = new Forms.ContextMenuStrip(),
            Visible = true
        };
        var menu = icon.ContextMenuStrip!;
        menu.Items.Add("退出启动动画伴侣", null, (_, _) => app.Shutdown());
        var seen = new HashSet<(int, long)>();
        var live = new HashSet<(int, long)>();
        Window? overlay = null;
        nint target = 0;
        bool initialized = false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) => Scan();

        void Scan()
        {
            if (overlay is not null && !Position(overlay, target)) overlay.Close();
            nint foreground = GetForegroundWindow();
            live.Clear();
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                try
                {
                    string name = process.ProcessName;
                    if (!(explicitName is null
                        ? name.Equals("T3 Code", StringComparison.OrdinalIgnoreCase)
                            || name.Equals("T3 Code (Beta)", StringComparison.OrdinalIgnoreCase)
                            || name.Equals("T3Code", StringComparison.OrdinalIgnoreCase)
                        : name.Equals(explicitName, StringComparison.OrdinalIgnoreCase))) continue;
                    var key = (process.Id, process.StartTime.ToUniversalTime().Ticks);
                    live.Add(key);
                    nint hwnd = process.MainWindowHandle;
                    if (!initialized) { seen.Add(key); continue; }
                    if (hwnd == 0 || hwnd != foreground || IsIconic(hwnd) || !IsWindowVisible(hwnd)) continue;
                    if (!seen.Add(key) || overlay is not null || !SystemParameters.ClientAreaAnimation) continue;
                    ShowOverlay(hwnd);
                }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // The process can exit or deny inspection between enumeration and the next read.
                }
            }
            seen.IntersectWith(live);
            initialized = true;
        }

        void ShowOverlay(nint hwnd)
        {
            var window = new Window
            {
                WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
                AllowsTransparency = true, ShowActivated = false, ShowInTaskbar = false,
                Topmost = true, Background = System.Windows.Media.Brushes.Transparent,
                Content = XamlReader.Parse(Scene), Title = "T3 Code 启动动画"
            };
            var content = (Grid)window.Content;
            overlay = window;
            target = hwnd;
            var end = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.3) };
            end.Tick += (_, _) => { end.Stop(); if (overlay == window) window.Close(); };
            window.Closed += (_, _) => { end.Stop(); if (overlay == window) overlay = null; };
            ((Button)content.FindName("Skip")).Click += (_, _) => window.Close();
            window.SourceInitialized += (_, _) =>
            {
                var handle = new WindowInteropHelper(window).Handle;
                SetWindowLong(handle, -20, GetWindowLong(handle, -20) | 0x08000000 | 0x80);
                Position(window, hwnd);
            };
            window.Show();
            if (!Position(window, hwnd)) { window.Close(); return; }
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

        Scan();
        timer.Start();
        try { app.Run(); }
        finally { timer.Stop(); icon.Visible = false; icon.Dispose(); }
    }

    private static void Animate(Grid content, string name, double delay, double duration) =>
        ((FrameworkElement)content.FindName(name)).BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromSeconds(duration))
            { BeginTime = TimeSpan.FromSeconds(delay), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });

    private static bool Position(Window overlay, nint hwnd)
    {
        nint overlayHandle = new WindowInteropHelper(overlay).Handle;
        var foreground = GetForegroundWindow();
        if ((foreground != hwnd && foreground != overlayHandle) || !IsWindowVisible(hwnd) || IsIconic(hwnd))
            return false;
        if (DwmGetWindowAttribute(hwnd, 9, out Rect rect, Marshal.SizeOf<Rect>()) != 0
            && !GetWindowRect(hwnd, out rect)) return false;
        return rect.Right > rect.Left && rect.Bottom > rect.Top
            && SetWindowPos(overlayHandle, new nint(-1), rect.Left, rect.Top,
                rect.Right - rect.Left, rect.Bottom - rect.Top, 0x0010 | 0x0200);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong(nint hwnd, int index, int value);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, int attr, out Rect rect, int size);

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
