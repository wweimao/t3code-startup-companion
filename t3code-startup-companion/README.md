# T3 Code 启动动画伴侣

独立的启动伴侣，不修改 T3 Code 本体。当前发布包含 **Windows 1.5.1** 和 **[macOS 1.5.0](macos/README.md)**。

## Windows 安装和使用

下载 Releases 里的 x64 安装包（Windows 10/11）。覆盖安装前请从系统托盘退出旧伴侣。安装包自带 .NET 桌面运行时，无需管理员权限或另装 .NET。开机启动、桌面快捷方式、背景和更新选项在托盘菜单及设置中。

- 用托盘菜单的「预览启动动画」随时试播。启动 T3 Code 时，可自动检测新窗口，即使窗口没有焦点也可以播放。播放在独立覆盖层上，不抢走窗口焦点。
- 1.5.1 在背景画面准备好后淡入，减少切换窗口或开始播放时的闪烁。切换焦点时保留媒体实例，避免不必要的重新加载。
- 可用 `--exe "实际文件名.exe"` 指定目标进程文件名。只应指定 T3 Code。尊重系统减少动态效果设置，也保留仅针对本伴侣的覆盖选项。
- Windows 构建与安装包完整性已验证；真实窗口切换、多屏、缩放、显卡渲染与登录自动启动尚待原生 Windows 实机确认。

## 程序更新

Windows 使用签名的 `windows-x64.json`、`windows-x64.json.sig` 和对应安装包。伴侣会检查是否有新版，验证清单签名与安装包哈希，在用户确认后安装并重启伴侣。无需重启电脑。

这个 GitHub 仓库是私有的。登录 GitHub 可以手动下载 Release；当前伴侣不能直接登录私有 GitHub。若需要应用内接收更新，请把相应发布文件放到可访问的只读共享目录或 HTTPS 发布目录，然后在伴侣里配置地址。

## 从源代码构建 Windows

需要 .NET 10 SDK 和 NSIS 3.x。在本目录执行：

```sh
dotnet publish -c Release -r win-x64 --self-contained true -o payload
makensis setup.nsi
```

如运行时依赖更改，请同步更新 `uninstall-files.nsh`。Mac 构建见 [macOS 源码说明](macos/README.md)。
