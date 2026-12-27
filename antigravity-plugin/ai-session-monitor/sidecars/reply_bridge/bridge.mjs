/**
 * AI 会话哨兵 · 反重力官方 Sidecar 回复桥接服务
 *
 * 职责：
 * 1. 仅监听本机回环地址 127.0.0.1（优先 18769，冲突自动回退随机空闲端口）；
 * 2. 生成启动期随机密钥，写入 %LOCALAPPDATA%\AISessionMonitor\ag-bridge.json；
 * 3. 接收本机 AI会话哨兵.exe 的 /reply 请求，调用官方 agentapi 向指定反重力会话发送消息。
 */
import { execFile } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import {
  existsSync,
  mkdirSync,
  readFileSync,
  renameSync,
  unlinkSync,
  writeFileSync,
} from 'node:fs';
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

/**
 * 解析官方 agentapi 底层可执行文件，避免 Windows cmd.exe 破坏多行文本/引号/中文。
 */
function resolveAgentApiInvocation() {
  const candidates = [];

  // 0. 优先使用反重力注入的 ANTIGRAVITY_AGENTAPI_EXE
  if (process.env.ANTIGRAVITY_AGENTAPI_EXE) {
    candidates.push(process.env.ANTIGRAVITY_AGENTAPI_EXE.trim().replace(/^"+|"+$/g, ''));
  }

  // 1. 优先检查 PATH 中的 agentapi（Sidecar 进程由反重力自动注入）
  const pathEnv = process.env.PATH || process.env.Path || '';
  for (const seg of pathEnv.split(process.platform === 'win32' ? ';' : ':')) {
    const dir = seg.trim().replace(/^"+|"+$/g, '');
    if (!dir) continue;
    if (process.platform === 'win32') {
      candidates.push(join(dir, 'agentapi.exe'));
      candidates.push(join(dir, 'agentapi.bat'));
      candidates.push(join(dir, 'agentapi.cmd'));
    } else {
      candidates.push(join(dir, 'agentapi'));
    }
  }

  // 2. 标准安装路径兜底
  const userBin = join(homedir(), '.gemini', 'antigravity', 'bin');
  if (process.platform === 'win32') {
    candidates.push(join(userBin, 'agentapi.exe'));
    candidates.push(join(userBin, 'agentapi.bat'));
  } else {
    candidates.push(join(userBin, 'agentapi'));
  }

  for (const file of candidates) {
    if (!existsSync(file)) continue;
    if (process.platform === 'win32' && /\.(bat|cmd)$/i.test(file)) {
      // 从官方 agentapi.bat 中提取底层 language_server.exe，使用 shell:false 直接传递 argv
      try {
        const content = readFileSync(file, 'utf8');
        const m = content.match(/"([^"]+?\.exe)"\s+agentapi/i);
        if (m && existsSync(m[1])) {
          return { exe: m[1], prefixArgs: ['agentapi'], source: file };
        }
      } catch {
        // 忽略解析异常，继续尝试
      }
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
    if (!inv) {
      resolve({
        ok: false,
        exitCode: -1,
        stdout: '',
        stderr: '未找到反重力官方 agentapi 可执行文件。',
      });
      return;
    }

    const args = [...inv.prefixArgs, ...subArgs];
    execFile(
      inv.exe,
      args,
      {
        windowsHide: true,
        shell: Boolean(inv.useShell),
        timeout: AGENTAPI_TIMEOUT_MS,
        maxBuffer: 2 * 1024 * 1024,
        env: process.env,
      },
      (err, stdout, stderr) => {
        const outStr = String(stdout || '').trim();
        const errStr = String(stderr || '').trim();
        if (err) {
          const code = typeof err.code === 'number' ? err.code : 1;
          resolve({
            ok: false,
            exitCode: code,
            stdout: outStr,
            stderr: errStr || err.message,
          });
          return;
        }
        resolve({
          ok: true,
          exitCode: 0,
          stdout: outStr,
          stderr: errStr,
        });
      }
    );
  });
}

function readJsonBody(req) {
  return new Promise((resolve, reject) => {
    const chunks = [];
    let total = 0;
    req.on('data', (chunk) => {
      total += chunk.length;
      if (total > MAX_BODY_BYTES) {
        reject(new Error('请求体过大'));
        req.destroy();
        return;
      }
      chunks.push(chunk);
    });
    req.on('end', () => {
      try {
        const raw = Buffer.concat(chunks).toString('utf8');
        resolve(raw ? JSON.parse(raw) : {});
      } catch {
        reject(new Error('JSON 格式无效'));
      }
    });
    req.on('error', reject);
  });
}

function sendJson(res, statusCode, payload) {
  const body = JSON.stringify(payload);
  res.writeHead(statusCode, {
    'Content-Type': 'application/json; charset=utf-8',
    'Content-Length': Buffer.byteLength(body),
    'Cache-Control': 'no-store',
  });
  res.end(body);
}

function isAuthorized(req) {
  const token = String(req.headers['x-bridge-token'] || '').trim();
  return token.length > 0 && token === BRIDGE_TOKEN;
}

const server = http.createServer(async (req, res) => {
  const url = new URL(req.url || '/', 'http://127.0.0.1');

  if (req.method === 'GET' && url.pathname === '/health') {
    const inv = resolveAgentApiInvocation();
    const authed = isAuthorized(req);
    return sendJson(res, 200, {
      ok: true,
      service: 'ag-reply-bridge',
      version: '1.1.0',
      pid: process.pid,
      startedAt: STARTED_AT,
      agentApiReady: Boolean(inv),
      ...(authed
        ? {
            agentApiSource: inv?.source || '',
            hasLsAddress: Boolean(process.env.ANTIGRAVITY_LS_ADDRESS),
            hasCsrfToken: Boolean(process.env.ANTIGRAVITY_CSRF_TOKEN),
            envKeys: Object.keys(process.env).filter((k) =>
              /ANTIGRAVITY|SIDECAR|AGENT/i.test(k)
            ),
          }
        : {}),
    });
  }

  if (!isAuthorized(req)) {
    return sendJson(res, 401, { ok: false, error: '桥接密钥校验失败' });
  }

  // 官方文档化 ConversationService/ListConversations 只读代理：获取反重力侧边栏精确会话列表与标题
  if (req.method === 'GET' && url.pathname === '/conversations') {
    const lsAddr = String(process.env.ANTIGRAVITY_LS_ADDRESS || '').trim();
    const csrf = String(process.env.ANTIGRAVITY_CSRF_TOKEN || '').trim();
    if (!lsAddr || !csrf) {
      return sendJson(res, 503, { ok: false, error: '缺少反重力本机服务凭证' });
    }
    const maxItems = Math.max(10, Math.min(200, Number(url.searchParams.get('limit') || 100)));
    try {
      const hostPort = lsAddr
        .replace(/^https?:\/\//i, '')
        .replace(/^localhost:/i, '127.0.0.1:');
      const all = [];
      let pageToken = '';
      for (let page = 0; page < 4 && all.length < maxItems; page++) {
        const reqBody = {
          pageSize: Math.min(100, maxItems - all.length),
          includeArchived: false,
          ...(pageToken ? { pageToken } : {}),
        };
        const resp = await fetch(`http://${hostPort}/product.v1.ConversationService/ListConversations`, {
          method: 'POST',
          headers: {
            'Content-Type': 'application/json',
            'Connect-Protocol-Version': '1',
            'x-antigravity-csrf-token': csrf,
          },
          body: JSON.stringify(reqBody),
          signal: AbortSignal.timeout(5000),
        });
        if (!resp.ok) {
          return sendJson(res, 502, { ok: false, error: `ConversationService HTTP ${resp.status}` });
        }
        const data = await resp.json();
        const batch = Array.isArray(data.conversations) ? data.conversations : [];
        for (const c of batch) {
          if (!c || !c.id) continue;
          const title = String(c.annotations?.title || '').trim() || String(c.state?.summary || '').trim();
          all.push({
            id: String(c.id),
            title,
            summary: String(c.state?.summary || '').trim(),
            runState: String(c.state?.runState || 'RUN_STATE_IDLE'),
            updateTime: String(c.state?.updateTime || ''),
            createTime: String(c.metadata?.createTime || ''),
            projectId: String(c.metadata?.projectId || ''),
          });
        }
        pageToken = String(data.nextPageToken || '').trim();
        if (!pageToken || batch.length === 0) break;
      }
      return sendJson(res, 200, { ok: true, conversations: all });
    } catch (e) {
      return sendJson(res, 502, { ok: false, error: `查询反重力会话列表失败：${e.message}` });
    }
  }

  if (req.method === 'POST' && url.pathname === '/reply') {
    let body;
    try {
      body = await readJsonBody(req);
    } catch (e) {
      return sendJson(res, 400, { ok: false, error: e.message });
    }

    const conversationId = String(body.conversationId || '').trim();
    const message = String(body.message || '').trim();
    const preferAsUser = body.asUser !== false;
    const model = String(body.model || '').trim();

    if (!conversationId || !ID_RE.test(conversationId) || conversationId.includes('..')) {
      return sendJson(res, 400, { ok: false, error: '无效的反重力会话 ID' });
    }
    if (!message) {
      return sendJson(res, 400, { ok: false, error: '回复内容不能为空' });
    }
    if (message.length > MAX_MESSAGE_CHARS) {
      return sendJson(res, 400, {
        ok: false,
        error: `回复内容超过长度上限（最多 ${MAX_MESSAGE_CHARS} 字符）`,
      });
    }

    const args = ['send-message'];
    if (preferAsUser) {
      args.push('--as-user');
      if (model && /^[A-Za-z0-9._-]+$/.test(model)) {
        args.push(`--model=${model}`);
      }
    } else {
      args.push('--title=来自手机 AI 会话哨兵的回复');
    }
    args.push('--', conversationId, message);

    let result = await runAgentApi(args);
    let usedMode = preferAsUser ? 'as_user' : 'agent_message';

    // 如果带 "--" 导致参数不被旧版识别，则回退为不带 "--" 重试（conversationId 已通过正则校验，不含前导 "-"）
    if (!result.ok && /unknown flag|usage:/i.test(`${result.stderr}\n${result.stdout}`)) {
      const retryArgs = args.filter((x) => x !== '--');
      result = await runAgentApi(retryArgs);
    }

    // 如果 --as-user 被当前版本拒绝且调用方允许兜底，可按需记录明确错误（默认不偷偷降级，以免误导）
    if (!result.ok && preferAsUser && body.fallbackToAgentMessage === true) {
      const fbArgs = ['send-message', '--title=来自手机 AI 会话哨兵的回复', conversationId, message];
      const fb = await runAgentApi(fbArgs);
      if (fb.ok) {
        result = fb;
        usedMode = 'agent_message_fallback';
      }
    }

    if (!result.ok) {
      return sendJson(res, 502, {
        ok: false,
        mode: usedMode,
        conversationId,
        error: result.stderr || result.stdout || `agentapi 退出码 ${result.exitCode}`,
        stdout: result.stdout,
        stderr: result.stderr,
      });
    }

    return sendJson(res, 200, {
      ok: true,
      mode: usedMode,
      conversationId,
      stdout: result.stdout,
      stderr: result.stderr,
    });
  }

  if (req.method === 'POST' && url.pathname === '/metadata') {
    let body;
    try {
      body = await readJsonBody(req);
    } catch (e) {
      return sendJson(res, 400, { ok: false, error: e.message });
    }
    const conversationId = String(body.conversationId || '').trim();
    if (!conversationId || !ID_RE.test(conversationId)) {
      return sendJson(res, 400, { ok: false, error: '无效的反重力会话 ID' });
    }
    const result = await runAgentApi(['get-conversation-metadata', conversationId]);
    return sendJson(res, result.ok ? 200 : 502, {
      ok: result.ok,
      conversationId,
      stdout: result.stdout,
      stderr: result.stderr,
    });
  }

  return sendJson(res, 404, { ok: false, error: 'Not Found' });
});

let stateFile = '';

function writeStateFile(port) {
  stateFile = getStateFilePath();
  const tmpFile = `${stateFile}.${process.pid}.tmp`;
  const payload = {
    port,
    token: BRIDGE_TOKEN,
    pid: process.pid,
    startedAt: STARTED_AT,
    version: '1.1.0',
  };
  writeFileSync(tmpFile, JSON.stringify(payload, null, 2), 'utf8');
  renameSync(tmpFile, stateFile);
}

function cleanupStateFile() {
  try {
    if (stateFile && existsSync(stateFile)) {
      const current = JSON.parse(readFileSync(stateFile, 'utf8'));
      if (current && current.pid === process.pid) {
        unlinkSync(stateFile);
      }
    }
  } catch {
    // 忽略清理异常
  }
}

function startListening(port) {
  server.once('error', (err) => {
    if (err && err.code === 'EADDRINUSE' && port !== 0) {
      console.error(`[ag-reply-bridge] 端口 ${port} 已被占用，自动切换到随机空闲端口`);
      startListening(0);
      return;
    }
    console.error(`[ag-reply-bridge] 启动失败: ${err?.message || err}`);
    process.exit(1);
  });

  server.listen(port, '127.0.0.1', () => {
    const addr = server.address();
    const actualPort = typeof addr === 'object' && addr ? addr.port : port;
    writeStateFile(actualPort);
    console.log(
      `[ag-reply-bridge] 已启动 127.0.0.1:${actualPort} (pid=${process.pid}, agentapi=${
        resolveAgentApiInvocation() ? 'ready' : 'missing'
      })`
    );
  });
}

process.on('SIGINT', () => {
  cleanupStateFile();
  process.exit(0);
});
process.on('SIGTERM', () => {
  cleanupStateFile();
  process.exit(0);
});
process.on('exit', cleanupStateFile);

startListening(PREFERRED_PORT);
