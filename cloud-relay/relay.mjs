#!/usr/bin/env node
/**
 * AI 会话哨兵 — 多用户超省流云服务器中继（Linux/Node.js 单文件零依赖版 v2.4.0）
 *
 * 与 Windows 桌面版「AI会话哨兵-云中继.exe」协议 100% 互通：
 *   - 按识别码（token）严格隔离多用户频道（各自独立的在线态、事件缓存与手机 SSE 连接池）
 *   - 支持 /relay/check-token 与 /relay/release-token 自动识别码防重复冲突校验（按 pcId 识别本机重启不误报）
 *   - 45 秒极简 4 字节心跳（:p\n\n）+ 每月流量保护上限（默认 4500 MB，适配 5GB/月 服务器）
 *
 * 环境变量（全部可选）：
 *   RELAY_PORT=18767           监听端口（默认 18767）
 *   RELAY_HOST=0.0.0.0         绑定地址
 *   RELAY_CAP_MB=4500          每月流量上限 MB（0=不限，默认 4500）
 *   RELAY_MIN_LEN=6            识别码最短位数（默认 6）
 *   RELAY_TOKEN=...            可选：若设置固定单用户密钥则仅允许该密钥（兼容旧版部署）
 */

import crypto from 'node:crypto';
import fs from 'node:fs';
import http from 'node:http';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const __filename = fileURLToPath(import.meta.url);
const __dirname = path.dirname(__filename);

const VERSION = '2.6.0';
const PORT = Number(process.env.RELAY_PORT || 18767);
const HOST = process.env.RELAY_HOST || '0.0.0.0';
const CAP_MB = Number(process.env.RELAY_CAP_MB ?? 4500);
const MIN_LEN = Number(process.env.RELAY_MIN_LEN || 6);
const FIXED_TOKEN = String(process.env.RELAY_TOKEN || '').trim();
const DATA_FILE = process.env.RELAY_DATA_FILE || path.join(__dirname, 'relay-channels.json');
const TMP_UPLOADS_DIR = path.join(path.dirname(DATA_FILE), 'tmp_uploads');

const MAX_EVENTS = 120;
const HEARTBEAT_MS = 45000;
const PC_OFFLINE_MS = 240000;
const EXPIRE_MS = 30 * 24 * 3600 * 1000;
const STAGED_UPLOAD_TTL_MS = 15 * 60 * 1000;

const startedAt = Date.now();
let trafficMonth = new Date().toISOString().slice(0, 7);
let monthlyBytesIn = 0;
let monthlyBytesOut = 0;

/** @type {Map<string, any>} */
const channels = new Map();
/** @type {Map<string, any>} */
const stagedUploads = new Map();

function tryUnlink(p) {
  try { if (p && fs.existsSync(p)) fs.unlinkSync(p); } catch {}
}

function resetTmpUploadsDir() {
  try {
    fs.mkdirSync(TMP_UPLOADS_DIR, { recursive: true });
    for (const f of fs.readdirSync(TMP_UPLOADS_DIR)) {
      tryUnlink(path.join(TMP_UPLOADS_DIR, f));
    }
  } catch {}
}

function isRasterImage(fileName, mime) {
  const m = String(mime || '').trim().toLowerCase();
  if (m.startsWith('image/') && !m.includes('svg')) return true;
  const ext = path.extname(String(fileName || '').trim()).toLowerCase();
  return ext === '.png' || ext === '.jpg' || ext === '.jpeg' || ext === '.webp' || ext === '.gif' || ext === '.bmp';
}

resetTmpUploadsDir();

function nowIso() {
  return new Date().toISOString();
}

function maskToken(t) {
  if (!t) return '';
  if (t.length <= 4) return '*'.repeat(t.length);
  if (t.length <= 8) return t.slice(0, 2) + '*'.repeat(t.length - 4) + t.slice(-2);
  return `${t.slice(0, 3)}***${t.slice(-3)}`;
}

function ensureMonth() {
  const cur = new Date().toISOString().slice(0, 7);
  if (cur !== trafficMonth) {
    trafficMonth = cur;
    monthlyBytesIn = 0;
    monthlyBytesOut = 0;
  }
}

function isCapExceeded() {
  ensureMonth();
  if (CAP_MB <= 0) return false;
  return monthlyBytesIn + monthlyBytesOut >= CAP_MB * 1024 * 1024;
}

function createChannel(token) {
  return {
    token,
    ownerPcId: '',
    pcHostName: '',
    pcLastSeenAt: 0,
    remoteReplyEnabled: false,
    remoteReplyAgReady: false,
    remoteReplyCodexReady: false,
    hasEverUsedPcStream: false,
    explicitlyOffline: false,
    sources: null,
    activeSessions: [],
    recentEvents: [],
    latestSeq: 0,
    eventsRelayed: 0,
    bytesIn: 0,
    bytesOut: 0,
    sseClients: new Set(),
    pcStreams: new Set(),
    pendingReplies: new Map(),
    pendingControls: new Map(),
    pendingRpcs: new Map(),
  };
}

function isPcOnline(ch) {
  if (ch.explicitlyOffline) return false;
  if (ch.pcStreams.size > 0) return true;
  if (ch.hasEverUsedPcStream) return false;
  return ch.pcLastSeenAt > 0 && Date.now() - ch.pcLastSeenAt < PC_OFFLINE_MS;
}

function isExpired(ch) {
  return ch.pcLastSeenAt > 0 && ch.sseClients.size === 0 && ch.pcStreams.size === 0 && Date.now() - ch.pcLastSeenAt > EXPIRE_MS;
}

function loadState() {
  if (!fs.existsSync(DATA_FILE)) return;
  try {
    const saved = JSON.parse(fs.readFileSync(DATA_FILE, 'utf8'));
    if (saved.trafficMonth === trafficMonth) {
      monthlyBytesIn = Number(saved.monthlyBytesIn || 0);
      monthlyBytesOut = Number(saved.monthlyBytesOut || 0);
    }
    for (const item of saved.channels || []) {
      if (!item?.token) continue;
      const ch = createChannel(item.token);
      ch.ownerPcId = item.ownerPcId || '';
      ch.pcHostName = item.pcHostName || '';
      ch.pcLastSeenAt = Number(item.pcLastSeenAt || 0);
      ch.latestSeq = Number(item.latestSeq || 0);
      ch.eventsRelayed = Number(item.eventsRelayed || 0);
      ch.bytesIn = Number(item.bytesIn || 0);
      ch.bytesOut = Number(item.bytesOut || 0);
      ch.recentEvents = Array.isArray(item.recentEvents) ? item.recentEvents.slice(0, MAX_EVENTS) : [];
      if (!isExpired(ch)) channels.set(ch.token, ch);
    }
  } catch {
    // 忽略损坏缓存
  }
}

function saveState() {
  try {
    ensureMonth();
    const list = [];
    for (const ch of channels.values()) {
      if (isExpired(ch)) continue;
      list.push({
        token: ch.token,
        ownerPcId: ch.ownerPcId,
        pcHostName: ch.pcHostName,
        pcLastSeenAt: ch.pcLastSeenAt,
        latestSeq: ch.latestSeq,
        eventsRelayed: ch.eventsRelayed,
        bytesIn: ch.bytesIn,
        bytesOut: ch.bytesOut,
        recentEvents: ch.recentEvents.slice(0, MAX_EVENTS),
      });
    }
    const tmp = `${DATA_FILE}.tmp`;
    fs.writeFileSync(tmp, JSON.stringify({ trafficMonth, monthlyBytesIn, monthlyBytesOut, channels: list }), 'utf8');
    fs.renameSync(tmp, DATA_FILE);
  } catch {
    // 忽略落盘异常
  }
}

loadState();

function extractToken(req, urlObj) {
  return (
    String(req.headers['x-relay-token'] || '').trim() ||
    String(req.headers['x-monitor-pin'] || '').trim() ||
    String(urlObj.searchParams.get('token') || '').trim() ||
    String(urlObj.searchParams.get('pin') || '').trim()
  );
}

function validateToken(token) {
  if (!token) return '请填写专属识别码';
  if (FIXED_TOKEN && token !== FIXED_TOKEN) return '云中继密钥错误';
  if (token.length < MIN_LEN) return `识别码长度至少需要 ${MIN_LEN} 位`;
  if (token.length > 64) return '识别码长度不能超过 64 位';
  return '';
}

function readJsonBody(req) {
  return new Promise((resolve, reject) => {
    const chunks = [];
    let total = 0;
    req.on('data', (c) => {
      total += c.length;
      if (total > 4 * 1024 * 1024) {
        reject(new Error('Payload too large'));
        req.destroy();
        return;
      }
      chunks.push(c);
    });
    req.on('end', () => {
      if (!chunks.length) return resolve({ body: {}, bytes: 0 });
      try {
        resolve({ body: JSON.parse(Buffer.concat(chunks).toString('utf8')), bytes: total });
      } catch (err) {
        reject(err);
      }
    });
    req.on('error', reject);
  });
}

function sendJson(res, code, obj, ch = null) {
  const text = JSON.stringify(obj);
  const len = Buffer.byteLength(text);
  monthlyBytesOut += len;
  if (ch) ch.bytesOut += len;
  res.writeHead(code, {
    'Content-Type': 'application/json; charset=utf-8',
    'Access-Control-Allow-Origin': '*',
    'Access-Control-Allow-Headers': 'Content-Type, X-Relay-Token, X-Monitor-Pin, X-File-Name, X-File-Mime',
    'Access-Control-Allow-Methods': 'GET, POST, OPTIONS',
    'Cache-Control': 'no-store',
  });
  res.end(text);
}

function writeSseFrame(res, ch, eventName, dataObj, id) {
  try {
    let frame = '';
    if (id !== undefined && id !== null) frame += `id:${id}\n`;
    if (eventName) frame += `event:${eventName}\n`;
    frame += `data:${JSON.stringify(dataObj)}\n\n`;
    const len = Buffer.byteLength(frame);
    monthlyBytesOut += len;
    ch.bytesOut += len;
    res.write(frame);
  } catch {
    ch.sseClients.delete(res);
  }
}

function broadcastChannel(ch, eventName, dataObj, id) {
  for (const res of Array.from(ch.sseClients)) {
    if (res.writableEnded || res.destroyed) {
      ch.sseClients.delete(res);
      continue;
    }
    writeSseFrame(res, ch, eventName, dataObj, id);
  }
}

function checkOrBindOwner(ch, pcId, hostName) {
  if (isExpired(ch)) {
    ch.ownerPcId = '';
    ch.pcHostName = '';
  }
  if (pcId) {
    if (ch.ownerPcId && ch.ownerPcId !== pcId) {
      return { ok: false, ownerHost: ch.pcHostName };
    }
    if (!ch.ownerPcId) ch.ownerPcId = pcId;
  }
  if (hostName) ch.pcHostName = hostName;
  ch.explicitlyOffline = false;
  ch.pcLastSeenAt = Date.now();
  return { ok: true };
}

function buildClientState(ch, missedEvents = null) {
  const online = isPcOnline(ch);
  const offlineSources = {
    antigravity: { source: 'antigravity', label: '反重力', connected: false, activeCount: 0, lastError: '您的电脑离线或未开启云同步' },
    codex: { source: 'codex', label: 'Codex', connected: false, activeCount: 0, lastError: '您的电脑离线或未开启云同步' },
  };
  const payload = {
    ok: true,
    serverInfo: {
      appName: 'AI 会话哨兵（云中继）',
      version: VERSION,
      mode: 'cloud',
      hostName: ch.pcHostName ? `${ch.pcHostName} (云中继)` : '云中继服务',
      pcOnline: online,
      pcLastSeenAt: ch.pcLastSeenAt ? new Date(ch.pcLastSeenAt).toISOString() : null,
      connectedClients: ch.sseClients.size,
      uptimeSec: Math.floor((Date.now() - startedAt) / 1000),
      remoteReply: {
        enabled: online && ch.remoteReplyEnabled,
        antigravityReady: online && ch.remoteReplyAgReady,
        codexReady: online && ch.remoteReplyCodexReady,
        channelReady: ch.pcStreams.size > 0,
        attachmentsSupported: true,
        controlSupported: true,
      },
      traffic: {
        bytesIn: ch.bytesIn,
        bytesOut: ch.bytesOut,
        totalKB: Math.round((ch.bytesIn + ch.bytesOut) / 1024),
        eventsRelayed: ch.eventsRelayed,
      },
    },
    sources: online && ch.sources ? ch.sources : offlineSources,
    activeSessions: online ? ch.activeSessions : [],
    recentEvents: ch.recentEvents.slice(0, 60),
    latestSeq: ch.latestSeq,
    serverTime: nowIso(),
  };
  if (missedEvents !== null) payload.missedEvents = missedEvents;
  return payload;
}

const server = http.createServer(async (req, res) => {
  if (req.method === 'OPTIONS') {
    res.writeHead(204, {
      'Access-Control-Allow-Origin': '*',
      'Access-Control-Allow-Headers': 'Content-Type, X-Relay-Token, X-Monitor-Pin, X-File-Name, X-File-Mime',
      'Access-Control-Allow-Methods': 'GET, POST, OPTIONS',
    });
    res.end();
    return;
  }

  const urlObj = new URL(req.url || '/', `http://${req.headers.host || 'localhost'}`);
  const pathname = urlObj.pathname;

  if (req.method === 'GET' && pathname === '/api/health') {
    let onlinePcs = 0;
    let connectedPhones = 0;
    for (const ch of channels.values()) {
      if (isPcOnline(ch)) onlinePcs++;
      connectedPhones += ch.sseClients.size;
    }
    sendJson(res, 200, {
      ok: true,
      mode: 'cloud',
      multiUser: !FIXED_TOKEN,
      version: VERSION,
      onlinePcs,
      totalChannels: channels.size,
      connectedPhones,
      uptimeSec: Math.floor((Date.now() - startedAt) / 1000),
    });
    return;
  }

  if (req.method === 'POST' && pathname === '/relay/check-token') {
    try {
      const { body } = await readJsonBody(req);
      const token = String(body.token || extractToken(req, urlObj)).trim();
      const pcId = String(body.pcId || '').trim();
      const err = validateToken(token);
      if (err) {
        sendJson(res, 200, { ok: false, available: false, conflict: false, message: err });
        return;
      }
      const existing = channels.get(token);
      if (existing && !isExpired(existing) && existing.ownerPcId && existing.ownerPcId !== pcId) {
        sendJson(res, 200, {
          ok: false,
          available: false,
          conflict: true,
          ownerHost: existing.pcHostName,
          message: `识别码已被另一台电脑（${existing.pcHostName || '其他设备'}）占用，请更换一个不同的识别码`,
        });
        return;
      }
      sendJson(res, 200, {
        ok: true,
        available: true,
        conflict: false,
        ownedBySelf: Boolean(existing?.ownerPcId && existing.ownerPcId === pcId),
        message: existing?.ownerPcId === pcId ? '识别码已绑定当前电脑，可正常使用' : '识别码未被占用，可以使用',
      });
    } catch (e) {
      sendJson(res, 400, { ok: false, error: e.message });
    }
    return;
  }

  if (req.method === 'POST' && pathname === '/relay/release-token') {
    try {
      const { body } = await readJsonBody(req);
      const token = String(body.token || extractToken(req, urlObj)).trim();
      const pcId = String(body.pcId || '').trim();
      const ch = channels.get(token);
      if (ch && (!ch.ownerPcId || ch.ownerPcId === pcId)) {
        for (const cli of Array.from(ch.sseClients)) try { cli.end(); } catch {}
        channels.delete(token);
        saveState();
        sendJson(res, 200, { ok: true, released: true });
        return;
      }
      sendJson(res, 200, { ok: true, released: false });
    } catch (e) {
      sendJson(res, 400, { ok: false, error: e.message });
    }
    return;
  }

  const token = extractToken(req, urlObj);
  const tokenErr = validateToken(token);
  if (tokenErr) {
    sendJson(res, 401, { ok: false, error: tokenErr });
    return;
  }

  if (isCapExceeded()) {
    sendJson(res, 429, { ok: false, error: `本月流量已达保护上限 (${CAP_MB} MB)` });
    return;
  }

  if (req.method === 'POST' && pathname === '/relay/push-state') {
    try {
      const { body, bytes } = await readJsonBody(req);
      const ch = channels.get(token) || createChannel(token);
      channels.set(token, ch);

      const bind = checkOrBindOwner(ch, String(body.pcId || '').trim(), String(body.hostName || '').trim());
      if (!bind.ok) {
        sendJson(res, 409, {
          ok: false,
          conflict: true,
          ownerHost: bind.ownerHost,
          error: `识别码已被另一台电脑（${bind.ownerHost || '其他设备'}）占用，请更换识别码`,
        });
        return;
      }

      monthlyBytesIn += bytes;
      ch.bytesIn += bytes;
      if (body.sources) ch.sources = body.sources;
      if (Array.isArray(body.activeSessions)) ch.activeSessions = body.activeSessions;
      if (typeof body.latestSeq === 'number' && body.latestSeq > ch.latestSeq) ch.latestSeq = body.latestSeq;
      if (body.remoteReply && typeof body.remoteReply === 'object') {
        ch.remoteReplyEnabled = Boolean(body.remoteReply.enabled);
        ch.remoteReplyAgReady = Boolean(body.remoteReply.antigravityReady);
        ch.remoteReplyCodexReady = Boolean(body.remoteReply.codexReady);
      }

      if (ch.sseClients.size > 0 && !body.heartbeatOnly) {
        broadcastChannel(ch, 'active_update', {
          activeSessions: ch.activeSessions,
          sources: ch.sources,
          pcOnline: true,
          remoteReply: {
            enabled: ch.remoteReplyEnabled,
            antigravityReady: ch.remoteReplyAgReady,
            codexReady: ch.remoteReplyCodexReady,
            channelReady: ch.pcStreams.size > 0,
          },
          serverTime: nowIso(),
        });
      }
      sendJson(res, 200, { ok: true, remoteClients: ch.sseClients.size, trafficKB: Math.round((ch.bytesIn + ch.bytesOut) / 1024) }, ch);
    } catch (e) {
      sendJson(res, 400, { ok: false, error: e.message });
    }
    return;
  }

  if (req.method === 'POST' && pathname === '/relay/push-event') {
    try {
      const { body, bytes } = await readJsonBody(req);
      const ch = channels.get(token) || createChannel(token);
      channels.set(token, ch);

      const bind = checkOrBindOwner(ch, String(body.pcId || '').trim(), String(body.hostName || '').trim());
      if (!bind.ok) {
        sendJson(res, 409, {
          ok: false,
          conflict: true,
          ownerHost: bind.ownerHost,
          error: `识别码已被另一台电脑（${bind.ownerHost || '其他设备'}）占用，请更换识别码`,
        });
        return;
      }

      monthlyBytesIn += bytes;
      ch.bytesIn += bytes;
      if (body.sources) ch.sources = body.sources;
      if (Array.isArray(body.activeSessions)) ch.activeSessions = body.activeSessions;

      const evt = body.event;
      if (!evt || typeof evt !== 'object') {
        sendJson(res, 400, { ok: false, error: 'Missing event payload' }, ch);
        return;
      }

      const dup = ch.recentEvents.some((x) => (evt.id && x.id === evt.id) || (evt.seq && x.seq === evt.seq));
      if (!dup) {
        ch.recentEvents.unshift(evt);
        if (ch.recentEvents.length > MAX_EVENTS) ch.recentEvents.length = MAX_EVENTS;
        if (typeof evt.seq === 'number' && evt.seq > ch.latestSeq) ch.latestSeq = evt.seq;
        ch.eventsRelayed += 1;
        saveState();
        broadcastChannel(ch, 'task_event', evt, evt.seq);
      }
      sendJson(res, 200, { ok: true, remoteClients: ch.sseClients.size, duplicated: dup }, ch);
    } catch (e) {
      sendJson(res, 400, { ok: false, error: e.message });
    }
    return;
  }

  if (req.method === 'GET' && pathname === '/relay/pc-stream') {
    const ch = channels.get(token) || createChannel(token);
    channels.set(token, ch);
    const pcId = String(urlObj.searchParams.get('pcId') || '').trim();
    const hostName = String(urlObj.searchParams.get('hostName') || '').trim();
    const bind = checkOrBindOwner(ch, pcId, hostName);
    if (!bind.ok) {
      sendJson(res, 409, {
        ok: false,
        conflict: true,
        ownerHost: bind.ownerHost,
        error: `识别码已被另一台电脑（${bind.ownerHost || '其他设备'}）占用，请更换识别码`,
      });
      return;
    }

    for (const old of Array.from(ch.pcStreams)) {
      try { old.end(); } catch {}
      ch.pcStreams.delete(old);
    }

    req.socket.setNoDelay(true);
    req.socket.setKeepAlive(true, 30000);
    res.writeHead(200, {
      'Content-Type': 'text/event-stream; charset=utf-8',
      'Cache-Control': 'no-cache, no-transform',
      Connection: 'keep-alive',
      'Access-Control-Allow-Origin': '*',
      'X-Accel-Buffering': 'no',
    });
    ch.hasEverUsedPcStream = true;
    ch.explicitlyOffline = false;
    ch.pcStreams.add(res);
    writeSseFrame(res, ch, 'ready', { ok: true, serverTime: nowIso() });
    if (ch.sseClients.size > 0) {
      broadcastChannel(ch, 'active_update', {
        activeSessions: ch.activeSessions,
        sources: ch.sources,
        pcOnline: true,
        remoteReply: {
          enabled: ch.remoteReplyEnabled,
          antigravityReady: ch.remoteReplyAgReady,
          codexReady: ch.remoteReplyCodexReady,
          channelReady: ch.pcStreams.size > 0,
        },
        serverTime: nowIso(),
      });
    }
    req.on('close', () => {
      ch.pcStreams.delete(res);
      if (ch.sseClients.size > 0) {
        const online = isPcOnline(ch);
        const offlineSrc = {
          antigravity: { source: 'antigravity', label: '反重力', connected: false, activeCount: 0, lastError: '您的电脑离线或未开启云同步' },
          codex: { source: 'codex', label: 'Codex', connected: false, activeCount: 0, lastError: '您的电脑离线或未开启云同步' },
        };
        broadcastChannel(ch, 'active_update', {
          activeSessions: online ? ch.activeSessions : [],
          sources: online && ch.sources ? ch.sources : offlineSrc,
          pcOnline: online,
          remoteReply: {
            enabled: online && ch.remoteReplyEnabled,
            antigravityReady: online && ch.remoteReplyAgReady,
            codexReady: online && ch.remoteReplyCodexReady,
            channelReady: ch.pcStreams.size > 0,
          },
          serverTime: nowIso(),
        });
      }
    });
    return;
  }

  if (req.method === 'POST' && pathname === '/relay/pc-offline') {
    const ch = channels.get(token);
    if (ch) {
      ch.explicitlyOffline = true;
      for (const old of Array.from(ch.pcStreams)) {
        try { old.end(); } catch {}
        ch.pcStreams.delete(old);
      }
      if (ch.sseClients.size > 0) {
        const offlineSrc = {
          antigravity: { source: 'antigravity', label: '反重力', connected: false, activeCount: 0, lastError: '您的电脑离线或未开启云同步' },
          codex: { source: 'codex', label: 'Codex', connected: false, activeCount: 0, lastError: '您的电脑离线或未开启云同步' },
        };
        broadcastChannel(ch, 'active_update', {
          activeSessions: [],
          sources: offlineSrc,
          pcOnline: false,
          remoteReply: { enabled: false, antigravityReady: false, codexReady: false, channelReady: false },
          serverTime: nowIso(),
        });
      }
    }
    sendJson(res, 200, { ok: true }, ch || null);
    return;
  }

  if (req.method === 'POST' && pathname === '/relay/reply-ack') {
    const ch = channels.get(token);
    if (!ch) {
      sendJson(res, 404, { ok: false, error: 'Channel not found' });
      return;
    }
    try {
      const { body, bytes } = await readJsonBody(req);
      const bind = checkOrBindOwner(ch, String(body.pcId || '').trim(), '');
      if (!bind.ok) {
        sendJson(res, 409, { ok: false, conflict: true, error: '识别码冲突' });
        return;
      }
      monthlyBytesIn += bytes;
      ch.bytesIn += bytes;
      const replyId = String(body.replyId || '').trim();
      const pending = ch.pendingReplies.get(replyId);
      if (pending) {
        clearTimeout(pending.timer);
        ch.pendingReplies.delete(replyId);
        pending.resolve({
          ok: Boolean(body.ok),
          statusCode: Number(body.statusCode || (body.ok ? 200 : 502)),
          mode: String(body.mode || ''),
          message: String(body.message || ''),
          error: String(body.error || ''),
        });
      }
      sendJson(res, 200, { ok: true, resolved: Boolean(pending) }, ch);
    } catch (e) {
      sendJson(res, 400, { ok: false, error: e.message }, ch);
    }
    return;
  }

  if (req.method === 'POST' && pathname === '/relay/control-ack') {
    const ch = channels.get(token);
    if (!ch) {
      sendJson(res, 404, { ok: false, error: 'Channel not found' });
      return;
    }
    try {
      const { body, bytes } = await readJsonBody(req);
      const bind = checkOrBindOwner(ch, String(body.pcId || '').trim(), '');
      if (!bind.ok) {
        sendJson(res, 409, { ok: false, conflict: true, error: '识别码冲突' });
        return;
      }
      monthlyBytesIn += bytes;
      ch.bytesIn += bytes;
      const controlId = String(body.controlId || '').trim();
      const pending = ch.pendingControls.get(controlId);
      if (pending) {
        clearTimeout(pending.timer);
        ch.pendingControls.delete(controlId);
        pending.resolve({
          ok: Boolean(body.ok),
          statusCode: Number(body.statusCode || (body.ok ? 200 : 502)),
          action: String(body.action || ''),
          mode: String(body.mode || ''),
          status: String(body.status || ''),
          message: String(body.message || ''),
          error: String(body.error || ''),
        });
      }
      sendJson(res, 200, { ok: true, resolved: Boolean(pending) }, ch);
    } catch (e) {
      sendJson(res, 400, { ok: false, error: e.message }, ch);
    }
    return;
  }

  if (req.method === 'POST' && pathname === '/relay/rpc-response') {
    const ch = channels.get(token);
    if (!ch) {
      sendJson(res, 404, { ok: false, error: 'Channel not found' });
      return;
    }
    try {
      const { body, bytes } = await readJsonBody(req);
      const bind = checkOrBindOwner(ch, String(body.pcId || '').trim(), '');
      if (!bind.ok) {
        sendJson(res, 409, { ok: false, conflict: true, error: '识别码冲突' });
        return;
      }
      monthlyBytesIn += bytes;
      ch.bytesIn += bytes;
      const reqId = String(body.reqId || '').trim();
      const pending = ch.pendingRpcs.get(reqId);
      if (pending) {
        clearTimeout(pending.timer);
        ch.pendingRpcs.delete(reqId);
        pending.resolve({
          statusCode: Number(body.statusCode || 200),
          contentType: String(body.contentType || 'application/json; charset=utf-8'),
          isBase64: Boolean(body.isBase64),
          body: String(body.body || ''),
        });
      }
      sendJson(res, 200, { ok: true, resolved: Boolean(pending) }, ch);
    } catch (e) {
      sendJson(res, 400, { ok: false, error: e.message }, ch);
    }
    return;
  }

  if (req.method === 'GET' && (pathname === '/api/sessions' || pathname === '/api/session/messages' || pathname === '/api/media')) {
    const ch = channels.get(token);
    if (!ch) {
      sendJson(res, 503, { ok: false, error: '未匹配到在线电脑，请核对云配对码' });
      return;
    }
    const pcRes = ch.pcStreams.values().next().value;
    if (!pcRes || pcRes.writableEnded || pcRes.destroyed) {
      sendJson(res, 503, { ok: false, error: '您的电脑当前离线或未开启云推送' }, ch);
      return;
    }
    const action = pathname === '/api/sessions' ? 'sessions' : (pathname === '/api/media' ? 'media' : 'session_messages');
    const cleanQuery = {};
    for (const [k, v] of urlObj.searchParams.entries()) {
      if (k.toLowerCase() === 'token' || k.toLowerCase() === 'pin') continue;
      cleanQuery[k] = v;
    }
    const reqId = crypto.randomBytes(6).toString('hex');
    const rpcPromise = new Promise((resolve) => {
      const timer = setTimeout(() => {
        ch.pendingRpcs.delete(reqId);
        resolve({ statusCode: 504, contentType: 'application/json; charset=utf-8', isBase64: false, body: JSON.stringify({ ok: false, error: '等待电脑端返回数据超时（18秒）' }) });
      }, 18000);
      ch.pendingRpcs.set(reqId, { resolve, timer });
    });
    writeSseFrame(pcRes, ch, 'rpc_request', { reqId, action, query: cleanQuery });
    const rpcRes = await rpcPromise;
    if (rpcRes.isBase64) {
      const bin = Buffer.from(rpcRes.body || '', 'base64');
      monthlyBytesOut += bin.length;
      ch.bytesOut += bin.length;
      res.writeHead(rpcRes.statusCode || 200, {
        'Content-Type': rpcRes.contentType || 'image/jpeg',
        'Content-Length': bin.length,
        'Access-Control-Allow-Origin': '*',
        'Cache-Control': 'private, max-age=3600',
      });
      res.end(bin);
    } else {
      const buf = Buffer.from(rpcRes.body || '{}', 'utf8');
      monthlyBytesOut += buf.length;
      ch.bytesOut += buf.length;
      res.writeHead(rpcRes.statusCode || 200, {
        'Content-Type': rpcRes.contentType || 'application/json; charset=utf-8',
        'Content-Length': buf.length,
        'Access-Control-Allow-Origin': '*',
        'Cache-Control': 'no-store',
      });
      res.end(buf);
    }
    return;
  }

  if (req.method === 'GET' && pathname === '/relay/upload') {
    const ch = channels.get(token);
    if (!ch) {
      sendJson(res, 404, { ok: false, error: 'Channel not found' });
      return;
    }
    const pcId = String(urlObj.searchParams.get('pcId') || '').trim();
    if (pcId) {
      const bind = checkOrBindOwner(ch, pcId, '');
      if (!bind.ok) {
        sendJson(res, 409, { ok: false, conflict: true, ownerHost: bind.ownerHost, error: '识别码冲突' });
        return;
      }
    }
    const upId = String(urlObj.searchParams.get('id') || '').trim();
    const rec = upId ? stagedUploads.get(upId) : null;
    if (!rec || rec.token !== token) {
      sendJson(res, 404, { ok: false, error: '暂存附件不存在或已过期' }, ch);
      return;
    }
    stagedUploads.delete(upId);
    if (!fs.existsSync(rec.tempPath)) {
      sendJson(res, 404, { ok: false, error: '暂存附件文件已不存在' }, ch);
      return;
    }
    const stat = fs.statSync(rec.tempPath);
    res.writeHead(200, {
      'Content-Type': rec.mime || 'application/octet-stream',
      'Content-Length': stat.size,
      'Access-Control-Allow-Origin': '*',
      'Cache-Control': 'no-store',
    });
    const rs = fs.createReadStream(rec.tempPath, { highWaterMark: 65536 });
    let cleaned = false;
    const cleanup = () => {
      if (cleaned) return;
      cleaned = true;
      tryUnlink(rec.tempPath);
    };
    rs.on('data', (chunk) => {
      monthlyBytesOut += chunk.length;
      ch.bytesOut += chunk.length;
    });
    rs.on('error', () => {
      cleanup();
      if (!res.headersSent) sendJson(res, 500, { ok: false, error: '读取暂存附件失败' }, ch);
      else res.destroy();
    });
    res.on('finish', cleanup);
    res.on('close', cleanup);
    rs.pipe(res);
    return;
  }

  if (req.method === 'POST' && pathname === '/api/upload') {
    const ch = channels.get(token);
    if (!ch) {
      sendJson(res, 503, { ok: false, error: '未匹配到在线电脑，请核对云配对码是否一致' });
      return;
    }
    const pcRes = ch.pcStreams.values().next().value;
    if (!pcRes || pcRes.writableEnded || pcRes.destroyed) {
      sendJson(res, 503, { ok: false, error: '您的电脑当前离线或未开启云推送，无法上传附件' }, ch);
      return;
    }
    if (!ch.remoteReplyEnabled) {
      sendJson(res, 403, { ok: false, error: '电脑端未开启「允许手机远程回复」开关，请先在电脑端勾选开启' }, ch);
      return;
    }

    let rawName = String(urlObj.searchParams.get('name') || '').trim();
    if (!rawName && req.headers['x-file-name']) {
      try { rawName = decodeURIComponent(String(req.headers['x-file-name'])).trim(); }
      catch { rawName = String(req.headers['x-file-name']).trim(); }
    }
    if (!rawName) rawName = 'attachment.bin';

    const rawMime = String(
      urlObj.searchParams.get('mime') ||
      req.headers['x-file-mime'] ||
      String(req.headers['content-type'] || 'application/octet-stream').split(';')[0]
    ).trim() || 'application/octet-stream';

    fs.mkdirSync(TMP_UPLOADS_DIR, { recursive: true });
    const uploadId = `up_${crypto.randomBytes(10).toString('hex')}`;
    const partPath = path.join(TMP_UPLOADS_DIR, `${uploadId}.part`);
    const finalPath = path.join(TMP_UPLOADS_DIR, `${uploadId}.bin`);

    req.setTimeout(60000, () => {
      req.destroy(new Error('上传连接超时'));
    });

    const expectedLenHeader = req.headers['content-length'];
    const expectedLen = expectedLenHeader !== undefined ? Number(expectedLenHeader) : null;
    let totalBytes = 0;

    try {
      await new Promise((resolve, reject) => {
        const ws = fs.createWriteStream(partPath, { highWaterMark: 65536 });
        let settled = false;
        const fail = (err) => {
          if (settled) return;
          settled = true;
          ws.destroy();
          reject(err);
        };
        req.on('data', (chunk) => { totalBytes += chunk.length; });
        req.on('aborted', () => fail(new Error('上传连接意外中断')));
        req.on('error', fail);
        ws.on('error', fail);
        ws.on('finish', () => {
          if (settled) return;
          settled = true;
          if (expectedLen !== null && Number.isFinite(expectedLen) && expectedLen > 0 && totalBytes !== expectedLen) {
            reject(new Error('上传连接意外中断，文件未传输完整'));
            return;
          }
          resolve();
        });
        req.pipe(ws);
      });

      if (totalBytes <= 0) {
        tryUnlink(partPath);
        sendJson(res, 400, { ok: false, error: '上传文件为空（0 字节）' }, ch);
        return;
      }

      fs.renameSync(partPath, finalPath);
      monthlyBytesIn += totalBytes;
      ch.bytesIn += totalBytes;

      const isImage = isRasterImage(rawName, rawMime);
      stagedUploads.set(uploadId, {
        uploadId,
        token,
        tempPath: finalPath,
        name: rawName,
        mime: rawMime,
        size: totalBytes,
        isImage,
        createdAt: Date.now(),
      });

      sendJson(res, 200, {
        ok: true,
        attachment: { uploadId, name: rawName, mime: rawMime, size: totalBytes, isImage },
      }, ch);
    } catch (e) {
      tryUnlink(partPath);
      sendJson(res, 400, { ok: false, error: `接收附件流失败：${e.message}` }, ch);
    }
    return;
  }

  if (req.method === 'POST' && pathname === '/api/reply') {
    const ch = channels.get(token);
    if (!ch) {
      sendJson(res, 503, { ok: false, error: '未匹配到在线电脑，请核对云配对码是否一致' });
      return;
    }
    try {
      const { body, bytes } = await readJsonBody(req);
      monthlyBytesIn += bytes;
      ch.bytesIn += bytes;
      const source = String(body.source || '').trim();
      const sessionId = String(body.sessionId || '').trim();
      const sessionName = String(body.sessionName || '').trim();
      const message = String(body.message || '').trim();
      const steer = Boolean(body.steer);
      const attachments = Array.isArray(body.attachments)
        ? body.attachments
            .filter((a) => a && typeof a === 'object' && typeof a.uploadId === 'string' && a.uploadId.trim())
            .map((a) => ({
              uploadId: String(a.uploadId).trim(),
              name: String(a.name || 'attachment.bin').trim(),
              mime: String(a.mime || 'application/octet-stream').trim(),
              size: Number(a.size || 0),
              isImage: Boolean(a.isImage),
            }))
        : [];

      if (source !== 'antigravity' && source !== 'codex') {
        sendJson(res, 400, { ok: false, error: '不支持的会话来源类型' }, ch);
        return;
      }
      if (!sessionId) {
        sendJson(res, 400, { ok: false, error: '缺少目标会话 ID' }, ch);
        return;
      }
      if (!message && attachments.length === 0) {
        sendJson(res, 400, { ok: false, error: '回复内容不能为空' }, ch);
        return;
      }
      if (attachments.length > 20) {
        sendJson(res, 400, { ok: false, error: '单条回复最多附带 20 个附件' }, ch);
        return;
      }

      const pcRes = ch.pcStreams.values().next().value;
      if (!pcRes || pcRes.writableEnded || pcRes.destroyed) {
        sendJson(res, 503, { ok: false, error: '您的电脑当前离线或未开启云推送，无法投递回复' }, ch);
        return;
      }
      if (!ch.remoteReplyEnabled) {
        sendJson(res, 403, { ok: false, error: '电脑端未开启「允许手机远程回复」开关，请先在电脑端勾选开启' }, ch);
        return;
      }

      for (const att of attachments) {
        const rec = stagedUploads.get(att.uploadId);
        if (!rec || rec.token !== token || !fs.existsSync(rec.tempPath)) {
          sendJson(res, 400, { ok: false, error: '暂存附件已过期或不存在，请重新选择上传' }, ch);
          return;
        }
      }

      const timeoutMs = attachments.length > 0 ? 180000 : 22000;
      const replyId = crypto.randomBytes(6).toString('hex');
      const ackPromise = new Promise((resolve) => {
        const timer = setTimeout(() => {
          ch.pendingReplies.delete(replyId);
          resolve({ ok: false, statusCode: 504, error: `等待电脑端执行回复超时（${Math.round(timeoutMs / 1000)}秒）` });
        }, timeoutMs);
        ch.pendingReplies.set(replyId, { resolve, timer });
      });

      writeSseFrame(pcRes, ch, 'reply_command', {
        replyId,
        source,
        sessionId,
        sessionName,
        message,
        steer,
        attachments,
        timestamp: nowIso(),
      });

      const ack = await ackPromise;
      const code = ack.ok ? 200 : (ack.statusCode >= 400 ? ack.statusCode : 502);
      sendJson(res, code, { ok: ack.ok, replyId, source, sessionId, mode: ack.mode || '', message: ack.message || '', error: ack.error || '' }, ch);
    } catch (e) {
      sendJson(res, 400, { ok: false, error: e.message }, ch);
    }
    return;
  }

  if (req.method === 'POST' && pathname === '/api/session/control') {
    const ch = channels.get(token);
    if (!ch) {
      sendJson(res, 503, { ok: false, error: '未匹配到在线电脑，请核对云配对码是否一致' });
      return;
    }
    try {
      const { body, bytes } = await readJsonBody(req);
      monthlyBytesIn += bytes;
      ch.bytesIn += bytes;
      const source = String(body.source || '').trim();
      const sessionId = String(body.sessionId || '').trim();
      const sessionName = String(body.sessionName || '').trim();
      const action = String(body.action || '').trim().toLowerCase();

      if (source !== 'antigravity' && source !== 'codex') {
        sendJson(res, 400, { ok: false, error: '不支持的会话来源类型' }, ch);
        return;
      }
      if (!sessionId) {
        sendJson(res, 400, { ok: false, error: '缺少目标会话 ID' }, ch);
        return;
      }
      if (action !== 'stop') {
        sendJson(res, 400, { ok: false, error: `不支持的控制动作：${action}` }, ch);
        return;
      }

      const pcRes = ch.pcStreams.values().next().value;
      if (!pcRes || pcRes.writableEnded || pcRes.destroyed) {
        sendJson(res, 503, { ok: false, error: '您的电脑当前离线或未开启云推送，无法执行控制操作' }, ch);
        return;
      }
      if (!ch.remoteReplyEnabled) {
        sendJson(res, 403, { ok: false, error: '电脑端未开启「允许手机远程回复」开关，请先在电脑端勾选开启' }, ch);
        return;
      }

      const controlId = crypto.randomBytes(6).toString('hex');
      const ackPromise = new Promise((resolve) => {
        const timer = setTimeout(() => {
          ch.pendingControls.delete(controlId);
          resolve({ ok: false, statusCode: 504, error: '等待电脑端执行停止控制超时（22秒）' });
        }, 22000);
        ch.pendingControls.set(controlId, { resolve, timer });
      });

      writeSseFrame(pcRes, ch, 'control_command', {
        controlId,
        source,
        sessionId,
        sessionName,
        action,
        timestamp: nowIso(),
      });

      const ack = await ackPromise;
      const code = ack.ok ? 200 : (ack.statusCode >= 400 ? ack.statusCode : 502);
      sendJson(res, code, {
        ok: ack.ok,
        controlId,
        source,
        sessionId,
        action: ack.action || action,
        mode: ack.mode || '',
        status: ack.status || '',
        message: ack.message || '',
        error: ack.error || '',
      }, ch);
    } catch (e) {
      sendJson(res, 400, { ok: false, error: e.message }, ch);
    }
    return;
  }

  if (req.method === 'GET' && pathname === '/api/state') {
    const ch = channels.get(token) || createChannel(token);
    sendJson(res, 200, buildClientState(ch), ch);
    return;
  }

  if (req.method === 'POST' && pathname === '/api/test-push') {
    const ch = channels.get(token) || createChannel(token);
    channels.set(token, ch);
    const { body } = await readJsonBody(req).catch(() => ({ body: {} }));
    const seq = Math.max(ch.latestSeq + 1, 1);
    ch.latestSeq = seq;
    const source = body.source === 'codex' ? 'codex' : 'antigravity';
    const sourceLabel = source === 'codex' ? 'Codex' : '反重力';
    const evt = {
      seq,
      id: `cloud_test_${Date.now()}`,
      source,
      sourceLabel,
      sessionId: `cloud-test-${Date.now()}`,
      sessionName: `${sourceLabel} 云中继联调测试`,
      status: 'completed',
      statusLabel: '已完成',
      conclusion: `### 云中继推送测试成功\n\n当前通过专属识别码频道（\`${maskToken(token)}\`）收到中继推送。`,
      preview: '云中继推送测试成功，专属频道畅通！',
      project: '云中继',
      durationMs: 1000,
      timestamp: nowIso(),
    };
    ch.recentEvents.unshift(evt);
    if (ch.recentEvents.length > MAX_EVENTS) ch.recentEvents.length = MAX_EVENTS;
    ch.eventsRelayed += 1;
    saveState();
    broadcastChannel(ch, 'task_event', evt, seq);
    sendJson(res, 200, { ok: true, event: evt, clientsNotified: ch.sseClients.size }, ch);
    return;
  }

  if (req.method === 'GET' && pathname === '/api/events') {
    const ch = channels.get(token) || createChannel(token);
    channels.set(token, ch);
    const sinceParam = urlObj.searchParams.get('since') || req.headers['last-event-id'] || '0';
    const sinceSeq = Math.max(0, Number.parseInt(String(sinceParam), 10) || 0);

    req.socket.setNoDelay(true);
    req.socket.setKeepAlive(true, 30000);
    res.writeHead(200, {
      'Content-Type': 'text/event-stream; charset=utf-8',
      'Cache-Control': 'no-cache, no-transform',
      Connection: 'keep-alive',
      'Access-Control-Allow-Origin': '*',
      'X-Accel-Buffering': 'no',
    });

    ch.sseClients.add(res);
    const missed = sinceSeq > 0 ? ch.recentEvents.filter((e) => e.seq > sinceSeq).sort((a, b) => a.seq - b.seq) : [];
    writeSseFrame(res, ch, 'snapshot', buildClientState(ch, missed), ch.latestSeq);
    req.on('close', () => ch.sseClients.delete(res));
    return;
  }

  sendJson(res, 404, { ok: false, error: 'Not Found' });
});

setInterval(() => {
  const now = Date.now();
  for (const [id, rec] of Array.from(stagedUploads.entries())) {
    if (now - rec.createdAt > STAGED_UPLOAD_TTL_MS) {
      stagedUploads.delete(id);
      tryUnlink(rec.tempPath);
    }
  }
  const ping = ':p\n\n';
  for (const ch of channels.values()) {
    for (const res of Array.from(ch.sseClients)) {
      if (res.writableEnded || res.destroyed) {
        ch.sseClients.delete(res);
        continue;
      }
      try {
        monthlyBytesOut += ping.length;
        ch.bytesOut += ping.length;
        res.write(ping);
      } catch {
        ch.sseClients.delete(res);
      }
    }
    for (const pcRes of Array.from(ch.pcStreams)) {
      if (pcRes.writableEnded || pcRes.destroyed) {
        ch.pcStreams.delete(pcRes);
        continue;
      }
      try {
        monthlyBytesOut += ping.length;
        ch.bytesOut += ping.length;
        pcRes.write(ping);
        ch.pcLastSeenAt = Date.now();
      } catch {
        ch.pcStreams.delete(pcRes);
      }
    }
  }
}, HEARTBEAT_MS).unref();

server.listen(PORT, HOST, () => {
  console.log(`[${nowIso()}] AI 会话哨兵多用户云中继 v${VERSION} 已启动: http://${HOST}:${PORT}`);
  console.log(`[${nowIso()}] 模式: ${FIXED_TOKEN ? '固定单密钥' : '多用户识别码隔离 + 防冲突'} | 月流量保护: ${CAP_MB > 0 ? CAP_MB + ' MB' : '不限'}`);
});
