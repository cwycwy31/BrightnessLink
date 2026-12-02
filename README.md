# 亮度联动 BrightnessLink

一个滑块，同时调**笔记本内置屏背光**和**外接显示器亮度**，改任意一边另一边自动跟着变。

Windows 本身没有跨屏统一亮度：内置屏走 WMI（`WmiMonitorBrightnessMethods`），外接屏走显示器的 DDC/CI 通道，两套完全独立，所以平时只能分开调。这个小工具把两条通道接在同一个控件上。

![界面](assets/screenshot.jpg)

## 功能

- **单滑块同步**：拖动滑块，内置屏和外接屏一起变。
- **双向联动**：用 Fn 亮度键、Windows 自带的亮度条调内置屏时，外接屏自动跟随；在外接屏上调整也会反向同步回内置屏。
- **外接屏补偿**：`-30% ~ +30%` 校准。同样的百分比，不同显示器的观感亮度不一样（面板类型、背光曲线都不同），用这一项对齐；值保存在注册表，下次自动沿用。
- **托盘常驻**：关窗口不退出，缩到托盘；右键菜单可打开面板、开关联动、开关开机自启、退出。
- **二次启动唤出面板**：程序已在托盘时，再双击快捷方式会把面板叫到前台，而不是静默退出。
- **开机自启**：注册为计划任务，登录即启动，最高权限运行；不限运行时长、电池模式下也启动。程序被杀掉/崩溃后下次登录同样会拉起。
- **日志**：与 exe 同目录的 `log.txt`，记录读写结果，方便排查。

## 原理

| 屏幕 | 通道 | 说明 |
| --- | --- | --- |
| 笔记本内置屏 | WMI `root\wmi` → `WmiMonitorBrightness` / `WmiMonitorBrightnessMethods.WmiSetBrightness` | **写入必须管理员权限**，普通权限会 `拒绝访问`，所以程序要以管理员身份运行 |
| 外接显示器 | DDC/CI：`dxva2.dll` 的 `GetPhysicalMonitorsFromHMONITOR` + `GetMonitorBrightness` / `SetMonitorBrightness` | 依赖显示器开启 DDC/CI；部分显示器只支持写、读不回来 |

联动逻辑在后台线程里跑：约 40ms 一轮，内置屏写入节流 90ms、外接屏 500ms 一档，松手动滑块时立刻写终值。读到某一侧变化超过 2% 且距上次写入超过 900ms，就判定为「用户在调另一边」，把新值写到对侧。

## 已知限制

- 外接屏从下指令到肉眼看到变化约 **0.3–0.6 秒**，是显示器固件自身的亮度渐变，软件消不掉；内置屏是即时的。
- 少数显示器不支持 DDC/CI 读回亮度，此时界面用「最后一次写入值」显示，联动只能单向（内置屏 → 外接屏）。
- 未签名 exe，首次从资源管理器启动可能弹「Windows 已保护你的电脑」或「打开文件-安全警告」，点「更多信息 → 仍要运行」即可；之后从计划任务启动不会再弹。
- 需要 .NET Framework 4.x（Windows 10/11 自带）。

## 编译

只依赖 .NET Framework 自带的 `csc.exe`，不需要 Visual Studio：

```powershell
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:winexe `
  /win32icon:assets\sun.ico /out:BrightnessLink.exe `
  /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Management.dll `
  src\BrightnessLink.cs
```

或直接跑 `build.ps1`。

## 使用

1. 编译出 `BrightnessLink.exe`，双击（需要管理员权限；建议右键 →「以管理员身份运行」或给快捷方式勾上「以管理员身份运行」）。
2. 首次启动勾选联动后，程序会自动创建计划任务 `BrightnessLink` 用于开机自启；托盘菜单里可以关掉。
3. 用「外接屏补偿」的 `−` / `+` 把两块屏调到观感一致。

## 卸载

1. 托盘菜单 → 退出。
2. 删除 `BrightnessLink.exe` 及其 `log.txt`。
3. 任务计划程序里删除任务 `BrightnessLink`。

## 目录

```
src/BrightnessLink.cs   全部源码（单文件，约 860 行）
assets/sun.ico          程序与托盘图标
assets/screenshot.jpg   界面截图
build.ps1               编译脚本
```

## License

MIT
