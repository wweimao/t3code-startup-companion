# T3 Code 启动动画伴侣

macOS 版支持使用本地 MP4 作为启动动画。详见 [macOS 版使用和构建说明](macos/README.md)。

面向 Windows 的独立托盘程序。启动 T3 Code 时，在它的前台窗口上方播放约两秒的蓝紫双刃动画，右上角可以跳过。它不修改 T3 Code 文件、不注入进程、不修改网页 DOM、不联网，也不需要管理员权限。当前版本不保留背景动画，不自动注册开机启动。

## 使用

1. 准备 Windows 及 .NET 10 Desktop Runtime（如果从源码构建，安装 .NET 10 SDK）。
2. 从源码目录执行 `dotnet publish -c Release -r win-x64 --self-contained false -o dist`。ARM64 用 `win-arm64`。
3. 运行 dist 中的 T3BootCompanion.exe，再打开 T3 Code。已打开的 T3 Code 不补播，关闭后重新打开才触发。
4. 如果未触发，在 Windows 任务管理器的“详细信息”页查看实际 EXE 文件名，用 `T3BootCompanion.exe --exe "实际文件名.exe"` 启动伴侣。仅应指定 T3 Code 对应程序。
5. 从托盘菜单退出即可停用。减少动态效果时不播放；切到别的程序时，覆盖窗口会撤掉。

## 原理与限制

原参考项目 [Antigravity 开机动画](https://github.com/wynneceles/ai-boot-animations/tree/main/antigravity) 用独立窗口覆盖目标窗口，淡出或让点击穿过透明层，看起来像界面本身在变化。这个伴侣用 Windows 的窗口查询和定位 APIs 实现短时覆盖，淡出后关闭。没有复用参考视频、同人角色、配音或代码。T3 Code 正常更新通常不会影响伴侣；如果进程名或窗口行为变化，使用参数或更新检测逻辑。

源码可在 Linux 上交叉编译；实际 Windows 窗口跟随、缩放、多屏、进程名和托盘行为仍需实机测试。不是 T3 Code 官方组件。
