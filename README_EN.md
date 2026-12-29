<div align="center">

<img src="docs/images/banner.png" alt="AI Session Monitor Banner" width="100%" />

# AI Session Monitor

**Real-time mobile session monitor, instant push alerts, and bidirectional remote reply companion for Antigravity & OpenAI Codex Desktop.**

[![Build](https://github.com/z516899251/ai-session-monitor/actions/workflows/release.yml/badge.svg?branch=main)](https://github.com/z516899251/ai-session-monitor/actions/workflows/release.yml)
[![Release](https://img.shields.io/github/v/release/z516899251/ai-session-monitor)](https://github.com/z516899251/ai-session-monitor/releases/latest)
[![License: GPL v3](https://img.shields.io/badge/License-GPLv3-2563EB.svg)](LICENSE)
[![Platform](https://img.shields.io/badge/Platform-Windows%20%7C%20Android%20%7C%20Linux-0F172A.svg)](#quick-start)
[![Zero LLM Token](https://img.shields.io/badge/LLM%20Tokens-0%20Cost-16A34A.svg)](#key-features)
[![Sponsor on Afdian](https://img.shields.io/badge/Sponsor-Afdian-946CE6.svg)](https://ifdian.net/a/spoonDesigner)

[中文文档](README.md) · [English](README_EN.md) · [Download](https://github.com/z516899251/ai-session-monitor/releases/latest) · [Quick start](#quick-start)

</div>

---

## Overview

When running long-horizon coding or research tasks in **Antigravity** or **Codex Desktop**, stepping away from your desk means constantly wondering whether the agent has finished, failed, or paused waiting for your input.

**AI Session Monitor** runs silently in your Windows system tray with **zero LLM token overhead**, streams live status to your Android phone, sends instant heads-up notifications upon completion or `ask_question` prompts, and lets you read full collapsible chat timelines (with compressed image viewing) and send follow-up instructions straight from your phone.

## Key Features

- **Zero LLM Token Cost**: Pure incremental local transcript/rollout log parsing with adaptive backward scanning, exact latest-reply sorting, Antigravity & Codex workspace badges, and background-task/subagent lifecycle tracking.
- **Native Chat-Style Companion App**: Separate active-running and recent sections, exact desktop conversation titles, collapsible assistant turns & tool steps, and on-demand compressed image viewing.
- **Remote Reply, Unlimited Streaming Attachments & Live Execution Control (Opt-In Switch)**:
  - Disabled by default; when enabled on PC, reply directly to Antigravity (via the included Sidecar plugin) and Codex Desktop (`codex queue --resume` with `codex exec resume --skip-git-repo-check` fallback);
  - **Unlimited Streaming Attachments**: Send multiple images (EXIF-corrected & resized) and arbitrary files (PDF, docs, code, archives) over true 64 KB binary streaming with zero per-file cap; cloud relay deletes staged files immediately after PC pull, and Codex images route through native `codex exec resume --image`;
  - **Mid-Run Steer & Stop Control**: Inject/queue steer instructions while a session is running, or stop running tasks via an inline confirmation bar (hard-kills PC-managed Codex runs; dispatches high-priority stop instructions to Antigravity / Codex Desktop).
- **LAN Direct & Self-Hosted Cloud Relay**:
  - **LAN Mode**: Zero cloud bandwidth, automatic UDP host/port discovery on the same Wi-Fi.
  - **Cloud Mode**: Self-hostable low-traffic multi-user relay (Windows portable EXE, Node.js, or Docker; 45-second SSE heartbeats and on-demand chat history).
- **Ultra-Lightweight Android Client**: Pure Java 17 + Android SDK 35 with zero third-party dependencies (`~80 KB` APK).

## Quick Start

Download the [Windows x64 monitor](https://github.com/z516899251/ai-session-monitor/releases/latest/download/AI-Session-Monitor-Windows-x64.exe) and [Android 8.0+ app](https://github.com/z516899251/ai-session-monitor/releases/latest/download/AI-Session-Monitor-Android.apk) from the [latest release](https://github.com/z516899251/ai-session-monitor/releases/latest). A [Windows x64 relay](https://github.com/z516899251/ai-session-monitor/releases/latest/download/AI-Session-Monitor-Relay-Windows-x64.exe) is optional. Compare each file's SHA-256 hash with [SHA256SUMS.txt](https://github.com/z516899251/ai-session-monitor/releases/latest/download/SHA256SUMS.txt).

> Use LAN mode only on a trusted network. Keep pairing codes private. For cloud mode, use a trusted relay with a full HTTPS URL and a random code of at least 12 characters. The relay processes session data. Replies run in the desktop tool and may use its quota.

1. **Windows PC**: Run `AI-Session-Monitor-Windows-x64.exe`, choose **LAN Mode** (same Wi-Fi, 0 cloud traffic) or **Cloud Mode** (enter your self-hosted relay URL + pairing token), and click Start to minimize to tray.
2. **Android Phone**: Install `AI-Session-Monitor-Android.apk`, open **Settings**, pick the matching mode, enter the pairing code (and relay URL for Cloud Mode), and tap **Save & Start**.
3. **Self-Hosted Cloud Relay (Optional)**:
   ```bash
   cd cloud-relay
   docker compose up -d
   ```
   The Docker port binds to 127.0.0.1 by default. For public deployments, put Nginx or [Caddy](cloud-relay/Caddyfile.example) in front with HTTPS and SSE buffering disabled (`flush_interval -1`).

## Build from Source

Run these commands from the project root in PowerShell 7. The scripts write packages to `交付/` using Chinese filenames. The Android script generates a local signing key in `.local-signing/` on first use. Back it up privately.

- **PC Monitor EXE** (.NET 8 SDK on Windows): `.\build-exe.ps1`
- **Cloud Relay EXE** (.NET 8 SDK on Windows): `.\build-relay-exe.ps1`
- **Android APK** (JDK 17 + Android SDK 35): `.\build-apk.ps1`
- **Synthetic E2E Suite** (Windows, Node.js 18+, both EXEs built): `node scripts/test_oss_e2e.mjs`

## Support & Sponsorship

AI Session Monitor is 100% free and open-source under **GPL-3.0**. If it saves you time away from your keyboard, you can support ongoing development on **[Afdian](https://ifdian.net/a/spoonDesigner)**.

## License & Disclaimer

- Licensed under the **[GNU General Public License v3.0](LICENSE)**.
- Independent third-party open-source project; not affiliated with Google / Antigravity or OpenAI / Codex.
