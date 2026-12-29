/**
 * AI 会话哨兵（AI Session Monitor）开源版全链路合成回归测试
 *
 * 特点：100% 使用临时目录与合成数据，不依赖任何本机私有会话或个人配置，
 * 可在任意 Windows 开发机与 GitHub Actions 环境直接运行。
 *
 * 覆盖场景：
 *   1. PC EXE (v2.7.0) + 云中继 EXE (v2.5.0) 建连、Codex 最新回复排序与识别码防重拦截 (HTTP 409)
 *   2. 360 KB 超长工具日志自适应逆序扫描 + NTFS 旧父目录 mtime 活跃会话捕获 + 后台任务生命周期防误判
 *   3. 最终答复精准推送 1 次 + 云中继 RPC 聊天记录转发 + 手机上传附件聊天历史图片/文件芯片解析
 *   4. 无大小限制流式上传（6 MB 二进制直传 LAN + 云中继 EXE 暂存与阅后即焚）+ 电脑关闭秒级离线广播 (< 3s)
 *   5. Linux / Node.js 版 cloud-relay/relay.mjs 无上限流式上传（6 MB + 阅后即焚）与秒级下线广播
 */
import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import { spawn } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const ROOT_DIR = path.resolve(__dirname, '..');
const PC_EXE = path.join(ROOT_DIR, '交付', 'AI会话哨兵.exe');
const RELAY_EXE = path.join(ROOT_DIR, '交付', 'AI会话哨兵-云中继.exe');
const RELAY_MJS = path.join(ROOT_DIR, 'cloud-relay', 'relay.mjs');

const tmpRoot = fs.mkdtempSync(path.join(os.tmpdir(), 'aisession-oss-e2e-'));
const procs = [];

function spawnManaged(exe, args, opts = {}) {
  const child = spawn(exe, args, { windowsHide: true, stdio: ['ignore', 'pipe', 'pipe'], ...opts });
  procs.push(child);
  return child;
}

async function waitFor(fn, timeoutMs = 15000, intervalMs = 200) {
  const start = Date.now();
  let lastErr;
  while (Date.now() - start < timeoutMs) {
    try {
      const val = await fn();
      if (val) return val;
    } catch (e) {
      lastErr = e;
    }
    await new Promise((r) => setTimeout(r, intervalMs));
  }
  throw lastErr || new Error('waitFor timed out');
}

function appendJsonl(filePath, obj) {
  fs.appendFileSync(filePath, JSON.stringify(obj) + '\n', 'utf8');
}

function openSseClient(url, headers) {
  const ac = new AbortController();
  const events = [];
  const waiters = [];

  const donePromise = (async () => {
    try {
      const res = await fetch(url, { headers, signal: ac.signal });
      assert.equal(res.status, 200, `SSE HTTP ${res.status}`);
      const reader = res.body.getReader();
      const dec = new TextDecoder();
      let buf = '';
      let evName = 'message';
      let dataLines = [];
      while (true) {
        const { done, value } = await reader.read();
        if (done) break;
        buf += dec.decode(value, { stream: true });
        let idx;
        while ((idx = buf.indexOf('\n')) >= 0) {
          const line = buf.slice(0, idx).replace(/\r$/, '');
          buf = buf.slice(idx + 1);
          if (line === '') {
            if (dataLines.length > 0) {
              const raw = dataLines.join('\n');
              let data = raw;
              try { data = JSON.parse(raw); } catch {}
              const item = { event: evName, data, at: Date.now() };
              events.push(item);
              for (let i = waiters.length - 1; i >= 0; i--) {
                if (waiters[i].pred(item)) {
                  const w = waiters.splice(i, 1)[0];
                  w.resolve(item);
                }
              }
            }
            evName = 'message';
            dataLines = [];
          } else if (line.startsWith('event:')) {
            evName = line.slice(6).trim();
          } else if (line.startsWith('data:')) {
            dataLines.push(line.slice(5).trim());
          }
        }
      }
    } catch (e) {
      if (e?.name !== 'AbortError') throw e;
    }
  })();

  return {
    waitForEvent(pred, timeoutMs = 5000) {
      const existing = events.find(pred);
      if (existing) return Promise.resolve(existing);
      return new Promise((resolve, reject) => {
        const timer = setTimeout(() => {
          reject(new Error(`SSE waitForEvent timed out after ${timeoutMs}ms`));
        }, timeoutMs);
        waiters.push({
          pred,
          resolve: (item) => {
            clearTimeout(timer);
            resolve(item);
          },
        });
      });
    },
    close() {
      ac.abort();
      return donePromise.catch(() => {});
    },
  };
}

async function run() {
  assert.ok(fs.existsSync(PC_EXE), `PC EXE not found: ${PC_EXE}`);
  assert.ok(fs.existsSync(RELAY_EXE), `Relay EXE not found: ${RELAY_EXE}`);

  const relayPort = 19981;
  const pcPort = 19982;
  const pcUdp = 19983;
  const pin = '556677';
  const cloudToken = 'ossSmokeChannel9988';

  const relayDir = path.join(tmpRoot, 'relay-exe');
  const pcDir = path.join(tmpRoot, 'pc');
  const fakeBrain = path.join(tmpRoot, 'brain');
  const fakeCodex = path.join(pcDir, 'codex');
  const fakeCodexSess = path.join(fakeCodex, 'sessions', '2026', '12', '27');
  fs.mkdirSync(relayDir, { recursive: true });
  fs.mkdirSync(pcDir, { recursive: true });
  fs.mkdirSync(fakeBrain, { recursive: true });
  fs.mkdirSync(fakeCodexSess, { recursive: true });

  // 准备合成 Codex 会话：验证按「真实最新回复时间」排序（而非陈旧的 session_index.jsonl updated_at）
  const cdxOldIdxNewReplyId = 'aaaaaaaa-1111-2222-3333-444444444444';
  const cdxNewIdxOldReplyId = 'bbbbbbbb-1111-2222-3333-444444444444';
  const twoDaysAgoIso = new Date(Date.now() - 48 * 3600 * 1000).toISOString();
  const oneHourAgoIso = new Date(Date.now() - 3600 * 1000).toISOString();
  const oneMinAgoIso = new Date(Date.now() - 60 * 1000).toISOString();

  appendJsonl(path.join(fakeCodex, 'session_index.jsonl'), {
    id: cdxOldIdxNewReplyId,
    thread_name: 'Resumed Older Codex Thread',
    updated_at: twoDaysAgoIso,
  });
  appendJsonl(path.join(fakeCodex, 'session_index.jsonl'), {
    id: cdxNewIdxOldReplyId,
    thread_name: 'Newer Index Older Reply Thread',
    updated_at: oneHourAgoIso,
  });

  const rolloutA = path.join(fakeCodexSess, `rollout-2026-12-25-${cdxOldIdxNewReplyId}.jsonl`);
  appendJsonl(rolloutA, { timestamp: twoDaysAgoIso, type: 'session_meta', payload: { id: cdxOldIdxNewReplyId, cwd: 'C:\\Projects\\AlphaWorkspace' } });
  appendJsonl(rolloutA, { timestamp: oneMinAgoIso, type: 'event_msg', payload: { type: 'task_complete', last_agent_message: 'Latest resumed reply 1 minute ago' } });

  const rolloutB = path.join(fakeCodexSess, `rollout-2026-12-27-${cdxNewIdxOldReplyId}.jsonl`);
  appendJsonl(rolloutB, { timestamp: oneHourAgoIso, type: 'session_meta', payload: { id: cdxNewIdxOldReplyId, cwd: 'C:\\Projects\\BetaWorkspace' } });
  appendJsonl(rolloutB, { timestamp: oneHourAgoIso, type: 'event_msg', payload: { type: 'task_complete', last_agent_message: 'Older reply 1 hour ago' } });
  const oneHourAgoDate = new Date(Date.now() - 3600 * 1000);
  fs.utimesSync(rolloutB, oneHourAgoDate, oneHourAgoDate);

  // 准备合成会话：360 KB 工具日志 + 30 天旧父目录 mtime
  const convId = '11112222-3333-4444-5555-666677778888';
  const logDir = path.join(fakeBrain, convId, '.system_generated', 'logs');
  const taskDir = path.join(fakeBrain, convId, '.system_generated', 'tasks');
  fs.mkdirSync(logDir, { recursive: true });
  fs.mkdirSync(taskDir, { recursive: true });
  const transcript = path.join(logDir, 'transcript.jsonl');
  const taskLog = path.join(taskDir, 'task-101.log');

  appendJsonl(transcript, {
    step_index: 0,
    source: 'USER_EXPLICIT',
    type: 'USER_INPUT',
    status: 'DONE',
    created_at: new Date(Date.now() - 120000).toISOString(),
    content: '<USER_REQUEST>\nSynthetic initial question\n</USER_REQUEST>',
  });
  appendJsonl(transcript, {
    step_index: 1,
    source: 'MODEL',
    type: 'PLANNER_RESPONSE',
    status: 'DONE',
    created_at: new Date(Date.now() - 110000).toISOString(),
    content: 'Synthetic initial reply.',
  });
  const oldTime = new Date(Date.now() - 30 * 24 * 3600 * 1000);
  fs.utimesSync(path.join(fakeBrain, convId), oldTime, oldTime);

  // 1. 启动云中继 EXE + PC EXE（开启 --smoke-allow-reply 以覆盖流式附件上传链路）
  const pRelay = spawnManaged(RELAY_EXE, [
    '--smoke-port', String(relayPort),
    '--smoke-data-dir', relayDir,
    '--smoke-seconds', '60',
  ]);
  const relayHealth = await waitFor(async () => {
    const r = await fetch(`http://127.0.0.1:${relayPort}/api/health`);
    return r.ok ? r.json() : false;
  });
  assert.equal(relayHealth.version, '2.6.0', `Expected Relay EXE v2.6.0, got ${relayHealth.version}`);

  const pPc = spawnManaged(PC_EXE, [
    '--smoke-port', String(pcPort),
    '--smoke-udp', String(pcUdp),
    '--smoke-pin', pin,
    '--smoke-data-dir', pcDir,
    '--smoke-ag-dir', fakeBrain,
    '--smoke-cloud-url', `http://127.0.0.1:${relayPort}`,
    '--smoke-cloud-token', cloudToken,
    '--smoke-allow-reply',
    '--smoke-seconds', '60',
  ]);
  const pcHealth = await waitFor(async () => {
    const r = await fetch(`http://127.0.0.1:${pcPort}/api/health`);
    return r.ok ? r.json() : false;
  });
  assert.equal(pcHealth.version, '2.8.0', `Expected PC EXE v2.8.0, got ${pcHealth.version}`);

  // 校验 Codex 列表严格按最新回复时间排序（旧索引但 1 分钟前刚回复的会话必须排第 1）
  const sessList = await (
    await fetch(`http://127.0.0.1:${pcPort}/api/sessions?source=codex&limit=20`, {
      headers: { 'X-Monitor-Pin': pin },
    })
  ).json();
  assert.equal(sessList.ok, true);
  assert.equal(sessList.codex.length, 2);
  assert.equal(sessList.codex[0].id, cdxOldIdxNewReplyId, `Expected resumed Codex thread first, got ${sessList.codex[0].id}`);
  assert.equal(sessList.codex[0].project, 'AlphaWorkspace');
  assert.ok(Date.parse(sessList.codex[0].updatedAt) > Date.parse(sessList.codex[1].updatedAt), 'Expected strict descending latest-reply timestamp order');

  await waitFor(async () => {
    const st = await (
      await fetch(`http://127.0.0.1:${relayPort}/api/state`, { headers: { 'X-Relay-Token': cloudToken } })
    ).json();
    return st?.serverInfo?.pcOnline === true && st?.sources?.antigravity?.connected === true ? st : false;
  }, 15000);

  // 验证多用户冲突校验（另一台 pcId 使用相同云配对码必须拦截）
  const conflictCheck = await (
    await fetch(`http://127.0.0.1:${relayPort}/relay/check-token`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'X-Relay-Token': cloudToken },
      body: JSON.stringify({ token: cloudToken, pcId: 'another-machine-id', hostName: 'OTHER-PC' }),
    })
  ).json();
  assert.equal(conflictCheck.conflict, true, 'Expected conflict=true for another pcId');
  console.log('[PASS 1/7] PC EXE v2.8.0 + 云中继 EXE v2.6.0 建连、Codex 最新回复排序与识别码防重拦截通过');

  // 2. 注入异步后台任务 + 360 KB 工具日志，验证状态保持 running 且不提前误推完成
  fs.writeFileSync(taskLog, 'Building project...\n', 'utf8');
  const taskLogUri = 'file:///' + taskLog.replace(/\\/g, '/');
  appendJsonl(transcript, {
    step_index: 2,
    source: 'USER_EXPLICIT',
    type: 'USER_INPUT',
    status: 'DONE',
    created_at: new Date().toISOString(),
    content: '<USER_REQUEST>\nRun full build and report result\n</USER_REQUEST>',
  });
  const bigOut = 'Synthetic_Tool_Output_OK_'.repeat(1200);
  for (let i = 0; i < 12; i++) {
    appendJsonl(transcript, {
      step_index: 3 + i * 2,
      source: 'MODEL',
      type: 'PLANNER_RESPONSE',
      status: 'DONE',
      created_at: new Date().toISOString(),
      tool_calls: [{ name: 'run_command', args: { CommandLine: 'build' } }],
      content: '',
    });
    appendJsonl(transcript, {
      step_index: 4 + i * 2,
      source: 'MODEL',
      type: 'GENERIC',
      status: 'DONE',
      created_at: new Date().toISOString(),
      content: bigOut,
    });
  }
  appendJsonl(transcript, {
    step_index: 30,
    source: 'MODEL',
    type: 'GENERIC',
    status: 'RUNNING',
    created_at: new Date().toISOString(),
    content: `Created At: ${new Date().toISOString()}\nTool is running as a background task with task id: ${convId}/task-101\nTask logs are available at: ${taskLogUri}`,
  });
  appendJsonl(transcript, {
    step_index: 31,
    source: 'MODEL',
    type: 'PLANNER_RESPONSE',
    status: 'DONE',
    created_at: new Date().toISOString(),
    content: 'Build is running in background, waiting for completion.',
  });

  await waitFor(async () => {
    const st = await (
      await fetch(`http://127.0.0.1:${pcPort}/api/state`, { headers: { 'X-Monitor-Pin': pin } })
    ).json();
    return (st.activeSessions || []).some((x) => x.id === convId) ? st : false;
  }, 8000);
  await new Promise((r) => setTimeout(r, 1500));

  const stMid = await (
    await fetch(`http://127.0.0.1:${pcPort}/api/state`, { headers: { 'X-Monitor-Pin': pin } })
  ).json();
  assert.ok(stMid.activeSessions.some((x) => x.id === convId));
  assert.equal((stMid.recentEvents || []).filter((e) => e.sessionId === convId).length, 0);
  console.log('[PASS 2/7] 360 KB 工具日志 + 旧父目录 + 后台任务运行期间稳态保持「执行中」且 0 误报');

  // 3. 后台任务结束 + 最终回复，验证触发 1 条完成推送且云中继按需 RPC 拉取聊天记录正常
  appendJsonl(transcript, {
    step_index: 32,
    source: 'SYSTEM',
    type: 'SYSTEM_MESSAGE',
    status: 'DONE',
    created_at: new Date().toISOString(),
    content: `<SYSTEM_MESSAGE>\n[Message] timestamp=${new Date().toISOString()} sender=${convId}/task-101 priority=MESSAGE_PRIORITY_HIGH content=Task id "${convId}/task-101" finished with result:\nOK\n</SYSTEM_MESSAGE>`,
  });
  appendJsonl(transcript, {
    step_index: 33,
    source: 'MODEL',
    type: 'PLANNER_RESPONSE',
    status: 'DONE',
    created_at: new Date().toISOString(),
    content: 'Build completed cleanly with zero errors.',
  });

  await waitFor(async () => {
    const st = await (
      await fetch(`http://127.0.0.1:${pcPort}/api/state`, { headers: { 'X-Monitor-Pin': pin } })
    ).json();
    return !(st.activeSessions || []).some((x) => x.id === convId) &&
      (st.recentEvents || []).filter((e) => e.sessionId === convId).length === 1;
  }, 8000);

  const cloudChat = await (
    await fetch(`http://127.0.0.1:${relayPort}/api/session/messages?source=antigravity&id=${convId}`, {
      headers: { 'X-Relay-Token': cloudToken },
    })
  ).json();
  assert.equal(cloudChat.ok, true);
  assert.ok(cloudChat.messages.some((m) => m.role === 'assistant' && m.text.includes('Build completed cleanly')));
  console.log('[PASS 3/7] 最终回复精准触发 1 次完成事件，云中继 RPC 聊天记录转发正常');

  // 4. 验证 LAN 无上限流式上传（6 MB 突破旧 1 MB 缓冲上限 + SHA-256 校验）与聊天历史附件解析
  const lanPayload = crypto.randomBytes(6 * 1024 * 1024);
  const lanSha256 = crypto.createHash('sha256').update(lanPayload).digest('hex');
  const lanUpResp = await fetch(
    `http://127.0.0.1:${pcPort}/api/upload?name=${encodeURIComponent('大型需求文档.pdf')}&mime=${encodeURIComponent('application/pdf')}`,
    {
      method: 'POST',
      headers: { 'X-Monitor-Pin': pin, 'Content-Type': 'application/pdf' },
      body: lanPayload,
    }
  );
  assert.equal(lanUpResp.status, 200, `LAN /api/upload HTTP ${lanUpResp.status}`);
  const lanUpJson = await lanUpResp.json();
  assert.equal(lanUpJson.ok, true);
  assert.equal(lanUpJson.attachment.size, lanPayload.length);
  assert.equal(lanUpJson.attachment.isImage, false);
  assert.ok(lanUpJson.attachment.id.startsWith('att_'));

  // 核验磁盘落盘文件字节级 SHA-256 完全一致
  const uploadsRoot = path.join(pcDir, 'uploads');
  const savedFiles = [];
  const walkFiles = (d) => {
    for (const ent of fs.readdirSync(d, { withFileTypes: true })) {
      const p = path.join(d, ent.name);
      if (ent.isDirectory()) walkFiles(p);
      else savedFiles.push(p);
    }
  };
  walkFiles(uploadsRoot);
  const matchedFile = savedFiles.find((p) => p.endsWith('大型需求文档.pdf'));
  assert.ok(matchedFile, 'Uploaded PDF file not found in pcDir/uploads');
  const diskSha256 = crypto.createHash('sha256').update(fs.readFileSync(matchedFile)).digest('hex');
  assert.equal(diskSha256, lanSha256, 'LAN streamed upload SHA-256 mismatch');

  // 同时上传一张合成 PNG 并在会话历史里校验 [来自手机上传的附件] 缩略图与文件芯片解析
  const tinyPng = Buffer.from(
    'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a8b8AAAAASUVORK5CYII=',
    'base64'
  );
  const imgUpJson = await (
    await fetch(
      `http://127.0.0.1:${pcPort}/api/upload?name=${encodeURIComponent('screenshot.png')}&mime=image%2Fpng`,
      {
        method: 'POST',
        headers: { 'X-Monitor-Pin': pin, 'Content-Type': 'image/png' },
        body: tinyPng,
      }
    )
  ).json();
  assert.equal(imgUpJson.ok, true);
  assert.equal(imgUpJson.attachment.isImage, true);
  savedFiles.length = 0;
  walkFiles(uploadsRoot);
  const savedImgPath = savedFiles.find((p) => p.endsWith('screenshot.png'));
  assert.ok(savedImgPath, 'Uploaded PNG not found on disk');

  appendJsonl(transcript, {
    step_index: 34,
    source: 'USER_EXPLICIT',
    type: 'USER_INPUT',
    status: 'DONE',
    created_at: new Date().toISOString(),
    content: `<USER_REQUEST>\n请帮我看下这两个附件\n\n[来自手机上传的附件]\n- [图片] screenshot.png (68 B): ${savedImgPath}\n- [文件] 大型需求文档.pdf (6 MB): ${matchedFile}\n（以上文件已保存到本机路径，请直接使用 read_file 等工具读取查看其内容）\n</USER_REQUEST>`,
  });
  const parsedChat = await (
    await fetch(`http://127.0.0.1:${pcPort}/api/session/messages?source=antigravity&id=${convId}`, {
      headers: { 'X-Monitor-Pin': pin },
    })
  ).json();
  const attMsg = parsedChat.messages.find((m) => m.role === 'user' && m.text === '请帮我看下这两个附件');
  assert.ok(attMsg, 'Expected cleaned mobile attachment user message');
  assert.equal(attMsg.images.length, 1, 'Expected uploaded image registered as thumbnail');
  assert.equal(attMsg.files.length, 1, 'Expected uploaded file parsed into file chip');
  assert.equal(attMsg.files[0].name, '大型需求文档.pdf');
  const mediaResp = await fetch(`http://127.0.0.1:${pcPort}/api/media?id=${encodeURIComponent(attMsg.images[0].id)}`, {
    headers: { 'X-Monitor-Pin': pin },
  });
  assert.equal(mediaResp.status, 200, 'Expected /api/media to serve uploaded screenshot');
  console.log('[PASS 4/7] 局域网 6 MB 流式无上限上传（SHA-256 校验通过）+ 聊天历史图片/文件芯片解析正常');

  // 5. 验证云中继 EXE 6 MB 流式暂存上传（突破旧 4 MB 上限）+ 阅后即焚拉取
  const cloudPayload = crypto.randomBytes(6 * 1024 * 1024);
  const cloudSha256 = crypto.createHash('sha256').update(cloudPayload).digest('hex');
  const cloudUpResp = await fetch(
    `http://127.0.0.1:${relayPort}/api/upload?name=${encodeURIComponent('cloud-archive.bin')}&mime=application%2Foctet-stream`,
    {
      method: 'POST',
      headers: { 'X-Relay-Token': cloudToken, 'Content-Type': 'application/octet-stream' },
      body: cloudPayload,
    }
  );
  assert.equal(cloudUpResp.status, 200, `Cloud Relay EXE /api/upload HTTP ${cloudUpResp.status}`);
  const cloudUpJson = await cloudUpResp.json();
  assert.equal(cloudUpJson.ok, true);
  assert.equal(cloudUpJson.attachment.size, cloudPayload.length);
  const stagedExePath = path.join(relayDir, 'tmp_uploads', `${cloudUpJson.attachment.uploadId}.bin`);
  assert.ok(fs.existsSync(stagedExePath), 'Expected staged file in Cloud Relay EXE tmp_uploads');

  const cloudDlResp = await fetch(
    `http://127.0.0.1:${relayPort}/relay/upload?id=${encodeURIComponent(cloudUpJson.attachment.uploadId)}`,
    { headers: { 'X-Relay-Token': cloudToken } }
  );
  assert.equal(cloudDlResp.status, 200, `Cloud Relay EXE /relay/upload HTTP ${cloudDlResp.status}`);
  const cloudDlBuf = Buffer.from(await cloudDlResp.arrayBuffer());
  assert.equal(crypto.createHash('sha256').update(cloudDlBuf).digest('hex'), cloudSha256, 'Cloud Relay EXE streamed SHA-256 mismatch');
  await waitFor(() => !fs.existsSync(stagedExePath), 3000, 100);

  // 进一步验证全链路：手机上传 2 MB 到云中继 EXE -> POST /api/reply 携带 attachments -> PC EXE 自动流式拉取落盘并焚毁云端暂存
  const e2eCloudBuf = crypto.randomBytes(2 * 1024 * 1024);
  const e2eCloudSha = crypto.createHash('sha256').update(e2eCloudBuf).digest('hex');
  const e2eUpJson = await (
    await fetch(
      `http://127.0.0.1:${relayPort}/api/upload?name=${encodeURIComponent('pc-pulled-from-cloud.zip')}&mime=application%2Fzip`,
      {
        method: 'POST',
        headers: { 'X-Relay-Token': cloudToken, 'Content-Type': 'application/zip' },
        body: e2eCloudBuf,
      }
    )
  ).json();
  assert.equal(e2eUpJson.ok, true);
  const e2eStagedPath = path.join(relayDir, 'tmp_uploads', `${e2eUpJson.attachment.uploadId}.bin`);
  assert.ok(fs.existsSync(e2eStagedPath), 'Expected 2 MB staged file before /api/reply');

  // 触发 /api/reply（隔离测试模式无 Sidecar，预计在附件落盘后返回 503，但附件必须已完整拉到 PC 磁盘且云端已焚毁）
  const replyResp = await fetch(`http://127.0.0.1:${relayPort}/api/reply`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', 'X-Relay-Token': cloudToken },
    body: JSON.stringify({
      source: 'antigravity',
      sessionId: convId,
      sessionName: 'Synthetic Cloud Attachment Test',
      message: '',
      attachments: [e2eUpJson.attachment],
    }),
  });
  assert.ok(replyResp.status === 200 || replyResp.status === 503 || replyResp.status === 502, `Unexpected /api/reply status ${replyResp.status}`);
  await waitFor(() => !fs.existsSync(e2eStagedPath), 4000, 100);
  savedFiles.length = 0;
  walkFiles(uploadsRoot);
  const pulledByPc = savedFiles.find((p) => p.endsWith('pc-pulled-from-cloud.zip'));
  assert.ok(pulledByPc, 'Expected PC EXE to stream-download attachment from Cloud Relay EXE to uploads/');
  const pulledSha = crypto.createHash('sha256').update(fs.readFileSync(pulledByPc)).digest('hex');
  assert.equal(pulledSha, e2eCloudSha, 'PC EXE cloud-downloaded attachment SHA-256 mismatch');

  // 额外验证 /api/session/control（LAN + 云中继 EXE 双向 control_command -> /relay/control-ack 链路）
  const badCtl = await fetch(`http://127.0.0.1:${pcPort}/api/session/control`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', 'X-Monitor-Pin': pin },
    body: JSON.stringify({ source: 'antigravity', sessionId: convId, action: 'unknown' }),
  });
  assert.equal(badCtl.status, 400, 'Expected HTTP 400 for unsupported control action');

  const cloudCtlResp = await fetch(`http://127.0.0.1:${relayPort}/api/session/control`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', 'X-Relay-Token': cloudToken },
    body: JSON.stringify({ source: 'antigravity', sessionId: convId, sessionName: 'Stop Test', action: 'stop' }),
  });
  const cloudCtlJson = await cloudCtlResp.json();
  // 隔离测试模式无 Sidecar，PC EXE 正常回传 control-ack (503) 而非 404/504 超时即证明整条控制链路打通
  assert.ok(cloudCtlResp.status === 200 || cloudCtlResp.status === 503 || cloudCtlResp.status === 502, `Unexpected control status ${cloudCtlResp.status}`);
  assert.ok(typeof cloudCtlJson.controlId === 'string' && cloudCtlJson.controlId.length > 0, 'Expected controlId from Cloud Relay EXE');
  console.log('[PASS 5/7] 云中继 EXE 6 MB 无上限流式暂存 + PC 自动拉取焚毁 + 停止控制双向链路通过');

  // 6. 电脑端关闭后，云中继 EXE 在 < 3s 内向手机 SSE 广播 pcOnline=false
  const sse = openSseClient(`http://127.0.0.1:${relayPort}/api/events`, { 'X-Relay-Token': cloudToken });
  await sse.waitForEvent((e) => e.event === 'snapshot', 4000);
  const killAt = Date.now();
  pPc.kill();
  const offEvt = await sse.waitForEvent((e) => e.event === 'active_update' && e.data?.pcOnline === false, 3500);
  assert.ok(offEvt.at - killAt < 3000);
  await sse.close();
  pRelay.kill();
  console.log(`[PASS 6/7] 电脑关闭后云中继 EXE 在 ${offEvt.at - killAt} ms 内同步离线态`);

  // 7. 验证 Linux / Node.js 版 relay.mjs 无上限 6 MB 流式暂存上传 + 阅后即焚 + 秒级下线广播
  const mjsPort = 19984;
  // Node 中继使用独立的临时状态文件，不接触开发机的频道数据。
  const mjsDir = path.join(tmpRoot, 'relay-mjs');
  fs.mkdirSync(mjsDir, { recursive: true });
  const pMjs = spawnManaged(process.execPath, [RELAY_MJS], {
    env: { ...process.env, RELAY_PORT: String(mjsPort), RELAY_DATA_FILE: path.join(mjsDir, 'relay-channels.json'), RELAY_TOKEN: '', RELAY_HOST: '127.0.0.1' },
  });
  const mjsHealth = await waitFor(async () => {
    const r = await fetch(`http://127.0.0.1:${mjsPort}/api/health`);
    return r.ok ? r.json() : false;
  });
  assert.equal(mjsHealth.version, '2.6.0', `Expected relay.mjs v2.6.0, got ${mjsHealth.version}`);

  const mjsToken = 'ossMjsOfflineTest';
  const ac = new AbortController();
  const pcStream = fetch(`http://127.0.0.1:${mjsPort}/relay/pc-stream`, {
    headers: { 'X-Relay-Token': mjsToken },
    signal: ac.signal,
  }).catch(() => {});
  await waitFor(async () => {
    const st = await (
      await fetch(`http://127.0.0.1:${mjsPort}/api/state`, { headers: { 'X-Relay-Token': mjsToken } })
    ).json();
    return st?.serverInfo?.pcOnline === true;
  }, 5000);

  // 开启 remoteReply 并验证 6 MB 流式暂存 + 取后即焚
  await fetch(`http://127.0.0.1:${mjsPort}/relay/push-state`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', 'X-Relay-Token': mjsToken },
    body: JSON.stringify({ pcId: 'mjs-test-pc', hostName: 'MJS-TEST', remoteReply: { enabled: true, antigravityReady: true, codexReady: true } }),
  });
  const mjsPayload = crypto.randomBytes(6 * 1024 * 1024);
  const mjsSha256 = crypto.createHash('sha256').update(mjsPayload).digest('hex');
  const mjsUpJson = await (
    await fetch(
      `http://127.0.0.1:${mjsPort}/api/upload?name=${encodeURIComponent('node-stream.bin')}&mime=application%2Foctet-stream`,
      {
        method: 'POST',
        headers: { 'X-Relay-Token': mjsToken, 'Content-Type': 'application/octet-stream' },
        body: mjsPayload,
      }
    )
  ).json();
  assert.equal(mjsUpJson.ok, true);
  assert.equal(mjsUpJson.attachment.size, mjsPayload.length);
  const stagedMjsPath = path.join(mjsDir, 'tmp_uploads', `${mjsUpJson.attachment.uploadId}.bin`);
  assert.ok(fs.existsSync(stagedMjsPath), 'Expected staged file in relay.mjs tmp_uploads');

  const mjsDlBuf = Buffer.from(await (
    await fetch(`http://127.0.0.1:${mjsPort}/relay/upload?id=${encodeURIComponent(mjsUpJson.attachment.uploadId)}`, {
      headers: { 'X-Relay-Token': mjsToken },
    })
  ).arrayBuffer());
  assert.equal(crypto.createHash('sha256').update(mjsDlBuf).digest('hex'), mjsSha256, 'relay.mjs streamed SHA-256 mismatch');
  await waitFor(() => !fs.existsSync(stagedMjsPath), 3000, 100);

  const sseMjs = openSseClient(`http://127.0.0.1:${mjsPort}/api/events`, { 'X-Relay-Token': mjsToken });
  await sseMjs.waitForEvent((e) => e.event === 'snapshot', 4000);
  const tDrop = Date.now();
  ac.abort();
  await pcStream;
  const mjsOff = await sseMjs.waitForEvent((e) => e.event === 'active_update' && e.data?.pcOnline === false, 2500);
  await sseMjs.close();
  pMjs.kill();
  console.log(`[PASS 7/7] Linux/Node 版 relay.mjs 6 MB 流式暂存/阅后即焚 + 断流秒级下线同步通过 (${mjsOff.at - tDrop} ms)`);

  console.log('\n🎉 ALL 7 OPEN-SOURCE SYNTHETIC E2E CHECKS PASSED!');
}

try {
  await run();
} finally {
  for (const p of procs) {
    try { p.kill(); } catch {}
  }
  try { fs.rmSync(tmpRoot, { recursive: true, force: true }); } catch {}
}
