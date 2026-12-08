# T3 Code 启动动画伴侣（macOS）

独立的 Swift / AppKit 菜单栏应用。T3 Code 启动并显示前台窗口时，按原画幅播放包内的启动视频。右上角可以跳过，切换应用时视频会收起。应用遵循 macOS 的「减少动态效果」设置。如果包内没有可播放的视频，会使用约 2.2 秒的蓝紫双刃动画。

## 使用

1. 解压 `T3CodeStartupCompanion-macOS.zip`，打开 `T3 Code Startup Companion.app`。菜单栏会出现星光图标。
2. 启动 T3 Code。如果 T3 Code 已打开，先让它处于前台，再选星光菜单中的「在 T3 Code 窗口预览」，无需重启。
3. 星光菜单中的「播放动画声音」可以开关视频原声。选择「退出启动动画伴侣」即可停用。

应用支持 macOS 13 及以上，包含 Apple 芯片和 Intel 两种架构。安装包使用本机临时签名，面向本机运行。默认监听 T3 Code Beta 已验证的应用标识 `com.t3tools.t3code`。其它发行版若使用不同标识，可以从终端传入对应的 `--bundle-id`。

```bash
open -a "/path/to/T3 Code Startup Companion.app" --args --bundle-id com.example.t3code
```

伴侣通过 WindowServer 的窗口位置和应用标识放置独立覆盖窗口。运行无需管理员权限、辅助功能权限或录屏权限，也无需联网。启动后 25 秒内出现前台窗口才会自动播放。只想预览时，可以直接使用菜单栏命令。

## 构建与演示视频

从仓库内的 `t3code-startup-companion/` 目录运行以下命令。构建需要 Xcode 命令行工具。`build.sh` 默认将本地的 `macos/Media/Startup.mp4` 封装进应用。也可以指定任意本地 MP4 文件。

```bash
bash macos/build.sh
bash macos/build.sh "/path/to/startup.mp4"
```

产物在 `macos/dist/`。旧版内置双刃动画的 7 秒演示仍可用 `bash macos/render-demo.sh` 生成，需要 ffmpeg。
