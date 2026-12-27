/**
 * AI 会话哨兵（AI Session Monitor）开源版全链路合成回归测试
 *
 * 特点：100% 使用临时目录与合成数据，不依赖任何本机私有会话或个人配置，
 * 可在任意 Windows 开发机与 GitHub Actions 环境直接运行。
 *
 * 覆盖场景：
 *   1. PC EXE (v2.6.0) + 云中继 EXE (v2.4.0) 建连与多用户识别码防冲突校验 (HTTP 409)
 *   2. 360 KB 超长工具日志自适应逆序扫描 + NTFS 旧父目录 mtime 活跃会话捕获
 *   3. 异步后台任务生命周期防误判「已完成」（过渡语不误推，唤醒间隙不闪烁，最终答复精准推送 1 次）
 *   4. 云中继 RPC 通道转发聊天记录，以及电脑关闭秒级离线广播 (< 3s)
 *   5. Linux / Node.js 版 cloud-relay/relay.mjs 秒级下线广播
 */
import assert from 'node:assert/strict';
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
  fs.mkdirSync(relayDir, { recursive: true });
  fs.mkdirSync(pcDir, { recursive: true });
  fs.mkdirSync(fakeBrain, { recursive: true });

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

  // 1. 启动云中继 EXE + PC EXE
  const pRelay = spawnManaged(RELAY_EXE, [
    '--smoke-port', String(relayPort),
    '--smoke-data-dir', relayDir,
    '--smoke-seconds', '45',
  ]);
  await waitFor(async () => (await fetch(`http://127.0.0.1:${relayPort}/api/health`)).ok);

  const pPc = spawnManaged(PC_EXE, [
    '--smoke-port', String(pcPort),
    '--smoke-udp', String(pcUdp),
    '--smoke-pin', pin,
    '--smoke-data-dir', pcDir,
    '--smoke-ag-dir', fakeBrain,
    '--smoke-cloud-url', `http://127.0.0.1:${relayPort}`,
    '--smoke-cloud-token', cloudToken,
    '--smoke-seconds', '45',
  ]);
  const pcHealth = await waitFor(async () => {
    const r = await fetch(`http://127.0.0.1:${pcPort}/api/health`);
    return r.ok ? r.json() : false;
  });
  assert.equal(pcHealth.version, '2.6.0', `Expected PC EXE v2.6.0, got ${pcHealth.version}`);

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
  console.log('[PASS 1/5] PC EXE v2.6.0 + 云中继 EXE 建连与多用户识别码冲突拦截通过');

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
  console.log('[PASS 2/5] 360 KB 工具日志 + 旧父目录 + 后台任务运行期间稳态保持「执行中」且 0 误报');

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
  console.log('[PASS 3/5] 最终回复精准触发 1 次完成事件，云中继 RPC 聊天记录转发正常');

  // 4. 电脑端关闭后，云中继 EXE 在 < 3s 内向手机 SSE 广播 pcOnline=false
  const sse = openSseClient(`http://127.0.0.1:${relayPort}/api/events`, { 'X-Relay-Token': cloudToken });
  await sse.waitForEvent((e) => e.event === 'snapshot', 4000);
  const killAt = Date.now();
  pPc.kill();
  const offEvt = await sse.waitForEvent((e) => e.event === 'active_update' && e.data?.pcOnline === false, 3500);
  assert.ok(offEvt.at - killAt < 3000);
  await sse.close();
  pRelay.kill();
  console.log(`[PASS 4/5] 电脑关闭后云中继 EXE 在 ${offEvt.at - killAt} ms 内同步离线态`);

  // 5. 验证 Linux / Node.js 版 relay.mjs 秒级下线广播
  const mjsPort = 19984;
  // Node 中继使用独立的临时状态文件，不接触开发机的频道数据。
  const mjsDir = path.join(tmpRoot, 'relay-mjs');
  fs.mkdirSync(mjsDir, { recursive: true });
  const pMjs = spawnManaged(process.execPath, [RELAY_MJS], {
    env: { ...process.env, RELAY_PORT: String(mjsPort), RELAY_DATA_FILE: path.join(mjsDir, 'relay-channels.json'), RELAY_TOKEN: '', RELAY_HOST: '127.0.0.1' },
  });
  await waitFor(async () => (await fetch(`http://127.0.0.1:${mjsPort}/api/health`)).ok);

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

  const sseMjs = openSseClient(`http://127.0.0.1:${mjsPort}/api/events`, { 'X-Relay-Token': mjsToken });
  await sseMjs.waitForEvent((e) => e.event === 'snapshot', 4000);
  const tDrop = Date.now();
  ac.abort();
  await pcStream;
  const mjsOff = await sseMjs.waitForEvent((e) => e.event === 'active_update' && e.data?.pcOnline === false, 2500);
  await sseMjs.close();
  pMjs.kill();
  console.log(`[PASS 5/5] Linux/Node 版 relay.mjs 断流秒级下线同步通过 (${mjsOff.at - tDrop} ms)`);

  console.log('\n🎉 ALL 5 OPEN-SOURCE SYNTHETIC E2E CHECKS PASSED!');
}

try {
  await run();
} finally {
  for (const p of procs) {
    try { p.kill(); } catch {}
  }
  try { fs.rmSync(tmpRoot, { recursive: true, force: true }); } catch {}
}
