using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace AISessionMonitor;

/// <summary>
/// 手机远程回复执行引擎（统一封装反重力官方 Sidecar 桥接与 Codex 官方 CLI 投递）
///
/// 安全设计：
///   - 强依赖电脑端总开关 AllowRemoteReply（默认关闭，用户主动开启才允许执行）
///   - 反重力路线：仅通过本机回环 127.0.0.1 + 一次性密钥调用官方 Sidecar 插件（agentapi send-message --as-user）
///   - Codex 路线：使用 ProcessStartInfo.ArgumentList（无 shell 拼接，免疫注入与多行/引号破坏）
///     优先 codex queue --thread <id> --message <msg> --resume 唤醒桌面端原会话，桌面端未运行时自动回退 codex exec resume
/// </summary>
public sealed class SessionReplyService : IDisposable
{
    private static readonly Regex SafeSessionIdRegex = new(
        @"^[A-Za-z0-9][A-Za-z0-9_.:/-]{3,160}$",
        RegexOptions.Compiled);

    private const int MaxReplyMessageChars = 16000;

    private readonly Func<string> _getCodexHome;
    private readonly Action<string> _log;
    private readonly HttpClient _loopbackHttp;
    private string? _cachedCodexExe;
    private DateTime _lastCodexProbeUtc = DateTime.MinValue;
    private bool _cachedAgBridgeReady;
    private DateTime _lastAgProbeUtc = DateTime.MinValue;

    public SessionReplyService(Action<string> log, Func<string>? getCodexHome = null)
    {
        _log = log;
        _getCodexHome = getCodexHome ?? (() =>
        {
            var env = Environment.GetEnvironmentVariable("CODEX_HOME");
            if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        });
        var handler = new HttpClientHandler { UseProxy = false };
        _loopbackHttp = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(18) };
    }

    public static string GetBridgeStateFilePath()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(local, "AISessionMonitor", "ag-bridge.json");
    }

    public static string GetAntigravityPluginDir()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".gemini", "config", "plugins", "ai-session-monitor");
    }

    public RemoteReplyCapability GetCapability(bool allowRemoteReply, bool channelReady = true)
    {
        return new RemoteReplyCapability
        {
            Enabled = allowRemoteReply,
            AntigravityReady = IsAntigravityBridgeReady(),
            CodexReady = !string.IsNullOrEmpty(ResolveCodexExecutable()),
            ChannelReady = channelReady
        };
    }

    public bool IsAntigravityBridgeReady(bool forceRefresh = false)
    {
        if (!forceRefresh && (DateTime.UtcNow - _lastAgProbeUtc).TotalSeconds < 4)
        {
            return _cachedAgBridgeReady;
        }
        _lastAgProbeUtc = DateTime.UtcNow;

        try
        {
            var statePath = GetBridgeStateFilePath();
            if (!File.Exists(statePath))
            {
                _cachedAgBridgeReady = false;
                return false;
            }
            using var doc = JsonDocument.Parse(File.ReadAllText(statePath));
            var r = doc.RootElement;
            int port = r.TryGetProperty("port", out var pEl) && pEl.TryGetInt32(out var p) ? p : 0;
            int pid = r.TryGetProperty("pid", out var pidEl) && pidEl.TryGetInt32(out var pv) ? pv : 0;
            string token = r.TryGetProperty("token", out var tEl) ? (tEl.GetString() ?? "") : "";
            if (port <= 0 || string.IsNullOrEmpty(token))
            {
                _cachedAgBridgeReady = false;
                return false;
            }
            if (pid > 0)
            {
                try
                {
                    using var proc = Process.GetProcessById(pid);
                    _cachedAgBridgeReady = !proc.HasExited;
                    return _cachedAgBridgeReady;
                }
                catch
                {
                    _cachedAgBridgeReady = false;
                    return false;
                }
            }
            _cachedAgBridgeReady = true;
            return true;
        }
        catch
        {
            _cachedAgBridgeReady = false;
            return false;
        }
    }

    public string? ResolveCodexExecutable(bool forceRefresh = false)
    {
        // 如果之前只命中了旧版 .sandbox-bin，每 15 秒允许重新探测一次以优先切到 Codex 桌面端新版 CLI
        bool isFallbackSandbox = !string.IsNullOrEmpty(_cachedCodexExe) &&
                                 _cachedCodexExe.Contains(".sandbox-bin", StringComparison.OrdinalIgnoreCase);

        if (!forceRefresh && !isFallbackSandbox && !string.IsNullOrEmpty(_cachedCodexExe) && File.Exists(_cachedCodexExe))
        {
            return _cachedCodexExe;
        }
        if (!forceRefresh && (DateTime.UtcNow - _lastCodexProbeUtc).TotalSeconds < 15)
        {
            return _cachedCodexExe;
        }
        _lastCodexProbeUtc = DateTime.UtcNow;

        var candidates = new List<string>();

        // 1. 优先从正在运行的 Codex 桌面端进程直接获取内置新版 codex.exe（支持 codex queue --resume）
        try
        {
            foreach (var proc in Process.GetProcessesByName("codex"))
            {
                try
                {
                    var p = proc.MainModule?.FileName;
                    if (!string.IsNullOrWhiteSpace(p) &&
                        !p.Contains(".sandbox-bin", StringComparison.OrdinalIgnoreCase))
                    {
                        candidates.Add(p);
                    }
                }
                catch { }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch { }

        // 2. 通过当前用户 HKCU MSIX 包注册表定位 Codex 桌面端安装目录（零管理员权限，免受 WindowsApps 枚举拒绝）
        try
        {
            using var pkgRoot = Registry.CurrentUser.OpenSubKey(
                @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages");
            if (pkgRoot != null)
            {
                foreach (var subName in pkgRoot.GetSubKeyNames()
                             .Where(n => n.StartsWith("OpenAI.Codex_", StringComparison.OrdinalIgnoreCase))
                             .OrderByDescending(n => n, StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        using var sub = pkgRoot.OpenSubKey(subName);
                        var rootDir = sub?.GetValue("PackageRootFolder") as string;
                        if (!string.IsNullOrWhiteSpace(rootDir))
                        {
                            candidates.Add(Path.Combine(rootDir, "app", "resources", "codex.exe"));
                        }
                    }
                    catch { }
                }
            }
        }
        catch { }

        // 3. PATH 查找
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var seg in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var dir = seg.Trim().Trim('"');
            if (string.IsNullOrEmpty(dir)) continue;
            candidates.Add(Path.Combine(dir, "codex.exe"));
            candidates.Add(Path.Combine(dir, "codex.cmd"));
        }

        // 4. Microsoft Store WindowsApps 别名
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(localApp))
        {
            candidates.Add(Path.Combine(localApp, "Microsoft", "WindowsApps", "codex.exe"));
        }

        // 5. 直接列举 WindowsApps（若本机有权限）
        try
        {
            const string winApps = @"C:\Program Files\WindowsApps";
            if (Directory.Exists(winApps))
            {
                foreach (var pkgDir in Directory.EnumerateDirectories(winApps, "OpenAI.Codex_*")
                             .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    candidates.Add(Path.Combine(pkgDir, "app", "resources", "codex.exe"));
                }
            }
        }
        catch { }

        // 6. 最低优先级兜底：~/.codex/.sandbox-bin/codex.exe（版本往往较旧，可能不含 queue 子命令）
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        candidates.Add(Path.Combine(home, ".codex", ".sandbox-bin", "codex.exe"));

        foreach (var path in candidates)
        {
            try
            {
                if (File.Exists(path))
                {
                    _cachedCodexExe = path;
                    return path;
                }
            }
            catch { }
        }

        _cachedCodexExe = null;
        return null;
    }

    public async Task<ReplyExecutionResult> ExecuteReplyAsync(ReplyCommandRequest req, bool allowRemoteReply)
    {
        var source = (req.Source ?? "").Trim().ToLowerInvariant();
        var sessionId = (req.SessionId ?? "").Trim();
        var message = (req.Message ?? "").Trim();
        var sessionName = (req.SessionName ?? "").Trim();

        if (!allowRemoteReply)
        {
            return Fail(403, source, sessionId, "电脑端未开启「允许手机远程回复」开关，请先在电脑端勾选开启");
        }
        if (source is not ("antigravity" or "codex"))
        {
            return Fail(400, source, sessionId, "不支持的会话来源（仅支持反重力与 Codex）");
        }
        if (string.IsNullOrEmpty(sessionId))
        {
            return Fail(400, source, sessionId, "缺少目标会话 ID");
        }
        if (sessionId.StartsWith("test-", StringComparison.OrdinalIgnoreCase) ||
            sessionId.StartsWith("cloud-test-", StringComparison.OrdinalIgnoreCase))
        {
            return Fail(400, source, sessionId, "测试通知不是真实会话，请点开真实反重力或 Codex 会话后再回复");
        }
        if (!SafeSessionIdRegex.IsMatch(sessionId) || sessionId.Contains(".."))
        {
            return Fail(400, source, sessionId, "会话 ID 格式无效");
        }
        if (string.IsNullOrEmpty(message))
        {
            return Fail(400, source, sessionId, "回复内容不能为空");
        }
        if (message.Length > MaxReplyMessageChars)
        {
            return Fail(400, source, sessionId, $"回复内容过长（最多 {MaxReplyMessageChars} 字）");
        }

        string shortTitle = string.IsNullOrEmpty(sessionName)
            ? sessionId[..Math.Min(8, sessionId.Length)]
            : MonitorHelpers.FirstLine(sessionName, 24);
        string previewMsg = MonitorHelpers.FirstLine(message, 40);
        _log($"收到手机远程回复 → [{(source == "codex" ? "Codex" : "反重力")}] {shortTitle}：{previewMsg}");

        if (source == "antigravity")
        {
            return await ReplyToAntigravityAsync(sessionId, message);
        }
        return await ReplyToCodexAsync(sessionId, message);
    }

    private async Task<ReplyExecutionResult> ReplyToAntigravityAsync(string conversationId, string message)
    {
        var statePath = GetBridgeStateFilePath();
        if (!File.Exists(statePath))
        {
            _cachedAgBridgeReady = false;
            return Fail(503, "antigravity", conversationId,
                "反重力回复桥接插件未启动（请确保反重力桌面端已打开；换新电脑时请在电脑端点击「安装反重力插件」）");
        }

        int port;
        string token;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(statePath));
            var r = doc.RootElement;
            port = r.TryGetProperty("port", out var pEl) && pEl.TryGetInt32(out var pv) ? pv : 0;
            token = r.TryGetProperty("token", out var tEl) ? (tEl.GetString() ?? "") : "";
        }
        catch (Exception ex)
        {
            return Fail(503, "antigravity", conversationId, $"读取反重力桥接状态失败：{ex.Message}");
        }

        if (port <= 0 || string.IsNullOrEmpty(token))
        {
            return Fail(503, "antigravity", conversationId, "反重力回复桥接状态无效，请确认反重力桌面端处于运行中");
        }

        try
        {
            var payload = new
            {
                conversationId,
                message,
                asUser = true
            };
            using var httpReq = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/reply");
            httpReq.Headers.Add("X-Bridge-Token", token);
            httpReq.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

            using var resp = await _loopbackHttp.SendAsync(httpReq);
            var text = await resp.Content.ReadAsStringAsync();

            using var resDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text);
            var root = resDoc.RootElement;
            bool ok = resp.IsSuccessStatusCode &&
                      root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
            string mode = root.TryGetProperty("mode", out var mEl) ? (mEl.GetString() ?? "as_user") : "as_user";
            string err = root.TryGetProperty("error", out var eEl) ? (eEl.GetString() ?? "") : "";

            if (ok)
            {
                _cachedAgBridgeReady = true;
                _log($"反重力远程回复投递成功（会话 {conversationId[..Math.Min(8, conversationId.Length)]}…，mode={mode}）");
                return new ReplyExecutionResult
                {
                    Ok = true,
                    StatusCode = 200,
                    Source = "antigravity",
                    SessionId = conversationId,
                    Mode = mode,
                    Message = "已投递到反重力原会话，模型即将开始处理"
                };
            }

            string detail = string.IsNullOrWhiteSpace(err) ? $"桥接返回 HTTP {(int)resp.StatusCode}" : err;
            _log($"反重力远程回复失败：{detail}");
            return Fail(502, "antigravity", conversationId, $"反重力投递失败：{detail}");
        }
        catch (Exception ex)
        {
            _cachedAgBridgeReady = false;
            _log($"连接反重力回复桥接失败：{ex.Message}");
            return Fail(503, "antigravity", conversationId,
                "无法连接反重力回复桥接插件（请确认反重力客户端已打开且插件已启用）");
        }
    }

    private async Task<ReplyExecutionResult> ReplyToCodexAsync(string threadId, string message)
    {
        var codexExe = ResolveCodexExecutable();
        if (string.IsNullOrEmpty(codexExe))
        {
            return Fail(503, "codex", threadId, "本机未找到 codex.exe（请确认已安装 Codex 桌面端或 Codex CLI）");
        }

        var sessionCwd = ResolveCodexSessionCwd(threadId);
        var queueArgs = new List<string> { "queue", "--thread", threadId, "--message", message, "--resume" };
        if (!string.IsNullOrWhiteSpace(sessionCwd) && Directory.Exists(sessionCwd))
        {
            queueArgs.Add("-C");
            queueArgs.Add(sessionCwd);
        }

        // 模式 A（优先）：调用官方 codex queue --thread <id> --message <msg> --resume 唤醒 Codex 桌面端原会话
        var queueRes = await RunProcessWithArgsAsync(
            codexExe,
            queueArgs,
            timeoutMs: 14000,
            workingDirectory: sessionCwd);

        string combined = $"{queueRes.Stdout}\n{queueRes.Stderr}";
        bool resumeWarn = Regex.IsMatch(combined, @"failed to resume|could not resume|not running|daemon", RegexOptions.IgnoreCase);

        if (queueRes.ExitCode == 0 && !resumeWarn)
        {
            _log($"Codex 桌面端远程回复投递成功（会话 {threadId[..Math.Min(8, threadId.Length)]}…）");
            return new ReplyExecutionResult
            {
                Ok = true,
                StatusCode = 200,
                Source = "codex",
                SessionId = threadId,
                Mode = "codex_queue",
                Message = "已投递到 Codex 桌面端原会话并唤醒执行"
            };
        }

        // 模式 B（兜底）：若桌面端未运行或当前 CLI 不含 queue，启动后台 codex exec resume --skip-git-repo-check 接续原会话上下文
        _log($"codex queue 未能直接唤醒桌面端（exit={queueRes.ExitCode}），尝试后台 codex exec resume 兜底…");
        var resumeStart = await StartCodexExecResumeAsync(codexExe, threadId, message, sessionCwd);
        if (resumeStart.StartedOk)
        {
            _log($"Codex 后台续跑已启动（会话 {threadId[..Math.Min(8, threadId.Length)]}…）");
            return new ReplyExecutionResult
            {
                Ok = true,
                StatusCode = 200,
                Source = "codex",
                SessionId = threadId,
                Mode = "codex_exec_resume",
                Message = "已通过 Codex CLI 接续原会话在后台执行，完成后会自动推送结果"
            };
        }

        string errMsg = !string.IsNullOrWhiteSpace(resumeStart.Error)
            ? resumeStart.Error
            : (!string.IsNullOrWhiteSpace(queueRes.Stderr) ? queueRes.Stderr : queueRes.Stdout);
        if (string.IsNullOrWhiteSpace(errMsg)) errMsg = $"codex 退出码 {queueRes.ExitCode}";
        _log($"Codex 远程回复失败：{MonitorHelpers.FirstLine(errMsg, 120)}");
        return Fail(502, "codex", threadId, $"Codex 投递失败：{MonitorHelpers.FirstLine(errMsg, 160)}");
    }

    private string? ResolveCodexSessionCwd(string threadId)
    {
        try
        {
            var sessionsDir = Path.Combine(_getCodexHome(), "sessions");
            if (!Directory.Exists(sessionsDir)) return null;

            string? FindRollout(string dir)
            {
                try
                {
                    foreach (var file in Directory.EnumerateFiles(dir, "*.jsonl").OrderByDescending(x => x, StringComparer.OrdinalIgnoreCase))
                    {
                        if (Path.GetFileName(file).Contains(threadId, StringComparison.OrdinalIgnoreCase)) return file;
                    }
                    foreach (var sub in Directory.EnumerateDirectories(dir).OrderByDescending(x => x, StringComparer.OrdinalIgnoreCase))
                    {
                        var hit = FindRollout(sub);
                        if (hit != null) return hit;
                    }
                }
                catch { }
                return null;
            }

            var rolloutPath = FindRollout(sessionsDir);
            if (string.IsNullOrEmpty(rolloutPath) || !File.Exists(rolloutPath)) return null;

            using var fs = new FileStream(rolloutPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            for (int i = 0; i < 6; i++)
            {
                var line = sr.ReadLine();
                if (line == null) break;
                if (!line.Contains("\"session_meta\"", StringComparison.Ordinal)) continue;
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("payload", out var payload) &&
                    payload.TryGetProperty("cwd", out var cwdEl) &&
                    cwdEl.GetString() is string cwd &&
                    !string.IsNullOrWhiteSpace(cwd) &&
                    Directory.Exists(cwd))
                {
                    return cwd;
                }
            }
        }
        catch { }
        return null;
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunProcessWithArgsAsync(
        string exePath,
        IEnumerable<string> args,
        int timeoutMs,
        string? workingDirectory = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        if (!string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory))
        {
            psi.WorkingDirectory = workingDirectory;
        }
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = new Process { StartInfo = psi };
        try
        {
            proc.Start();
            try { proc.StandardInput.Close(); } catch { }
            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();

            using var cts = new CancellationTokenSource(timeoutMs);
            try
            {
                await proc.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return (-1, "", "执行超时");
            }

            return (proc.ExitCode, (await outTask).Trim(), (await errTask).Trim());
        }
        catch (Exception ex)
        {
            return (-1, "", ex.Message);
        }
    }

    private async Task<(bool StartedOk, string Error)> StartCodexExecResumeAsync(
        string exePath,
        string threadId,
        string message,
        string? workingDirectory = null)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            if (!string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory))
            {
                psi.WorkingDirectory = workingDirectory;
            }
            psi.ArgumentList.Add("exec");
            psi.ArgumentList.Add("resume");
            psi.ArgumentList.Add("--skip-git-repo-check");
            psi.ArgumentList.Add("--all");
            psi.ArgumentList.Add(threadId);
            psi.ArgumentList.Add(message);

            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            if (!proc.Start())
            {
                proc.Dispose();
                return (false, "无法启动 codex exec resume 进程");
            }
            try { proc.StandardInput.Close(); } catch { }

            var stderrBuf = new StringBuilder();
            proc.OutputDataReceived += (_, _) => { };
            proc.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data) && stderrBuf.Length < 1024)
                {
                    stderrBuf.AppendLine(e.Data);
                }
            };
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            // 观察 1.5 秒：若立刻异常退出则返回具体错误，否则放行后台继续运行（由 CodexWatcher 接管完成通知）
            var earlyExitTask = proc.WaitForExitAsync();
            var completed = await Task.WhenAny(earlyExitTask, Task.Delay(1500));
            if (completed == earlyExitTask)
            {
                int code = proc.ExitCode;
                proc.Dispose();
                if (code == 0) return (true, "");
                return (false, stderrBuf.ToString().Trim());
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await earlyExitTask;
                    if (proc.ExitCode != 0)
                    {
                        var err = MonitorHelpers.FirstLine(stderrBuf.ToString(), 120);
                        _log($"Codex 后台续跑退出（code={proc.ExitCode}）：{err}");
                    }
                }
                catch { }
                finally
                {
                    proc.Dispose();
                }
            });
            return (true, "");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>
    /// 换电脑一键部署/修复反重力官方 Sidecar 回复桥接插件到 ~/.gemini/config/plugins/ai-session-monitor/
    /// </summary>
    public (bool Ok, string Message) InstallOrRepairAntigravityPlugin()
    {
        try
        {
            var pluginDir = GetAntigravityPluginDir();
            var assetsDir = Path.Combine(pluginDir, "assets");
            var sidecarDir = Path.Combine(pluginDir, "sidecars", "reply_bridge");
            Directory.CreateDirectory(assetsDir);
            Directory.CreateDirectory(sidecarDir);

            // 优先从随包携带的 antigravity-plugin 目录复制；若独立运行单文件 EXE，则写入内置标准版本
            var bundledDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "antigravity-plugin", "ai-session-monitor"));
            if (Directory.Exists(bundledDir) && File.Exists(Path.Combine(bundledDir, "sidecars", "reply_bridge", "bridge.mjs")))
            {
                File.Copy(Path.Combine(bundledDir, "plugin.json"), Path.Combine(pluginDir, "plugin.json"), true);
                File.Copy(Path.Combine(bundledDir, "assets", "logo.svg"), Path.Combine(assetsDir, "logo.svg"), true);
                File.Copy(Path.Combine(bundledDir, "sidecars", "reply_bridge", "sidecar.json"), Path.Combine(sidecarDir, "sidecar.json"), true);
                File.Copy(Path.Combine(bundledDir, "sidecars", "reply_bridge", "bridge.mjs"), Path.Combine(sidecarDir, "bridge.mjs"), true);
            }
            else
            {
                File.WriteAllText(Path.Combine(pluginDir, "plugin.json"), EmbeddedPluginJson, Encoding.UTF8);
                File.WriteAllText(Path.Combine(assetsDir, "logo.svg"), EmbeddedLogoSvg, Encoding.UTF8);
                File.WriteAllText(Path.Combine(sidecarDir, "sidecar.json"), EmbeddedSidecarJson, Encoding.UTF8);
                File.WriteAllText(Path.Combine(sidecarDir, "bridge.mjs"), EmbeddedBridgeMjs, Encoding.UTF8);
            }

            _log($"已部署反重力回复桥接插件至：{pluginDir}");
            return (true, $"已安装反重力回复桥接插件到：\n{pluginDir}\n\n反重力客户端会自动加载并启动该插件（如未立即就绪，重启一次反重力客户端即可）。");
        }
        catch (Exception ex)
        {
            return (false, $"安装反重力插件失败：{ex.Message}");
        }
    }

    private static ReplyExecutionResult Fail(int code, string source, string sessionId, string error) => new()
    {
        Ok = false,
        StatusCode = code,
        Source = source,
        SessionId = sessionId,
        Error = error
    };

    public void Dispose()
    {
        _loopbackHttp.Dispose();
    }

    private const string EmbeddedPluginJson = """
{
  "name": "ai-session-monitor",
  "displayName": "AI 会话哨兵 · 回复桥接",
  "description": "将本机 AI 会话哨兵收到的手机远程回复，通过官方 agentapi 安全投递到对应的反重力会话。",
  "version": "1.0.0",
  "logo": "assets/logo.svg"
}
""";

    private const string EmbeddedLogoSvg = """
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 128 128" width="128" height="128">
  <rect x="12" y="12" width="104" height="104" rx="26" fill="#FFFFFF" stroke="#E2E6EE" stroke-width="3"/>
  <path d="M64 33c-14.5 0-24.5 10.6-24.5 25v11.5c0 4.4-2.1 8.5-5.6 11.1-.9.7-1.4 1.8-1.4 2.9 0 2 1.6 3.5 3.6 3.5h55.8c2 0 3.6-1.5 3.6-3.5 0-1.1-.5-2.2-1.4-2.9-3.5-2.6-5.6-6.7-5.6-11.1V58c0-14.4-10-25-24.5-25z" fill="#1E293B"/>
  <path d="M55 91a9 9 0 0 0 18 0H55z" fill="#1E293B"/>
  <circle cx="88" cy="40" r="11" fill="#2563EB" stroke="#FFFFFF" stroke-width="4"/>
</svg>
""";

    private const string EmbeddedSidecarJson = """
{
  "command": "node",
  "args": ["bridge.mjs"],
  "restart_policy": "always",
  "display_name": "AI 会话哨兵 · 反重力回复桥接",
  "description": "仅监听本机回环地址，接收 AI 会话哨兵 EXE 转发的手机远程回复，并通过官方 agentapi 投递给指定反重力会话。"
}
""";

    private const string EmbeddedBridgeMjs = """
import { execFile } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { existsSync, mkdirSync, readFileSync, renameSync, unlinkSync, writeFileSync } from 'node:fs';
import http from 'node:http';
import { homedir } from 'node:os';
import { join } from 'node:path';

const PREFERRED_PORT = 18769;
const MAX_BODY_BYTES = 256 * 1024;
const MAX_MESSAGE_CHARS = 32000;
const AGENTAPI_TIMEOUT_MS = 30000;
const ID_RE = /^[A-Za-z0-9][A-Za-z0-9_.:/-]{3,160}$/;
const BRIDGE_TOKEN = randomBytes(24).toString('hex');
const STARTED_AT = new Date().toISOString();

function getStateFilePath() {
  const localAppData = process.env.LOCALAPPDATA || join(homedir(), 'AppData', 'Local');
  const dir = join(localAppData, 'AISessionMonitor');
  mkdirSync(dir, { recursive: true });
  return join(dir, 'ag-bridge.json');
}

function resolveAgentApiInvocation() {
  const candidates = [];
  if (process.env.ANTIGRAVITY_AGENTAPI_EXE) {
    candidates.push(process.env.ANTIGRAVITY_AGENTAPI_EXE.trim().replace(/^"+|"+$/g, ''));
  }
  const pathEnv = process.env.PATH || process.env.Path || '';
  for (const seg of pathEnv.split(process.platform === 'win32' ? ';' : ':')) {
    const dir = seg.trim().replace(/^"+|"+$/g, '');
    if (!dir) continue;
    if (process.platform === 'win32') {
      candidates.push(join(dir, 'agentapi.exe'), join(dir, 'agentapi.bat'), join(dir, 'agentapi.cmd'));
    } else {
      candidates.push(join(dir, 'agentapi'));
    }
  }
  const userBin = join(homedir(), '.gemini', 'antigravity', 'bin');
  candidates.push(join(userBin, 'agentapi.exe'), join(userBin, 'agentapi.bat'), join(userBin, 'agentapi'));
  for (const file of candidates) {
    if (!existsSync(file)) continue;
    if (process.platform === 'win32' && /\.(bat|cmd)$/i.test(file)) {
      try {
        const content = readFileSync(file, 'utf8');
        const m = content.match(/"([^"]+?\.exe)"\s+agentapi/i);
        if (m && existsSync(m[1])) return { exe: m[1], prefixArgs: ['agentapi'], source: file };
      } catch {}
      return { exe: file, prefixArgs: [], useShell: true, source: file };
    }
    const isLangServer = /(?:^|[\\/])language_server(?:\.exe)?$/i.test(file);
    return { exe: file, prefixArgs: isLangServer ? ['agentapi'] : [], source: file };
  }
  return null;
}

function runAgentApi(subArgs) {
  return new Promise((resolve) => {
    const inv = resolveAgentApiInvocation();
    if (!inv) return resolve({ ok: false, exitCode: -1, stdout: '', stderr: '未找到反重力官方 agentapi 可执行文件。' });
    execFile(inv.exe, [...inv.prefixArgs, ...subArgs], {
      windowsHide: true,
      shell: Boolean(inv.useShell),
      timeout: AGENTAPI_TIMEOUT_MS,
      maxBuffer: 2 * 1024 * 1024,
      env: process.env,
    }, (err, stdout, stderr) => {
      const outStr = String(stdout || '').trim();
      const errStr = String(stderr || '').trim();
      if (err) return resolve({ ok: false, exitCode: typeof err.code === 'number' ? err.code : 1, stdout: outStr, stderr: errStr || err.message });
      resolve({ ok: true, exitCode: 0, stdout: outStr, stderr: errStr });
    });
  });
}

function readJsonBody(req) {
  return new Promise((resolve, reject) => {
    const chunks = [];
    let total = 0;
    req.on('data', (chunk) => {
      total += chunk.length;
      if (total > MAX_BODY_BYTES) { reject(new Error('请求体过大')); req.destroy(); return; }
      chunks.push(chunk);
    });
    req.on('end', () => {
      try { resolve(chunks.length ? JSON.parse(Buffer.concat(chunks).toString('utf8')) : {}); }
      catch { reject(new Error('JSON 格式无效')); }
    });
    req.on('error', reject);
  });
}

function sendJson(res, statusCode, payload) {
  const body = JSON.stringify(payload);
  res.writeHead(statusCode, { 'Content-Type': 'application/json; charset=utf-8', 'Content-Length': Buffer.byteLength(body), 'Cache-Control': 'no-store' });
  res.end(body);
}

const server = http.createServer(async (req, res) => {
  const url = new URL(req.url || '/', 'http://127.0.0.1');
  const authed = String(req.headers['x-bridge-token'] || '').trim() === BRIDGE_TOKEN;
  if (req.method === 'GET' && url.pathname === '/health') {
    const inv = resolveAgentApiInvocation();
    return sendJson(res, 200, { ok: true, service: 'ag-reply-bridge', version: '1.1.0', pid: process.pid, startedAt: STARTED_AT, agentApiReady: Boolean(inv) });
  }
  if (!authed) return sendJson(res, 401, { ok: false, error: '桥接密钥校验失败' });
  if (req.method === 'GET' && url.pathname === '/conversations') {
    const lsAddr = String(process.env.ANTIGRAVITY_LS_ADDRESS || '').trim();
    const csrf = String(process.env.ANTIGRAVITY_CSRF_TOKEN || '').trim();
    if (!lsAddr || !csrf) return sendJson(res, 503, { ok: false, error: '缺少反重力本机服务凭证' });
    const maxItems = Math.max(10, Math.min(200, Number(url.searchParams.get('limit') || 100)));
    try {
      const hostPort = lsAddr.replace(/^https?:\/\//i, '').replace(/^localhost:/i, '127.0.0.1:');
      const all = [];
      let pageToken = '';
      for (let page = 0; page < 4 && all.length < maxItems; page++) {
        const resp = await fetch(`http://${hostPort}/product.v1.ConversationService/ListConversations`, {
          method: 'POST',
          headers: { 'Content-Type': 'application/json', 'Connect-Protocol-Version': '1', 'x-antigravity-csrf-token': csrf },
          body: JSON.stringify({ pageSize: Math.min(100, maxItems - all.length), includeArchived: false, ...(pageToken ? { pageToken } : {}) }),
          signal: AbortSignal.timeout(5000),
        });
        if (!resp.ok) return sendJson(res, 502, { ok: false, error: `ConversationService HTTP ${resp.status}` });
        const data = await resp.json();
        const batch = Array.isArray(data.conversations) ? data.conversations : [];
        for (const c of batch) {
          if (!c || !c.id) continue;
          const title = String(c.annotations?.title || '').trim() || String(c.state?.summary || '').trim();
          all.push({ id: String(c.id), title, summary: String(c.state?.summary || '').trim(), runState: String(c.state?.runState || 'RUN_STATE_IDLE'), updateTime: String(c.state?.updateTime || ''), createTime: String(c.metadata?.createTime || ''), projectId: String(c.metadata?.projectId || '') });
        }
        pageToken = String(data.nextPageToken || '').trim();
        if (!pageToken || batch.length === 0) break;
      }
      return sendJson(res, 200, { ok: true, conversations: all });
    } catch (e) { return sendJson(res, 502, { ok: false, error: `查询反重力会话列表失败：${e.message}` }); }
  }
  if (req.method === 'POST' && url.pathname === '/reply') {
    let body;
    try { body = await readJsonBody(req); } catch (e) { return sendJson(res, 400, { ok: false, error: e.message }); }
    const conversationId = String(body.conversationId || '').trim();
    const message = String(body.message || '').trim();
    if (!conversationId || !ID_RE.test(conversationId) || conversationId.includes('..')) return sendJson(res, 400, { ok: false, error: '无效的反重力会话 ID' });
    if (!message || message.length > MAX_MESSAGE_CHARS) return sendJson(res, 400, { ok: false, error: '回复内容无效或过长' });
    const args = ['send-message', '--as-user', '--', conversationId, message];
    let result = await runAgentApi(args);
    if (!result.ok && /unknown flag|usage:/i.test(`${result.stderr}\n${result.stdout}`)) {
      result = await runAgentApi(args.filter((x) => x !== '--'));
    }
    if (!result.ok) return sendJson(res, 502, { ok: false, mode: 'as_user', conversationId, error: result.stderr || result.stdout || `agentapi 退出码 ${result.exitCode}` });
    return sendJson(res, 200, { ok: true, mode: 'as_user', conversationId, stdout: result.stdout });
  }
  return sendJson(res, 404, { ok: false, error: 'Not Found' });
});

let stateFile = '';
function writeStateFile(port) {
  stateFile = getStateFilePath();
  const tmpFile = `${stateFile}.${process.pid}.tmp`;
  writeFileSync(tmpFile, JSON.stringify({ port, token: BRIDGE_TOKEN, pid: process.pid, startedAt: STARTED_AT, version: '1.0.0' }, null, 2), 'utf8');
  renameSync(tmpFile, stateFile);
}
function cleanupStateFile() {
  try {
    if (stateFile && existsSync(stateFile) && JSON.parse(readFileSync(stateFile, 'utf8'))?.pid === process.pid) unlinkSync(stateFile);
  } catch {}
}
function startListening(port) {
  server.once('error', (err) => {
    if (err && err.code === 'EADDRINUSE' && port !== 0) return startListening(0);
    process.exit(1);
  });
  server.listen(port, '127.0.0.1', () => {
    const addr = server.address();
    writeStateFile(typeof addr === 'object' && addr ? addr.port : port);
  });
}
process.on('SIGINT', () => { cleanupStateFile(); process.exit(0); });
process.on('SIGTERM', () => { cleanupStateFile(); process.exit(0); });
process.on('exit', cleanupStateFile);
startListening(PREFERRED_PORT);
""";
}
