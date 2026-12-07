# 音频混音台 · AudioMixer

> 一个把「软件声音 + 麦克风」混成虚拟麦克风的 Windows 小工具。
> 比 Voicemeeter 简单，自带曲库、音效和自动闪避。

Windows 11 · .NET 8 · MIT

---

## 它解决什么问题

```
软件 A（游戏/浏览器/音乐） ──┐
                              ├─→ 音量 → 效果 → 混音 → 虚拟麦克风 C ──→ Discord / 游戏 / 会议
真实麦克风 B ─────────────────┘                      └─→ 可选监听（耳机）
```

- **对方能同时听到你的声音和电脑里的声音**，不用外放、不用改游戏设置
- 两路**独立音量**、**独立效果**
- 你说话时音乐**自动小声**（可调深度，带保持/释放，不会忽大忽小）
- 内置**曲库**：分类管理、顺序/循环/单曲/随机、双击播放、播完自动下一首

## 功能

| 功能 | 说明 |
|---|---|
| 抓软件声音 | 进程级回环采集，不用把软件输出改到虚拟线缆 |
| 播放本地音频 | 分类曲库，每类独立播放模式，自动读时长 |
| 独立音量 | A / B 两路推子，另加"对方听到"的单独增益 |
| 独立效果 | 模糊（低通）、无线电（窄带+失真+降采样）、风噪 |
| 自动闪避 | 说话时压低音源，深度可调，参数带保持与慢释放 |
| 监听 | 可选，独立音量，适合「本地播放」场景 |
| 待机直通 | 不开混音时 C 依然是可用的麦克风 |
| 开机自启 + 托盘 | 装好之后基本不用管它 |
| 录制 | 一键把 C 的内容录成 WAV（10 秒） |
| 记忆设置 | 设备、推子、效果、曲库全部保存 |

## 系统要求

- **Windows 11**（进程音频采集需要 build 20348 及以上；Windows 10 多数版本不可用）
- **VB-CABLE 虚拟声卡** —— 必须单独安装，本项目不打包驱动
  下载：<https://vb-audio.com/Cable/>
- 运行需要 [.NET 8 桌面运行时](https://dotnet.microsoft.com/download/dotnet/8.0)（自包含构建可省略）

> 为什么需要 VB-CABLE：Windows 没有"用户态虚拟麦克风"接口，只有已签名的内核驱动才能注册录音设备。

## 安装

1. 安装 VB-CABLE（右键安装包 → 以管理员身份运行 → Install Driver）
2. 下载本项目的发布包，解压到任意目录
3. 双击 `AudioMixer.exe`

首次运行会自动写入开机自启（可在界面取消勾选）。

## 快速开始

1. **输出 C** 选 `CABLE Input (VB-Audio Virtual Cable)`
2. **麦克风 B** 选你的真实麦克风（例如 `麦克风 (NVIDIA Broadcast)` 或笔记本阵列麦克风）
3. 在 Discord / 游戏 / 会议软件里把**麦克风**设为 `CABLE Output (VB-Audio Virtual Cable)` —— 只需要设置这一次
4. 想混入某个软件的声音：在「抓取软件」下拉里选它，选中即开始抓取；不想抓了就选「（不抓取软件）」
5. 想放本地音频：在曲库里双击曲目（或按 ▶），⏹ 停止；**抓取软件和播放音频可以同时进行**

### 想让对方听着响、自己不吵？

**软件自身的音量决定对方听到多大；Windows 主音量只影响你自己的耳机。**

所以：

- 把游戏/音乐软件的音量拉到 100%
- 觉得吵，就用任务栏音量或耳机旋钮调小
- 不要用音量合成器里的单应用音量来"让自己安静"——那会同时把对方的声音也压小

## 常见问题

**对方听不到我说话**
先看界面上的「麦克风 B」电平条：说话时应在 −30 ~ −12 dB 之间跳动。一直贴着 −96 说明选错了设备或麦克风被静音。

**一直有啸叫/回授**
麦克风 B 不能选 `CABLE Output`（那是本软件的输出口）。软件会拦截这个组合。

**对方听不到音乐**
确认「音源 A」的电平条有信号、输出 C 选的是 `CABLE Input`、对方软件选的是 `CABLE Output`。

**延迟多少**
纯软件链路约 40–80 ms；只要不监听自己，说话不会有回声感。

## 从源码构建

```bash
git clone <repo>
cd AudioMixer
dotnet build AudioMixer.sln -c Release
dotnet run --project src/AudioMixer.App
```

自包含发布（目标机器不需要装 .NET）：

```bash
dotnet publish src/AudioMixer.App/AudioMixer.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish
```

### 项目结构

```
src/
  AudioMixer.Core/      音频引擎：采集、混音、效果、闪避、虚拟输出
    AudioEngine.cs        引擎主流程 + 混音/闪避/电平
    ProcessLoopbackCapture.cs  进程级回环采集（COM 互操作，运行在 MTA 线程）
    Effects.cs            模糊 / 无线电 / 风噪
    SwitchableSampleProvider.cs  运行时可替换的输入槽
    TeeSampleProvider.cs  混音分流（C 输出 + 监听）
    SeekableFileProvider.cs      文件跳转
  AudioMixer.App/       WPF 界面 + 托盘 + 设置
  AudioMixer.SelfTest/  命令行自测工具（设备、采集、混音、闪避、跳转）
```

### 自测

```bash
dotnet run --project src/AudioMixer.SelfTest -- list     # 列设备
dotnet run --project src/AudioMixer.SelfTest -- proc     # 验证进程采集
dotnet run --project src/AudioMixer.SelfTest -- e2e      # 文件 → C → 录音
dotnet run --project src/AudioMixer.SelfTest -- duck     # 验证闪避
dotnet run --project src/AudioMixer.SelfTest -- seek     # 验证跳转
```

## 路线图

- [ ] 进度条拖动跳转（已完成，待发布）
- [ ] 设备热插拔自动恢复（已完成，待发布）
- [ ] 闪避完整参数面板（阈值/启动/保持/释放）
- [ ] 模式 B：音源走第二条线缆，音量完全独立
- [ ] 频谱闪避、VAD、降噪
- [ ] 安装包（Inno Setup）

## 许可证

MIT。VB-CABLE 是 VB-Audio 的产品，与本项目无关，需自行安装并遵守其许可。

## 致谢

[NAudio](https://github.com/naudio/NAudio) —— Windows 音频 API 封装。
