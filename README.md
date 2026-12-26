<p align="center">
  <img src="src/PixelBar.App/Assets/pixelbar.png" alt="PixelBar Studio Icon" width="84" />
</p>

<h1 align="center">Halo PixelBar EQ Studio &amp; AI Voice Driver</h1>

<p align="center">
  为 <b>EDIFIER 花再 Halo PixelBar</b>（USB <code>2D99:A160</code> / <code>2D99:A106</code>）打造的开源 Windows 11 系统级 10 段参量 EQ 驱动、极简双主题桌面控制中心与本地离线智能音箱 AI 语音助手。
</p>

---

## 核心特性

### 1. Windows 11 系统级 10 段参量 EQ 驱动（原生 C++ APO）
- **真正系统级实时调音**：自研原生 64 位 Windows Audio Processing Object（`PixelBarApo.dll`），直接挂载在 `audiodg.exe` 音频管线中，对网易云、QQ 音乐、游戏、浏览器与视频软件全局生效。
- **零卡顿毫秒级响应**：通过 348 字节共享二进制状态文件 + 合并写入泵实现 `< 1 ms` 实时热更新，60 FPS 弹簧动画频响曲线与可选 WASAPI 28 段实时频谱（切换页面/隐藏托盘自动挂起，空闲 0% CPU）。
- **专业调音工具**：内置 10 段标准参量均衡（`32 Hz – 16 kHz`）、自动前级防削波保护（Auto-Preamp + Limiter）、4 轴宏观音色雕塑（低频 / 人声 / 空气感 / 等响度）、A/B 盲听对比槽位及自定义预设保存/管理。

### 2. 「小再」全离线智能音箱 AI 语音助手
- **本地离线语音链路**：集成 Silero VAD 语音活动检测 + Zipformer INT8 本地关键词唤醒（「小再 / 你好小再 / 花再」）+ SenseVoice-Small INT8 本地离线中文识别。
- **多声线 100% 离线神经网络 TTS**：基于 Kokoro v1.1-zh INT8（支持 MeloTTS 兜底），内置 7 款精选男女声线，支持毫秒级免重载无缝切换与一键试听。
- **12 项 Function Calling 工具**：支持自然语言调 EQ（如「桌面听歌太闷了帮我调清爽」「FPS 听脚步」）、切换男女声线、切歌/暂停/音量、语音倒计时闹钟、查时间、控制深渊镜灯效与像素屏。
- **音频闪避与单实例保护**：播报时自动压低背景媒体音量，播完平滑恢复；内置单实例互斥锁与严格托盘退出机制（点右上角 `×` 最小化到托盘，绝不误关）。

### 3. 灯效与创意中心（三大专注功能）
1. **灯光控制（深渊镜氛围灯）**：
   - 支持 **呼吸 / 常亮 / 流动 / 潮汐 / 涟漪 / 动态 / 关灯** 全模式切换、亮度与速度滑块实时防抖同步。
   - 自研高清抗锯齿 **交互式 HSV 全彩取色盘** + 8 款精选常用色圆点，拖盘选色并显示友好中文色名，无需手动输入任何十六进制色号。
2. **像素屏音乐歌词协同**：
   - 事件驱动 Windows 11 SMTC 媒体会话 + **同源优先精准匹配**（播放 QQ 音乐优先拉取 QQ 音乐原版歌词，播放网易云优先拉取网易云原版歌词，LRCLib 兜底），彻底避免错歌与时间漂移。
   - 支持智能自适应 / 右向左 / 左向右 / 居中定格 / 左对齐流动方式、4 种切换过渡动画、7 色 LED 圆点与 `±0.2s` 细粒度时间校准。
3. **1:1 所见即所得 · 真点阵个性化展示（70 套方案）**：
   - 完整打通 Halo PixelBar 官方 `0x17` 真实点阵位图推送协议，并基于真机实拍完成 **0 像素误差硬件标定**（自动补偿奇数 8 行带 `+10 px` 偏移与物理第 `113` 列 5 像素硬件接缝，连续有效分辨率 `241×32`）。
   - 涵盖 **时钟类 / 游戏类 / 打工类 / 读书类 / 猫咪类 / 狗狗类 / 热梗类 / 自定义** 共 8 大分类、70 套 ≥ 2px 粗像素风图案；预览卡与物理音箱共用同一份点阵帧缓冲，真正做到「预览什么样，音箱就亮什么样」（时钟类方案每分钟自动静默刷新）。

### 4. 极简现代 UI 体验
- 支持 **纯黑 OLED 深色模式** 与 **苹果浅色模式** 一键切换并持久化保存。
- 统一 Windows 原生字体（`Segoe UI Variable Text` / `Microsoft YaHei UI`），提供零控制台黑框静默启动脚本（`scripts/launch-studio.vbs`）与无边框 Google 风格极简图标。

---

## 项目结构

```text
PixelBar/
├── build.ps1                         # 一键构建 C++ APO + 全套 .NET 项目并运行自检
├── config/
│   └── assistant.example.json        # AI 助手与界面配置模板（密钥请放环境变量或 secrets.local.json）
├── docs/
│   ├── DEVICE.md                     # 设备 USB 接口与 HID 集合说明
│   └── PROTOCOL.md                   # 真机标定版 USB HID 协议与 0x17 点阵映射文档
├── scripts/
│   ├── install-apo.ps1               # 管理员权限注册并挂载系统级 10 段 EQ APO
│   ├── uninstall-apo.ps1             # 卸载 APO 并恢复系统原始音频管线
│   ├── launch-studio.vbs             # 无控制台黑框静默启动 PixelBar Studio（适合桌面快捷方式）
│   ├── launch-studio.bat             # 命令行启动 Studio
│   └── pixelbar.bat                  # CLI 便捷入口
├── src/
│   ├── PixelBar.Apo/                 # 原生 Win64 C++ Windows Audio APO（10 段 64-bit Biquad DSP）
│   ├── PixelBar.Driver/              # 纯 C# 用户态 USB HID 驱动、EQ 模型、0x17 点阵编码器与控制器
│   ├── PixelBar.Assistant/           # AI 调音助手、12 项工具调用、Sherpa-ONNX 离线语音与 Kokoro TTS
│   ├── PixelBar.App/                 # WPF 桌面控制中心（PixelBar Studio：EQ / 色盘 / 歌词 / 点阵库 / AI）
│   └── PixelBar.Cli/                 # 命令行工具（音量、灯效、点阵屏、APO 状态与实机自检）
└── tests/
    └── PixelBar.Tests/               # 51 项自动化单元测试（协议帧、EQ 滤波、IPC、AI 工具、0x17 接缝编码）
```

---

## 环境要求

- **操作系统**：Windows 11 x64（Windows 10 19041+ 亦可）
- **硬件**：EDIFIER 花再 Halo PixelBar（通过 USB 数据线直连电脑；使用本驱动前请关闭官方 EDIFIER TempoHub 以避免 HID 接口独占冲突）
- **编译环境**：
  - [.NET 10 SDK](https://dotnet.microsoft.com/)（Windows x64）
  - 可选（仅重编 C++ APO 时需要）：Visual Studio Build Tools / `cl.exe`（x64）或 MinGW-w64

---

## 快速开始

### 1. 克隆并构建项目

```powershell
git clone https://github.com/txu74042/PixelBar-EQ-Driver.git
cd PixelBar-EQ-Driver

# 完整构建（含 C++ APO 编译、所有 .NET 项目与 51 项单元测试）
powershell -ExecutionPolicy Bypass -File .\build.ps1 -SkipHardwareVerify

# 若本机未安装 C++ 编译器，可跳过 APO 仅构建 .NET 控制端：
powershell -ExecutionPolicy Bypass -File .\build.ps1 -SkipApo -SkipHardwareVerify
```

### 2. 安装系统级 10 段 EQ 驱动（APO）

以**管理员身份**运行 PowerShell（或直接点击 Studio 顶部栏的 **「安装 APO」** 按钮）：

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\install-apo.ps1
```

需要还原系统默认管线时，点击 **「卸载 APO」** 或执行：

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\uninstall-apo.ps1
```

### 3. 启动 PixelBar Studio

- **无黑框静默启动（推荐，可直接创建桌面快捷方式）**：
  ```powershell
  wscript.exe //nologo ".\scripts\launch-studio.vbs"
  ```
- **直接运行**：
  ```powershell
  dotnet exec .\src\PixelBar.App\bin\Debug\net10.0-windows10.0.19041.0\PixelBar.Studio.dll
  ```

### 4. 配置 AI 语音助手（可选）

- **大语言模型 API Key**（不配置也可使用内置离线规则调音与基础指令）：
  - 复制 `config/assistant.example.json` 为 `config/assistant.json`；
  - 在 Studio 右侧「AI 助手 → 设置」中填写兼容 OpenAI 接口的 Base URL、模型名与 API Key（自动安全保存在本地未跟踪的 `config/secrets.local.json`），或设置系统环境变量 `DEEPSEEK_API_KEY`。
- **离线语音唤醒与多声线 TTS 模型**（可选，存放于 `models/sherpa/`，已被 `.gitignore` 排除）：
  - `silero_vad.onnx`（VAD 端点检测）
  - `sherpa-onnx-kws-zipformer-wenetspeech-3.3M-2024-01-01/`（离线唤醒词）
  - `sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17/`（离线语音识别）
  - `kokoro-int8-multi-lang-v1_1/`（多声线离线中文神经网络 TTS）

### 5. 运行单元测试

```powershell
dotnet exec .\tests\PixelBar.Tests\bin\Debug\net10.0-windows\PixelBar.Tests.dll
# 如已连接 Halo PixelBar 音箱，可附带 --live-bitmap 验证 0x17 实机点阵推送：
dotnet exec .\tests\PixelBar.Tests\bin\Debug\net10.0-windows\PixelBar.Tests.dll --live-bitmap
```

---

## 协议文档与致谢

- 完整 USB HID 帧格式、安全红线与 `0x17` 真点阵 0 像素误差校准表详见 [docs/PROTOCOL.md](docs/PROTOCOL.md) 与 [docs/DEVICE.md](docs/DEVICE.md)。
- 协议逆向交叉参考并致谢开源社区项目 [`Serius117/pixelbar-one-look-public`](https://github.com/Serius117/pixelbar-one-look-public) 与 [`3441293738/claude-edifier-pixelbar-usage`](https://github.com/3441293738/claude-edifier-pixelbar-usage)。

> 免责声明：本项目为第三方开源社区驱动，与 EDIFIER / 漫步者 / 花再无官方关联。
