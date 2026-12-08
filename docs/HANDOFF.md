# SoundPal 开发交接文档

> 给「新会话接手」用的进度快照。读完这份 + `README.md`，就能直接继续干活。
> 最后更新：v1.0.5（音源 A 音量改为纯增益）

---

## 1. 项目是什么

Windows 11 上的音频混音工具，面向玩家开黑 / Roleplay：

```
抓取的软件声音 ┐
本地音频文件   ├→ 效果 → 音量 → 闪避 → 混音（+ 麦克风）→ 虚拟麦克风 CABLE
真实麦克风     ┘
```

定位：**不是专业音频软件**，比 Voicemeeter 简单，自带曲库和音效。

---

## 2. 仓库与发布

| 项 | 值 |
|---|---|
| 本地 | `D:\Projects\SoundPal`（git，分支 `master`） |
| 远程 | https://github.com/ReCalamityOmega/SoundPal |
| 最新 Release | **v1.0.5**（安装包 + 绿色版 zip） |
| 构建产物 | `publish\SoundPal\SoundPal.exe`（自包含单文件，69 MB） |
| 安装包 | `dist\SoundPal-<版本>-Setup.exe` |

版本线：

| 版本 | 内容 |
|---|---|
| v1.0.0 | 首个公开版 |
| v1.0.1 | 修复切换抓取软件时本地音乐自动重播 |
| v1.0.2 | 优化无线电效果、优化闪避表现 |
| v1.0.3 | 修复开机自启提示安装 .NET |
| v1.0.4 | 新增首次启动检测 VB-CABLE 并引导安装 |
| v1.0.5 | 修复音源 A 音量调低后音质变差（发闷 / 左右声道糊在一起）的 bug |

---

## 3. 技术栈与硬性约束

- **.NET 8 WPF + NAudio 2.2.1**，`net8.0-windows`，仅支持 **Windows 11（build 20348+）**
- **所有 Core Audio COM 操作必须在 MTA 线程**。`AudioEngine` 里统一走 `RunOnMta(...)`；在 UI（STA）线程直接建 `WasapiOut` 会抛 `InvalidCastException` 并崩溃——踩过两次
- 进程音频采集：`ActivateAudioInterfaceAsync` + `AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK`
- 内部统一 **44100 Hz / 2ch / float**
- 单实例：`Mutex("SoundPal.SingleInstance")`
- 设置：`%APPDATA%\SoundPal\settings.json`，改动后 **0.7 秒防抖自动保存**（以前只在退出时保存，被强杀会丢曲库）

---

## 4. 目录结构

```
src/SoundPal.Core/       引擎（采集、混音、效果、闪避、虚拟输出）
  AudioEngine.cs         总装 + SetSource/监听/暂停
  ProcessLoopbackCapture.cs   进程采集（专用 MTA 线程）
  Effects.cs             模糊 / 无线电 / 风噪 / 效果链
  DuckingProvider.cs     自动闪避
  TeeSampleProvider.cs   一分二（输出 + 监听）
  PausableSampleProvider.cs   暂停（不读源 = 位置冻结）
  SwitchableSampleProvider.cs 运行时换源
src/SoundPal.App/        界面（WPF）、托盘、设置
  MainWindow.xaml(.cs)   主窗口
  CableWindow.xaml(.cs)  VB-CABLE 引导弹窗
  AppSettings.cs         JSON 持久化
src/SoundPal.SelfTest/   命令行自测工具（重要，见第 6 节）
```

---

## 5. 关键参数（当前线上值）

**无线电 `RadioEffect`**
- 高通 `400 + 120×d`，低通 `2800 − 600×d`（三级级联），`d = 滑块 × 2`
- AGC：attack 4 ms / release 120 ms，目标电平 `0.30 − 0.08×d`，最大增益 `5 + 4×d`
- 软削波 `tanh(x × drive)`，drive `1.6 + 1.8×d`
- 轻微杂音：电平 `0.007 + 0.010×d`，320–3600 Hz，attack 15 ms，**release 250 ms**，由包络门控（静音时为零）

**闪避**
- 阈值 −35 dB，attack 60 ms，**hold 1400 ms**，release 1800 ms（hold 拉长是为了连续说话不抖）

**音源音量**：纯增益（`VolumeSampleProvider`），只改响度，不改音色、不动立体声。
曾经在这级挂过 `DistanceMuffleProvider`（音量越小越闷），它还把交织的左右声道送进同一组滤波器，
音量一低就串音 + 发闷，已在 v1.0.5 删除；如以后要「距离感」，应做成独立效果开关，别再挂到音量上。

**监听**（两套独立）
- 本地监听：取 `_fileSwitch`（原声，不经效果/闪避）
- 监听混音：取 `masterTap`（对方听到的内容）
- 都是动态创建 `WasapiOut`，开关不重启引擎

---

## 6. 自测工具（改音频相关代码必跑）

```bash
cd src/SoundPal.SelfTest/bin/Debug/net8.0-windows
dotnet SoundPal.SelfTest.dll <命令>
```

| 命令 | 验证内容 |
|---|---|
| `radio` | 无线电频谱：5 kHz 残留、谐波、静音底噪、压缩比 |
| `pause` | 暂停后位置冻结、恢复后继续 |
| `monitor` | 在 STA 线程开关监听不崩溃（防 COM 套间回归） |
| `switch` | 切换抓取软件时本地音频不被重置 |
| `e2e` | 端到端混音（RMS / 峰值） |
| `volume` | 音源音量只改响度：各音量下归一化 RMS 不变、左右声道无串音 |
| `formats` | 打印各端点共享模式 mix format（排查重采样位置） |
| `nspec --file <mp3> --seconds N` | 参考音频的频段能量 + 逐秒响度 |
| `duck` | 闪避深度 |

全部输出 JSON，`"ok":true` 为通过。

---

## 7. 构建与发布流程（有坑，按这个来）

**关键**：用户经常正在运行 `publish\SoundPal\SoundPal.exe`，会锁住文件，直接 publish 会失败并把文件写坏（只剩 9 MB）。

```bash
# 1. 发到临时目录，避开文件锁
dotnet publish src/SoundPal.App/SoundPal.App.csproj -c Release -r win-x64 \
  --self-contained true -p:PublishSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true \
  -o /tmp/spNNN

# 2. 安装包用参数指定源文件（installer/SoundPal.iss 已支持）
ISCC.exe "/DAppExePath=C:\...\spNNN\SoundPal.exe" installer/SoundPal.iss

# 3. 压缩包 + 发布
Compress-Archive -Path "C:\...\spNNN\*" -DestinationPath "dist\SoundPal-X.Y.Z-win-x64.zip" -Force
gh release create vX.Y.Z dist\SoundPal-X.Y.Z-Setup.exe dist\SoundPal-X.Y.Z-win-x64.zip \
  --title "SoundPal vX.Y.Z" --notes-file dist\release-notes-X.Y.Z.md

# 4. 最后把新 exe 复制回 publish\SoundPal\（程序没在跑的时候）
```

**版本号要同时改两处**：`src/SoundPal.App/SoundPal.App.csproj` 的 `<Version>` 和 `installer/SoundPal.iss` 的 `#define MyAppVersion`。

Inno Setup 装在 `%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe`。

---

## 8. 已知坑

| 坑 | 现状 |
|---|---|
| 开机自启指向 `bin\Debug`（依赖框架）→ 开机弹 .NET 提示 | 已修：启动时自愈重写自启项；框架依赖构建不再默认开自启 |
| 没有虚拟声卡时程序能开但没声音 | 已修：首次启动弹 `CableWindow` 引导（托盘启动时不弹） |
| .NET 8 运行时只有便携版 `D:\Tools\dotnet`，系统未装 | 所以 `bin\Debug\SoundPal.exe` 双击会报错；用 `publish\` 或 `run.cmd` |
| 进程采集缓冲 | 500→250 ms；输出 60 ms、监听 80 ms（为了暂停跟手） |
| 电平条不动 | WPF `ProgressBar` 模板必须有 `PART_Track`，已修 |
| 音源 A 音量低于 1 时变闷、左右声道糊在一起 | 已修（v1.0.5）：音量级不再叠音量相关的低通；`DistanceMuffleProvider` 删除，`volume` 自测守住 |

---

## 9. 待办 / 路线图

README「未来计划」里列的：

1. **快捷键绑定**（玩家最需要，建议优先）
2. 支持更多音源输入
3. 更详细的音效参数
4. 软件设置界面
5. 参数 Dashboard

另外：

6. 闪避的完整参数面板（现在只有「深度」可调，阈值/attack/hold/release 写死在代码里）
7. 无线电效果仍在反复调音（用户凭听感要求迭代，改动集中在 `Effects.cs` 的 `RadioEffect`）

---

## 10. 与用户协作的约定

- 用**中文**交流
- **改动先在本地验证、给用户试听/试用确认，再发布**；不要自作主张推 GitHub
- 发布需要三件事：版本号、更新日志、GitHub Release 附件
- 更新日志风格：`修复了 xxx 的 bug` / `优化了 xxx`，**不写技术实现细节**
- **README 的第 0–2 节是作者手写**，不要改动；第 3 节之后是 AI 撰写
- 用户机器上装了 VB-CABLE，输出 C = `CABLE Input`，录制设备 = `CABLE Output`

---

## 11. 新会话怎么开始

在新会话里说一句：

> 读 `docs/HANDOFF.md` 和 `README.md`，然后我们继续 SoundPal 的开发。

就够接手了。
