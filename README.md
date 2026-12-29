<div align="center">

<img src="docs/images/banner.png" alt="AI 会话哨兵 Banner" width="100%" />

# AI 会话哨兵（AI Session Monitor）

**专为 Antigravity（反重力）与 OpenAI Codex 桌面端打造的手机实时监听、弹窗提醒与远程续聊工具**

[![Build](https://github.com/z516899251/ai-session-monitor/actions/workflows/release.yml/badge.svg?branch=main)](https://github.com/z516899251/ai-session-monitor/actions/workflows/release.yml)
[![Release](https://img.shields.io/github/v/release/z516899251/ai-session-monitor)](https://github.com/z516899251/ai-session-monitor/releases/latest)
[![License: GPL v3](https://img.shields.io/badge/License-GPLv3-2563EB.svg)](LICENSE)
[![Platform](https://img.shields.io/badge/Platform-Windows%20%7C%20Android%20%7C%20Linux-0F172A.svg)](#快速上手)
[![Zero LLM Token](https://img.shields.io/badge/LLM%20Token-0%20消耗-16A34A.svg)](#核心特性)
[![Sponsor on Afdian](https://img.shields.io/badge/%E7%88%B1%E5%8F%91%E7%94%B5-%E8%B5%9E%E5%8A%A9%E4%BD%9C%E8%80%85-946CE6.svg)](https://ifdian.net/a/spoonDesigner)

[中文文档](README.md) · [English](README_EN.md) · [下载最新版](https://github.com/z516899251/ai-session-monitor/releases/latest) · [快速上手](#快速上手) · [自建云中继](#relay) · [支持与赞助](#支持与赞助)

</div>

---

## 为什么做这个项目？

用 **Antigravity（反重力）** 或 **Codex 桌面端** 跑长任务时，经常遇到这样的场景：
- 离开工位倒杯水、上个厕所或者出门办事，完全不知道电脑上的 AI 到底跑完了没有、有没有报错、是不是正卡在提问等你确认；
- 跑完之后想追问一句或下发下一轮指令，必须坐回电脑前才能继续。

**AI 会话哨兵** 把你的安卓手机变成电脑端 AI 的随身伴侣：电脑端在托盘静默运行，零 Token 消耗追踪本地会话日志；任务完成或等待回复时秒级弹窗提醒，点开即可按原工具同款时间线看完整对话与图片，并直接从手机发消息让原会话继续干活。

---

## 界面预览

<div align="center">
<table>
  <tr>
    <td align="center" width="33%"><img src="docs/images/preview-home.png" alt="手机端首页" width="240" /><br/><sub><b>手机端首页</b> · 执行中活跃区与近期会话</sub></td>
    <td align="center" width="33%"><img src="docs/images/preview-chat.png" alt="聊天时间线与折叠" width="240" /><br/><sub><b>AI 同款对话页</b> · 折叠轮次、看图与远程续聊</sub></td>
    <td align="center" width="33%"><img src="docs/images/preview-settings.png" alt="局域网与自建云推送" width="240" /><br/><sub><b>双模式设置</b> · 局域网直连 / 自建云推送</sub></td>
  </tr>
</table>
<img src="docs/images/preview-windows.png" alt="Windows 桌面监听端" width="84%" /><br/>
<sub><b>Windows 桌面端</b> · 浅色 Fluent 极简界面，开启后自动最小化常驻右下角托盘</sub>
</div>

---

## 核心特性

- **零大模型 Token 消耗**：监听完全基于本地会话日志自适应增量解析（支持 3MB+ 大日志、异步后台任务与子代理生命周期追踪），不消耗任何 AI 额度。
- **双端精准同步**：同时监听 **Antigravity** 与 **Codex 桌面端**，标题、归属工作空间/项目名、状态（执行中 / 等待回复 / 已完成 / 异常）、最新消息预览（执行中显示 `思考中：`，完成后显示 `已回复：`）均与电脑软件一致，并严格按真实最新回复时间倒序排列。
- **AI 工具同款移动端体验**：
  - 首页区分「正在执行中的会话」与「近期会话」，点击工具卡片进入各自全部会话列表；
  - 聊天详情按「我 → AI」时间线排列，支持单轮折叠、工具过程折叠、原图压缩按需加载与全屏缩放查看。
- **手机远程续聊、无上限附件上传与运行态控制（可选安全总开关）**：
  - 电脑端默认关闭，手动勾选「允许手机远程回复会话」后，可在手机端向 Antigravity（经项目附带的 Sidecar 插件）与 Codex 桌面端原会话发送消息；
  - **不限大小流式附件上传**：支持多选图片（自动按 EXIF 纠偏并压缩大图）与 PDF/文档/代码/压缩包等任意文件，全程 64 KB 缓冲区流式直传（云中继取后即焚，Codex 图片自动走原生多模态 `-i` 投递）；
  - **运行中一键停止 & 中途插话**：会话执行期间可随时中途插话/排入新指令，也可通过内联二次确认一键停止执行（Codex 手机发起任务直接终止进程树，反重力与桌面端发送高优停机指令）。
- **局域网 + 自建云中继二选一**：
  - **局域网模式**：同 Wi-Fi 下 UDP 自动发现电脑 IP 与端口直连，**0 云服务器流量**；
  - **云推送模式**：自带轻量多用户云中继（提供 Windows 便携 EXE、Node.js 与 Docker 部署），每 45 秒发送一次心跳，手机按需加载聊天记录和图片。
- **极简轻量无冗余**：Android 端纯原生 Java 17 + Android SDK 35 零三方依赖编译，安装包仅 **约 80 KB**。

---

## 系统架构

```mermaid
flowchart LR
    AG["Antigravity 本地会话<br/>(日志 + Sidecar 插件)"] --> PC["电脑端：AI会话哨兵.exe<br/>(.NET 8 WinForms 托盘常驻)"]
    CX["Codex 桌面端<br/>(~/.codex + Codex CLI)"] --> PC
    PC -- "局域网模式：同 Wi-Fi 直连 (0 流量)<br/>UDP 自动发现 + SSE + HTTP" --> APP["安卓端：AI 会话哨兵 APK<br/>(原生 Service + 弹窗 + 续聊)"]
    PC -- "云推送模式：按需上行 + 反向指令通道" --> RELAY["自建云中继<br/>(Windows EXE / Docker / Node.js)"]
    RELAY -- "45s 极简心跳 + 按需转发" --> APP
```

---

## 快速上手

首次使用请下载 **Windows 监听端和 Android 客户端**。同一可信 Wi-Fi 下无需部署服务器。

| 下载 [最新版本](https://github.com/z516899251/ai-session-monitor/releases/latest) | 适用场景 |
| --- | --- |
| [Windows 监听端 · x64](https://github.com/z516899251/ai-session-monitor/releases/latest/download/AI-Session-Monitor-Windows-x64.exe) | 在运行 Antigravity 或 Codex 的电脑上启动 |
| [Android 客户端 · Android 8.0+](https://github.com/z516899251/ai-session-monitor/releases/latest/download/AI-Session-Monitor-Android.apk) | 在手机上接收提醒、查看会话和回复 |
| [Windows 云中继 · x64](https://github.com/z516899251/ai-session-monitor/releases/latest/download/AI-Session-Monitor-Relay-Windows-x64.exe) | 可选，用于跨网络连接 |
| [SHA256SUMS.txt](https://github.com/z516899251/ai-session-monitor/releases/latest/download/SHA256SUMS.txt) | 使用 PowerShell 的 `Get-FileHash 文件名 -Algorithm SHA256` 核对下载文件 |

> 配对码用于访问会话。请使用自己的配对码，避免公开截图中的真实配置或把局域网端口暴露到公网。远程回复默认关闭，开启后手机发出的指令会交给原桌面工具执行，可能消耗该工具的额度。

### 方式 A：局域网模式（在家 / 办公室同 Wi-Fi，无需服务器）
1. **电脑端**：双击运行 `AI-Session-Monitor-Windows-x64.exe`，顶部选择 **「局域网模式」**，确认 6 位配对码，首次使用点击 **「放行防火墙」**，然后点击 **「开启监听并最小化到托盘」**。
2. **手机端**：安装 `AI-Session-Monitor-Android.apk` → 进入「设置」→ 选择 **「局域网模式」** → 填写同一组 6 位配对码 → 点击 **「保存并启动」**（手机会自动扫描局域网发现电脑 IP 与端口）。
3. **开启远程回复（可选）**：在电脑端勾选 **「允许手机远程回复会话」**；如需远程回复 Antigravity，点右侧 **「部署反重力插件」** 一次即可。

### 方式 B：云推送模式（外出 4G/5G 实时收发）
先按下方教程在自己的云服务器上部署云中继，然后在电脑端与手机端都切换为 **「云推送模式」**，填写相同的 **自建云中继服务器地址** 和 **云配对码**。请使用自己信任的中继，填写完整的 `https://` 地址并使用至少 12 位随机云配对码。中继会处理会话内容，请妥善保管服务器上的状态文件。

---

<a id="relay"></a>

## 自建云中继（外出 4G/5G 可选）

支持多用户按云配对码严格隔离频道、自动防重校验、电脑关闭毫秒级同步离线与月流量熔断保护（默认 `4500 MB/月`）。

### 1. Docker Compose 一键部署（推荐 Linux 服务器）
```bash
cd cloud-relay
docker compose up -d
```
默认仅在宿主机回环地址开放 `18767` 端口。在宿主机执行 `curl http://127.0.0.1:18767/api/health` 可检查服务状态。跨网络访问请配置下方的 HTTPS 反向代理。

### 2. Node.js 直接运行（零依赖，Node 18+）
```bash
cd cloud-relay
RELAY_HOST=127.0.0.1 RELAY_PORT=18767 RELAY_CAP_MB=4500 node relay.mjs
```

### 3. Windows 云服务器绿色单文件
从 Releases 下载 `AI-Session-Monitor-Relay-Windows-x64.exe` 并双击启动。将 `18767` 端口限制为仅允许受信任的反向代理访问。

> **安全建议**：公网部署云中继时，强烈建议配合 Nginx 或 [Caddyfile.example](cloud-relay/Caddyfile.example) 启用 **HTTPS**（注意为 SSE 关闭代理缓冲 `flush_interval -1` / `proxy_buffering off`），并使用 12 位以上高强度云配对码。

---

## 从源码构建

| 组件 | 依赖环境 | 构建命令 |
| --- | --- | --- |
| 电脑桌面端（`pc-app/`） | .NET 8 SDK (Windows) | `pwsh -File .\build-exe.ps1` |
| 云中继 EXE（`cloud-relay-app/`） | .NET 8 SDK (Windows) | `pwsh -File .\build-relay-exe.ps1` |
| 安卓客户端（`android/`） | JDK 17 + Android SDK 35 | `pwsh -File .\build-apk.ps1` |
| 合成端到端回归测试 | Windows、Node.js 18+，先生成两个 EXE | `node scripts/test_oss_e2e.mjs` |

在项目根目录用 PowerShell 7 执行构建命令。Android 首次构建会在本机 `.local-signing/` 生成独立签名，请自行备份，切勿提交密钥。安装包输出到 `交付/`。本地构建的文件名为中文，GitHub 下载文件使用上表中的英文名。

---

## 常见问题（FAQ）

<details>
<summary><b>1. 手机锁屏或退到后台后收不到弹窗怎么办？</b></summary>

进入 APP「设置 → 系统弹窗与后台保活自检」，确认以下三项均已放行：
- 系统通知权限：已开启；
- 电池优化白名单：已加入（小米/华为/OPPO/vivo 请同步在系统设置里开启“允许自启动”并设为“无限制”省电策略）；
- 通知通道「AI 任务完成提醒」：已开启“悬浮通知/横幅”与“锁屏显示”。
</details>

<details>
<summary><b>2. 换一台新电脑需要重新配置路径吗？</b></summary>

不需要。Windows 监听端为绿色便携单文件，会自动识别当前 Windows 用户的 `.gemini\antigravity\brain` 和 `.codex` 目录；仅当你手动迁移过默认数据目录时才需在界面上点击「浏览」指定。
</details>

<details>
<summary><b>3. 云推送模式耗流量吗？我的 5GB/月 服务器扛得住吗？</b></summary>

中继连接每 45 秒发送一次心跳。实际用量取决于会话更新频率、历史记录长度和图片数量。可通过 `RELAY_CAP_MB` 设置 Node.js 版的月流量上限，默认值为 `4500`。
</details>

---

## 支持与赞助

本项目的全部源码与安装包均基于 **GPL-3.0** 协议**永久免费开源**，不设任何付费墙或功能限制。

如果「AI 会话哨兵」帮你省下了守在电脑前盯进度的时间，欢迎随心意请作者喝杯咖啡，助力持续适配 Antigravity / Codex 新版本与迭代优化：

- **爱发电（支持微信 / 支付宝）**：👉 [https://ifdian.net/a/spoonDesigner](https://ifdian.net/a/spoonDesigner)

> 赞助时在留言备注你的昵称或 GitHub ID，将被列入下方致谢名单。感谢每一位支持者！

### 特别鸣谢（Sponsors）
*虚位以待，欢迎成为首位赞助者 ☕*

---

## 开源协议与免责声明

- 本项目采用 **[GNU General Public License v3.0 (GPL-3.0)](LICENSE)** 协议开源。
- **免责声明**：本项目为社区独立开发的第三方开源工具，与 Google / Antigravity、OpenAI / Codex 无任何官方隶属或商业合作关系。
