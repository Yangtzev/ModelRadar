# 模型智商雷达

Windows 11 托盘工具。把鼠标悬停在托盘图标上，就能在屏幕右下角查看 Gemini 或 GPT 的评分热力表。下拉菜单按当前榜单列出模型，两类模型的勾选分别保存。

榜单展示满分 150 的基准测试成绩、参考费用和耗时。当前榜单每 30 分钟检查一次更新，也可以点浮窗中的刷新按钮。离线时可使用上次同步的数据或随程序提供的快照。数据来源为 [Gemini Radar](https://geminiradar.com/model-iq/) 和 [Codex Radar](https://codexradar.com/#iq)。

## 构建

在 Windows 11 上，使用 PowerShell 7 或已允许执行本地脚本的 Windows PowerShell 5.1 进入项目目录。构建使用 Windows 自带的 .NET Framework C# 编译器，无需额外安装 .NET SDK 或下载 NuGet 包。

```powershell
.\build.ps1
```

`dist` 目录会生成 `ModelRadar.exe` 和 `ModelRadar-Setup-1.0.1.exe`。安装程序面向当前 Windows 用户，会创建开始菜单快捷方式和卸载入口。安装程序未签名。

可选的桌面检查会短暂打开测试浮窗，在 `dist/smoke` 中保存测试偏好和截图。

```powershell
.\build.ps1 -Check
```

## 目录

- `src/app` 包含托盘注册、悬停交互、偏好存储、程序图标和桌面检查。
- `src/ui` 包含浮窗、热力表和模型多选菜单。
- `src/data` 包含榜单读取、本地缓存和随程序提供的快照。
- `src/installer` 包含安装、覆盖更新和卸载逻辑。

如果需要修改图标，可以调整 `src/app/make-icon.py` 并用装有 Pillow 的 Python 重新生成 ICO。常规构建直接使用项目中的图标文件。
# ModelRadar
