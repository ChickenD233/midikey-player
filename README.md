# MidiKeyPlayer（MIDI 按键播放器）

**简体中文** | [English](#midikeyplayer-english)

> 新手入口：[快速上手](docs/快速上手.md)（2 分钟）· [图文教程](docs/图文教程.md)（5 分钟，带截图）

导入 MIDI 文件，把音符转换成键盘与鼠标按键输出到前台窗口。内置钢琴卷帘编辑器，可先改谱、试听，再演奏。

- **系统**：Windows 10 / 11（64 位）
- **分发**：自包含单文件 exe，无需安装 .NET 运行时
- **界面**：浅色 / 深色 / 跟随系统皮肤

> ⚠️ **风险提示**：虚拟输入可能违反第三方软件的使用规则，存在账号封禁风险。请仅在练习、测试或单机场景下使用，后果自负。

> **免费开源声明**：本程序完全免费开源，没有收费版本。如果你是付费买来的，请立刻申请退款。
> - 作者 B 站：<https://space.bilibili.com/28440883>
> - 交流 QQ 群：1 群 `1042477909`（已满）｜2 群 `671434610`
> - 仓库与下载：<https://github.com/ChickenD233/midikey-player>
> - 首次使用会验证一次「作者的 B 站 ID」，答对一次后永久记住。

---

## 下载与运行

1. 打开右侧 **Releases**，下载最新版 `MidiKeyPlayer-win-x64-<版本>.zip`（约 17 MB）。
2. 解压得到 `MidiKeyPlayer.exe` 与 `更新日志.txt`。
3. 双击运行 `MidiKeyPlayer.exe`：
   - 弹出 UAC 提示时选「是」。
   - 弹出 SmartScreen 时点「更多信息 → 仍要运行」。
   - 若杀毒软件拦截模拟按键，请将 `MidiKeyPlayer.exe` 与 `%TEMP%\.net` 一并加入白名单（单文件 exe 首次启动会把原生库解压到 `%TEMP%\.net`）。

---

## 快速使用

1. 点击「**打开 MIDI 文件**」（右侧下拉箭头可打开文件夹或最近记录），支持 `.mid` / `.midi` / `.kar` / `.rmi`。
2. 在左下声轨列表点击一行作为主旋律，或勾选多行「合」进行多声部合奏（编号小者优先）。
3. 按需调整**速度**（10%–400%）、**移调**（±24 半音）、**倒计时**、**去开头空拍**或**折八度**；也可使用**一键移调** / **自然音最多**自动找调。
4. 点「**试听**」用 Windows 自带合成器预览谱面（不发按键）。
5. 点「**▶ 播放 (F6)**」或直接按 **F6**，在倒计时结束前切到目标窗口（窗口化、英文输入法）。

---

## 核心功能

| 模块 | 说明 |
|---|---|
| **曲库与歌单** | 支持文件夹曲库搜索与独立歌单管理，提供 5 种连播模式（顺序 / 列表循环 / 随机 / 单曲循环 / 关闭）。 |
| **钢琴卷帘编辑** | 拖音符移动、拉两端改时长、双击加音、右键删音、框选多选、0.1s 吸附、撤销/重做，并可导出标准 `.mid`。 |
| **键位方案与 AI 生成** | 内置 10 套常用键位方案，支持可视化改键与 JSON 导入导出；内置「**复制 AI 提示词**」，配合你的键位说明即可让 AI 直接生成可导入的 JSON 方案。 |
| **折八度与一键移调** | 支持高八度下折与低八度上折，自动补齐跨八度音域；一键移调自动寻找漏音最少的调，自然音最多自动最大化白键命中。 |
| **定时同奏** | 位于「设置 → 实验功能」，无需开房或服务器。生成 `mkps://` 同演串发给朋友，校时后到点同时开弹。 |
| **MIDI 设备实时演奏** | 接上 MIDI 键盘或打击垫即可实时映射按键，支持热插拔、自动贴合八度与力度阈值过滤。 |
| **悬浮窗与输入兼容** | 置顶迷你滚动卷帘与倒计时悬浮窗（暂停自动收起）；提供稳健 / 标准 / 极限三档帧时序兼容，并支持导出 `.lua` / `.csv` 按键表。 |

---

## 常用热键

热键通过系统低层键盘钩子触发，在目标窗口中直接生效，均可在「设置 → 常规」中自定义或关闭：

| 默认热键 | 动作 |
|---|---|
| **F6** | 空闲开始 / 播放暂停 / 暂停继续 / 倒计时取消 |
| **F5** / **F7** | 后退 5 秒 / 前进 5 秒 |
| **F8** / **F9** | 上一首 / 下一首（在当前曲库或歌单中循环切换） |

---

## 数据位置与源码构建

- **配置文件与日志**：`%LOCALAPPDATA%\MidiKeyPlayer\`（`settings.json`、`keymap.json`、`playlists\`、`play.log`）。
- **从源码构建**：安装 .NET 8 SDK，执行 `bash MidiKeyPlayer/build-win.sh` 即可在 `MidiKeyPlayer/release/` 生成单文件发布包。
- **许可协议**：[MIT License](LICENSE)。

---

<a id="midikeyplayer-english"></a>

# MidiKeyPlayer (English)

[简体中文](#midikeyplayer-midi-按键播放器) | **English**

Import a MIDI file and play it as keyboard and mouse inputs to the active foreground window. Includes a built-in piano-roll editor and MIDI preview synthesizer so you can inspect, edit, and audition scores before playing.

- **Platform**: Windows 10 / 11 (64-bit)
- **Distribution**: Self-contained single-file `.exe` (no .NET runtime required)
- **Themes**: Light, Dark, and System Auto

> ⚠️ **Disclaimer**: Simulated input may violate the terms of service of third-party applications and can result in account restrictions. Use only for practice, testing, or offline scenarios at your own risk.

> **Free & Open Source**: MidiKeyPlayer is completely free and open source under the MIT License. If you paid for this software, request a refund immediately.
> - Releases & Source: <https://github.com/ChickenD233/midikey-player>

---

## Download & Run

1. Open **Releases** and download the latest `MidiKeyPlayer-win-x64-<version>.zip` (~17 MB).
2. Extract `MidiKeyPlayer.exe` and `更新日志.txt`.
3. Double-click `MidiKeyPlayer.exe`:
   - Approve the UAC prompt if elevated target windows require administrator privileges.
   - If Windows SmartScreen appears, click **More info → Run anyway**.
   - If antivirus software flags simulated input, whitelist both `MidiKeyPlayer.exe` and `%TEMP%\.net` (where the single-file bundle extracts native libraries on first launch).

---

## Quick Start

1. Click **Open MIDI** (use the split dropdown to browse a folder or recent files). Supports `.mid`, `.midi`, `.kar`, and `.rmi`.
2. Select a track row as the lead melody, or check multiple rows in the ensemble column to layer voices by priority.
3. Adjust **Speed** (10%–400%), **Transpose** (±24 semitones), **Countdown**, **Trim Lead**, or **Octave Fold**. Use **Auto Transpose** or **Max Naturals** to find the best key automatically.
4. Click **Preview** to audition via the built-in Windows MIDI synth without sending any keystrokes.
5. Press **F6** (or click **Play**) and switch to the target window (windowed mode, English IME) before the countdown ends.

---

## Key Features

| Feature | Description |
|---|---|
| **Library & Playlists** | Folder browser with live search plus standalone playlists and 5 playback modes (Sequential, Loop All, Shuffle, Repeat One, Off). |
| **Piano-Roll Editor** | Drag notes to move, drag edges to resize, double-click to add, right-click to erase, marquee multi-select, 0.1s snap, undo/redo, and `.mid` export. |
| **Keymaps & AI Prompt** | 10 built-in keymap presets, visual key editor, JSON import/export, and a **Copy AI Prompt** button so any LLM can generate a ready-to-import JSON keymap from your layout description. |
| **Octave Folding & Auto-Transpose** | Bi-directional octave folding (folds both high notes down and low notes up into playable range) plus one-click minimum-skip and max-natural-key transposition. |
| **Scheduled Sync Playback** | Under *Settings → Experimental*. Share a `mkps://` sync string to start playing the same MIDI together on a synchronized clock—no relay server or room required. |
| **Live MIDI Controller** | Connect a physical MIDI keyboard or pad for real-time key mapping with hot-plug refresh, auto octave fit, and velocity threshold filtering. |
| **Mini Overlay & Timing Profiles** | Always-on-top scrolling mini piano roll and countdown overlay (auto-hides on pause), 3 frame-timing profiles, and `.lua` / `.csv` macro export. |

---

## Global Hotkeys

All hotkeys work globally inside the target window and can be remapped or disabled under *Settings → General*:

| Default Key | Action |
|---|---|
| **F6** | Start / Pause / Resume / Cancel countdown |
| **F5** / **F7** | Seek backward 5s / forward 5s |
| **F8** / **F9** | Previous / Next track in active folder or playlist |

---

## Storage & Build from Source

- **Config & Logs**: `%LOCALAPPDATA%\MidiKeyPlayer\` (`settings.json`, `keymap.json`, `playlists\`, `play.log`).
- **Build**: Install the .NET 8 SDK and run `bash MidiKeyPlayer/build-win.sh`. Output artifacts are placed in `MidiKeyPlayer/release/`.
- **License**: [MIT License](LICENSE).
