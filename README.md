# GestureSpire —— 《杀戮尖塔2》手势控制模组

用摄像头和手势来玩《杀戮尖塔2》：食指指向移动选择、剪刀确定、交叉手指取消、握拳或捏合思考暂停、张开手掌结束回合 / 前进 / 跳过奖励。

摄像头采集、手部检测、关键点识别和所有游戏操作全部在本机游戏进程内完成（C# 实现），**不联网、不上传任何画面、不启动任何外部程序**。

> 非官方模组，与 Mega Crit 无关。

## 下载安装

1. 到本仓库的 **Releases** 页面下载最新的 `GestureSpire-vX.Y.Z.zip`。
2. 完全退出游戏，把压缩包里的整个 `GestureSpire` 文件夹复制到游戏的 `mods` 文件夹
   （Steam 库 → 右键《Slay the Spire 2》→ 管理 → 浏览本地文件 → `mods`，没有就新建一个）。
3. 启动游戏。进入主菜单后左上角会出现 `手势识别：开 / 关` 和 `设置 (F7)` 两个按钮，摄像头就绪后自动进入手势模式。
4. 首次运行时 Windows 可能询问摄像头权限，请允许。

卸载：退出游戏后删除 `mods\GestureSpire` 文件夹即可。

更多说明见 [安装与使用说明.txt](安装与使用说明.txt) 与 [简介.txt](简介.txt)。

## 手势说明

| 手势 | 作用 |
|---|---|
| 食指指向 左 / 右 / 上 / 下 | 慢慢移动选中目标（指住方向约 0.3 秒走第一步，之后每约 0.55 秒走一步） |
| 剪刀（食指 + 中指比 V） | 确定：点按钮、选牌、确认目标；选定需要目标的牌/药水后保持剪刀约 0.35 秒会自动确定当前目标 |
| 食指与中指交叉或并拢重叠 | 取消 / 返回 |
| 握拳 或 捏合（拇指 + 食指） | 思考 / 暂停：不移动、不触发任何操作 |
| 张开手掌按住约 0.4 秒 | 战斗：结束回合；奖励结算 / 商店离开 / 休息点 / 事件 / 宝箱等：前进 / 继续；卡牌奖励选牌界面：跳过选牌；奖励列表：跳过剩余奖励 |

进入 / 退出手势模式：

- 启动后摄像头就绪自动进入手势模式；
- 左上角 `手势识别：开 · 点此退出 / 关 · 点此进入` 按钮（鼠标可点，手势模式下可用焦点选中后按剪刀）；
- `F8` 进入手势模式，`F9` 退出，`F7` 打开设置面板；
- 手势模式中使用实体鼠标 / 键盘会临时让出鼠标（约 1.5 秒无鼠标操作后自动恢复）；
- 手离开画面约 2.5 秒会自动退出手势模式。

界面 HUD 只有选中目标的彩色焦点框和左上角两个按钮。焦点框颜色：绿=食指指向，金=剪刀确定，蓝=交叉取消，紫=思考中，橙=张开手掌可执行（带圆形进度弧），红=未识别，白=其他状态。

## 功能细节

- **战斗焦点范围**：空闲时焦点只在手牌、药水、结束回合按钮、左上角按钮之间移动，不会选到敌人、自己、Boss 图标、层数、遗物、人物头像等无关目标；选定需要目标的牌 / 药水后只允许在合法目标之间选择。
- **自动确定**：无需选择目标的牌（如防御）选中后约 0.24 秒自动打出；只有一个合法目标时约 0.24 秒自动确定；多目标用食指左右指向切换 + 剪刀确定。
- **选牌确认**：敲牌（升级）、删牌、变化、附魔等选牌界面，选好牌后再按一次剪刀即确认。
- **全部可调**：F7 面板可调方向走步节奏、各手势确认时间、张开手掌按住时间、剪刀保持自动确定、自动确定延迟、镜像摄像头、焦点框显示、调试数据录制等，设置保存在游戏 mod 数据目录的 `settings.json`。

## 从源码构建

需要 .NET 9 SDK 与《杀戮尖塔2》（默认游戏目录 `D:\SteamLibrary\steamapps\common\Slay the Spire 2`，可用 `-p:Sts2Dir=...` 覆盖）：

```powershell
dotnet build GestureSpire.csproj -c Release
# 产物：.godot\mono\temp\bin\Release\GestureSpire.dll
```

把 `GestureSpire.dll`、`GestureSpire.json`、`models\*.onnx` 以及 `WinRT.Runtime.dll`、`Microsoft.Windows.SDK.NET.dll`（构建输出目录自动带出）复制到 `mods\GestureSpire\` 即可。

`tools\HandLab` 是离线手势调试工具（连接摄像头录制关键点、回放 `dump.bin` 检查姿态分类与事件）。

## 为什么没有上架 Steam 创意工坊

本模组的摄像头采集与模型推理使用 Windows 自带的 WinRT API（`Windows.Media.Capture`、`Windows.AI.MachineLearning`），需要附带 `WinRT.Runtime.dll` 与 `Microsoft.Windows.SDK.NET.dll`，其中包含原生互操作，不符合 Mega Crit 创意工坊规则第 1 / 4 条（禁止调用原生代码、DLL 必须可读），因此工坊扫描器拒绝上架。而 Godot 自带的 `CameraServer` 在 Windows 上尚未实现，纯 C# / GDScript 无法在规则内读取摄像头，所以本模组以站外方式发布。

## 第三方组件与许可

- `models/palm_detection.onnx`、`models/hand_landmark.onnx`：来自 OpenCV Zoo，模型出自 Google MediaPipe Hands，Apache License 2.0。
- `WinRT.Runtime.dll`（CsWinRT，MIT）与 `Microsoft.Windows.SDK.NET.dll`（Microsoft Windows SDK projections for .NET，MIT）随发布包分发，用于调用 Windows 系统 API。

详见 [第三方组件与许可.txt](第三方组件与许可.txt)。

## 隐私

摄像头画面只在本机内存中处理，不保存、不上传、不联网，也不启动任何外部程序。只有在设置中手动打开“录制调试数据”时，才会把识别用到的关键点数据写入模组自己的数据目录，用于调参。
