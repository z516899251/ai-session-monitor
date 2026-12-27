package com.aisession.monitor;

import android.content.Context;
import android.content.SharedPreferences;

import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

import java.util.ArrayList;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Set;

/**
 * 本地持久化与运行态共享仓库（线程安全）
 * - 保存局域网配置、云中继配置、智能路由策略
 * - 持久化最近 100 条会话完成事件与已弹窗事件 ID（确保断线重连 / 局域网↔云中继切换时零重复弹窗）
 */
public final class SessionStore {

    private static final String PREFS_NAME = "ai_session_monitor_prefs";

    private static final String KEY_LAN_HOST = "lan_host";
    private static final String KEY_LAN_PORT = "lan_port";
    private static final String KEY_LAN_PIN = "lan_pin";

    private static final String KEY_CLOUD_ENABLED = "cloud_enabled";
    private static final String KEY_CLOUD_URL = "cloud_url";
    private static final String KEY_CLOUD_TOKEN = "cloud_token";

    private static final String KEY_ROUTE_MODE = "route_mode"; // lan | cloud
    private static final String KEY_SERVICE_ENABLED = "service_enabled";
    private static final String KEY_LAST_SEQ = "last_seq";
    private static final String KEY_EVENTS_JSON = "events_json";
    private static final String KEY_NOTIFIED_IDS = "notified_ids";

    private static final int MAX_EVENTS = 100;
    private static final int MAX_NOTIFIED_IDS = 300;

    private static SessionStore instance;

    private final SharedPreferences prefs;
    private final Object lock = new Object();

    private final List<JSONObject> events = new ArrayList<>();
    private final LinkedHashSet<String> notifiedIds = new LinkedHashSet<>();

    private JSONArray activeSessions = new JSONArray();
    private JSONObject sources = new JSONObject();
    private JSONObject serverInfo = new JSONObject();

    private String connectionState = "disconnected"; // disconnected | connecting | connected | error
    private String activeRoute = "none";             // none | lan | cloud
    private String statusMessage = "未启动监听";
    private String lastError = "";

    private SessionStore(Context context) {
        this.prefs = context.getApplicationContext().getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE);
        loadPersistedState();
    }

    public static synchronized SessionStore getInstance(Context context) {
        if (instance == null) {
            instance = new SessionStore(context);
        }
        return instance;
    }

    private void loadPersistedState() {
        synchronized (lock) {
            events.clear();
            String rawEvents = prefs.getString(KEY_EVENTS_JSON, "[]");
            try {
                JSONArray arr = new JSONArray(rawEvents);
                for (int i = 0; i < arr.length() && i < MAX_EVENTS; i++) {
                    JSONObject obj = arr.optJSONObject(i);
                    if (obj != null) events.add(obj);
                }
            } catch (JSONException ignored) {
            }

            notifiedIds.clear();
            String rawNotified = prefs.getString(KEY_NOTIFIED_IDS, "[]");
            try {
                JSONArray arr = new JSONArray(rawNotified);
                for (int i = 0; i < arr.length(); i++) {
                    String id = arr.optString(i, "");
                    if (!id.isEmpty()) notifiedIds.add(id);
                }
            } catch (JSONException ignored) {
            }
        }
    }

    private void persistEventsLocked() {
        JSONArray arr = new JSONArray();
        for (int i = 0; i < events.size() && i < MAX_EVENTS; i++) {
            arr.put(events.get(i));
        }
        prefs.edit().putString(KEY_EVENTS_JSON, arr.toString()).apply();
    }

    private void persistNotifiedLocked() {
        while (notifiedIds.size() > MAX_NOTIFIED_IDS) {
            String first = notifiedIds.iterator().next();
            notifiedIds.remove(first);
        }
        JSONArray arr = new JSONArray();
        for (String id : notifiedIds) {
            arr.put(id);
        }
        prefs.edit().putString(KEY_NOTIFIED_IDS, arr.toString()).apply();
    }

    public String getLanHost() {
        return prefs.getString(KEY_LAN_HOST, "").trim();
    }

    public int getLanPort() {
        return prefs.getInt(KEY_LAN_PORT, 18765);
    }

    public String getLanPin() {
        return prefs.getString(KEY_LAN_PIN, "").trim();
    }

    public boolean isCloudEnabled() {
        return "cloud".equals(getRouteMode());
    }

    public String getCloudUrl() {
        return normalizeCloudUrl(prefs.getString(KEY_CLOUD_URL, ""));
    }

    public static String normalizeCloudUrl(String raw) {
        if (raw == null) return "";
        String s = raw.trim();
        while (s.endsWith("/")) {
            s = s.substring(0, s.length() - 1);
        }
        if (s.isEmpty()) return "";
        String lower = s.toLowerCase();
        if (!lower.startsWith("http://") && !lower.startsWith("https://")) {
            s = "http://" + s;
        }
        return s;
    }

    public String getCloudToken() {
        return prefs.getString(KEY_CLOUD_TOKEN, "").trim();
    }

    /**
     * 二选一连接模式：lan（局域网直连） | cloud（云推送）
     * 自动兼容旧版 auto / lan_only / cloud_only 配置平滑迁移
     */
    public String getRouteMode() {
        String mode = prefs.getString(KEY_ROUTE_MODE, "");
        if ("lan".equals(mode) || "lan_only".equals(mode)) return "lan";
        if ("cloud".equals(mode) || "cloud_only".equals(mode)) return "cloud";
        // 旧版 auto 迁移：若之前勾选了云中继且填了密钥则默认切到 cloud，否则 lan
        if (prefs.getBoolean(KEY_CLOUD_ENABLED, false) && !getCloudToken().isEmpty()) {
            return "cloud";
        }
        return "lan";
    }

    public boolean isServiceEnabled() {
        return prefs.getBoolean(KEY_SERVICE_ENABLED, false);
    }

    public void setServiceEnabled(boolean enabled) {
        prefs.edit().putBoolean(KEY_SERVICE_ENABLED, enabled).apply();
    }

    public long getLastSeq() {
        return prefs.getLong(KEY_LAST_SEQ, 0L);
    }

    public void updateLastSeq(long seq) {
        if (seq <= 0) return;
        synchronized (lock) {
            long current = prefs.getLong(KEY_LAST_SEQ, 0L);
            if (seq > current) {
                prefs.edit().putLong(KEY_LAST_SEQ, seq).apply();
            }
        }
    }

    public boolean hasLanConfig() {
        return !getLanHost().isEmpty();
    }

    public boolean hasCloudConfig() {
        return "cloud".equals(getRouteMode()) && !getCloudUrl().isEmpty() && !getCloudToken().isEmpty();
    }

    public void saveConfig(JSONObject cfg) {
        SharedPreferences.Editor editor = prefs.edit();
        if (cfg.has("lanHost")) editor.putString(KEY_LAN_HOST, cfg.optString("lanHost", "").trim());
        if (cfg.has("lanPort")) {
            int p = cfg.optInt("lanPort", 18765);
            if (p <= 0 || p > 65535) p = 18765;
            editor.putInt(KEY_LAN_PORT, p);
        }
        if (cfg.has("lanPin")) editor.putString(KEY_LAN_PIN, cfg.optString("lanPin", "").trim());
        if (cfg.has("cloudUrl")) editor.putString(KEY_CLOUD_URL, normalizeCloudUrl(cfg.optString("cloudUrl", "")));
        if (cfg.has("cloudToken")) editor.putString(KEY_CLOUD_TOKEN, cfg.optString("cloudToken", "").trim());
        if (cfg.has("routeMode")) {
            String rawMode = cfg.optString("routeMode", "lan");
            String normalized = ("cloud".equals(rawMode) || "cloud_only".equals(rawMode)) ? "cloud" : "lan";
            editor.putString(KEY_ROUTE_MODE, normalized);
            editor.putBoolean(KEY_CLOUD_ENABLED, "cloud".equals(normalized));
        }
        editor.apply();
    }

    public void saveLanEndpoint(String host, int port) {
        if (host == null || host.trim().isEmpty()) return;
        int safePort = (port > 0 && port <= 65535) ? port : 18765;
        prefs.edit()
                .putString(KEY_LAN_HOST, host.trim())
                .putInt(KEY_LAN_PORT, safePort)
                .apply();
    }

    public void clearLiveRuntime() {
        synchronized (lock) {
            this.activeSessions = new JSONArray();
            this.sources = new JSONObject();
            this.serverInfo = new JSONObject();
        }
    }

    public boolean isCloudPcOnline() {
        synchronized (lock) {
            if (!"cloud".equals(activeRoute)) return true;
            if (serverInfo != null && serverInfo.has("pcOnline")) {
                return serverInfo.optBoolean("pcOnline", false);
            }
            return false;
        }
    }

    public void setConnectionStatus(String state, String route, String msg, String error) {
        synchronized (lock) {
            this.connectionState = state != null ? state : "disconnected";
            this.activeRoute = route != null ? route : "none";
            this.statusMessage = msg != null ? msg : "";
            this.lastError = error != null ? error : "";
            if ("disconnected".equals(this.connectionState)) {
                this.activeSessions = new JSONArray();
            }
        }
    }

    public String getActiveRoute() {
        synchronized (lock) {
            return activeRoute;
        }
    }

    public String getConnectionState() {
        synchronized (lock) {
            return connectionState;
        }
    }

    public int getActiveSessionCount() {
        synchronized (lock) {
            return activeSessions.length();
        }
    }

    public void updateLiveState(JSONArray active, JSONObject src, JSONObject srvInfo) {
        synchronized (lock) {
            if (active != null) this.activeSessions = active;
            if (src != null) this.sources = src;
            if (srvInfo != null) this.serverInfo = srvInfo;
        }
    }

    public void updateServerLivePatch(Boolean pcOnline, JSONObject remoteReply) {
        if (pcOnline == null && remoteReply == null) return;
        synchronized (lock) {
            try {
                if (this.serverInfo == null) {
                    this.serverInfo = new JSONObject();
                }
                if (pcOnline != null) {
                    this.serverInfo.put("pcOnline", pcOnline.booleanValue());
                }
                if (remoteReply != null) {
                    this.serverInfo.put("remoteReply", remoteReply);
                }
            } catch (JSONException ignored) {
            }
        }
    }

    /**
     * 合并来自服务端的历史事件列表（不重复插入）
     */
    public void mergeEvents(JSONArray incoming) {
        if (incoming == null || incoming.length() == 0) return;
        synchronized (lock) {
            boolean changed = false;
            Set<String> existingIds = new LinkedHashSet<>();
            for (JSONObject e : events) {
                String eid = e.optString("id", "");
                if (!eid.isEmpty()) existingIds.add(eid);
            }

            List<JSONObject> merged = new ArrayList<>();
            Set<String> seen = new LinkedHashSet<>();
            for (int i = 0; i < incoming.length(); i++) {
                JSONObject obj = incoming.optJSONObject(i);
                if (obj == null) continue;
                String id = obj.optString("id", "");
                if (id.isEmpty() || seen.contains(id)) continue;
                seen.add(id);
                merged.add(obj);
                long seq = obj.optLong("seq", 0L);
                if (seq > getLastSeq()) updateLastSeq(seq);
                if (!existingIds.contains(id)) changed = true;
            }
            for (JSONObject old : events) {
                String id = old.optString("id", "");
                if (!id.isEmpty() && !seen.contains(id)) {
                    seen.add(id);
                    merged.add(old);
                }
            }

            merged.sort((a, b) -> {
                String ta = a.optString("timestamp", "");
                String tb = b.optString("timestamp", "");
                int cmp = tb.compareTo(ta);
                if (cmp != 0) return cmp;
                return Long.compare(b.optLong("seq", 0L), a.optLong("seq", 0L));
            });

            if (merged.size() > MAX_EVENTS) {
                merged = new ArrayList<>(merged.subList(0, MAX_EVENTS));
            }
            events.clear();
            events.addAll(merged);
            if (changed || events.size() > 0) {
                persistEventsLocked();
            }
        }
    }

    /**
     * 插入单条新事件并返回是否应当触发手机弹窗（基于事件 ID 去重）
     */
    public boolean recordEventAndShouldNotify(JSONObject evt) {
        if (evt == null) return false;
        synchronized (lock) {
            String id = evt.optString("id", "");
            long seq = evt.optLong("seq", 0L);
            if (seq > 0) updateLastSeq(seq);

            if (!id.isEmpty()) {
                events.removeIf(item -> id.equals(item.optString("id", "")));
            }
            events.add(0, evt);
            if (events.size() > MAX_EVENTS) {
                events.remove(events.size() - 1);
            }
            persistEventsLocked();

            if (id.isEmpty()) return true;
            if (notifiedIds.contains(id)) {
                return false;
            }
            notifiedIds.add(id);
            persistNotifiedLocked();
            return true;
        }
    }

    /**
     * 标记初始快照中的旧事件为已读，避免首次连接把历史记录刷屏弹窗
     */
    public void markIdsAsNotified(JSONArray arr) {
        if (arr == null || arr.length() == 0) return;
        synchronized (lock) {
            boolean dirty = false;
            for (int i = 0; i < arr.length(); i++) {
                JSONObject obj = arr.optJSONObject(i);
                if (obj == null) continue;
                String id = obj.optString("id", "");
                if (!id.isEmpty() && !notifiedIds.contains(id)) {
                    notifiedIds.add(id);
                    dirty = true;
                }
            }
            if (dirty) persistNotifiedLocked();
        }
    }

    public void clearHistory() {
        synchronized (lock) {
            events.clear();
            persistEventsLocked();
        }
    }

    public JSONObject buildConfigJson() {
        JSONObject cfg = new JSONObject();
        try {
            cfg.put("lanHost", getLanHost());
            cfg.put("lanPort", getLanPort());
            cfg.put("lanPin", getLanPin());
            cfg.put("cloudEnabled", isCloudEnabled());
            cfg.put("cloudUrl", getCloudUrl());
            cfg.put("cloudToken", getCloudToken());
            cfg.put("routeMode", getRouteMode());
            cfg.put("serviceEnabled", isServiceEnabled());
        } catch (JSONException ignored) {
        }
        return cfg;
    }

    public JSONObject buildSnapshotJson() {
        synchronized (lock) {
            JSONObject root = new JSONObject();
            try {
                root.put("config", buildConfigJson());
                root.put("connectionState", connectionState);
                root.put("activeRoute", activeRoute);
                root.put("statusMessage", statusMessage);
                root.put("lastError", lastError);
                root.put("activeSessions", activeSessions);
                root.put("sources", sources);
                root.put("serverInfo", serverInfo);
                JSONArray evArr = new JSONArray();
                for (JSONObject e : events) {
                    evArr.put(e);
                }
                root.put("events", evArr);
            } catch (JSONException ignored) {
            }
            return root;
        }
    }
}
