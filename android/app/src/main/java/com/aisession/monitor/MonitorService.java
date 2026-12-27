package com.aisession.monitor;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.app.Service;
import android.content.Context;
import android.content.Intent;
import android.content.pm.ServiceInfo;
import android.media.AudioAttributes;
import android.media.RingtoneManager;
import android.net.ConnectivityManager;
import android.net.Network;
import android.net.NetworkCapabilities;
import android.net.Uri;
import android.os.Build;
import android.os.IBinder;
import android.os.PowerManager;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.BufferedReader;
import java.io.InputStream;
import java.io.InputStreamReader;
import java.net.HttpURLConnection;
import java.net.URL;
import java.net.URLEncoder;
import java.nio.charset.StandardCharsets;
import java.util.concurrent.CopyOnWriteArraySet;
import java.util.concurrent.atomic.AtomicBoolean;

/**
 * 后台常驻前台监听服务（Foreground Service · specialUse）
 *
 * 核心能力：
 *   1. 智能双路自动切换：
 *      - 在家 Wi-Fi 环境下优先探测并直连电脑局域网（0 云服务器流量）
 *      - 外出切换到 4G/5G 或局域网不可达时，自动无缝切换至云服务器超省流中继
 *      - 回到家连上 Wi-Fi 时，ConnectivityManager 自动探测局域网并无感切回直连
 *   2. 断线事件补发（?since=<seq>）：切换网络或短暂断连期间完成的会话不会漏报
 *   3. 高优先级横幅弹窗提醒（IMPORTANCE_HIGH + 铃声 + 震动 + 锁屏可见 + 点击直达结论详情）
 */
public final class MonitorService extends Service {

    public static final String ACTION_START = "com.aisession.monitor.ACTION_START";
    public static final String ACTION_STOP = "com.aisession.monitor.ACTION_STOP";
    public static final String ACTION_RECONNECT = "com.aisession.monitor.ACTION_RECONNECT";

    public static final String CHANNEL_STATUS_ID = "monitor_status_v1";
    public static final String CHANNEL_ALERT_ID = "session_alerts_v1";

    private static final int FOREGROUND_NOTIF_ID = 1001;
    private static final int ALERT_BASE_ID = 2000;

    public interface StateListener {
        void onStateChanged();
    }

    private static final CopyOnWriteArraySet<StateListener> LISTENERS = new CopyOnWriteArraySet<>();
    private static volatile MonitorService activeInstance;

    private SessionStore store;
    private NotificationManager notifManager;
    private ConnectivityManager connectivityManager;
    private ConnectivityManager.NetworkCallback networkCallback;

    private final AtomicBoolean running = new AtomicBoolean(false);
    private volatile Thread workerThread;
    private volatile HttpURLConnection activeConnection;
    private volatile boolean forceSwitchRequested = false;
    private int alertCounter = 0;

    public static void addListener(StateListener listener) {
        if (listener != null) LISTENERS.add(listener);
    }

    public static void removeListener(StateListener listener) {
        if (listener != null) LISTENERS.remove(listener);
    }

    public static boolean isRunning() {
        return activeInstance != null && activeInstance.running.get();
    }

    private static void notifyUiListeners() {
        for (StateListener l : LISTENERS) {
            try {
                l.onStateChanged();
            } catch (Exception ignored) {
            }
        }
    }

    @Override
    public void onCreate() {
        super.onCreate();
        activeInstance = this;
        store = SessionStore.getInstance(this);
        notifManager = (NotificationManager) getSystemService(Context.NOTIFICATION_SERVICE);
        connectivityManager = (ConnectivityManager) getSystemService(Context.CONNECTIVITY_SERVICE);
        ensureNotificationChannels();
        registerNetworkWatcher();
    }

    @Override
    public int onStartCommand(Intent intent, int flags, int startId) {
        String action = intent != null ? intent.getAction() : ACTION_START;

        if (ACTION_STOP.equals(action)) {
            store.setServiceEnabled(false);
            stopMonitoringInternal();
            stopSelf();
            return START_NOT_STICKY;
        }

        store.setServiceEnabled(true);
        startAsForeground("正在初始化双端监听…");

        if (ACTION_RECONNECT.equals(action) && running.get()) {
            triggerImmediateReconnect();
        } else if (!running.get()) {
            startWorkerLoop();
        }
        return START_STICKY;
    }

    @Override
    public void onDestroy() {
        unregisterNetworkWatcher();
        stopMonitoringInternal();
        activeInstance = null;
        super.onDestroy();
    }

    @Override
    public IBinder onBind(Intent intent) {
        return null;
    }

    private void ensureNotificationChannels() {
        if (notifManager == null) return;

        // 通道 1：常驻状态栏（静音、不打扰）
        NotificationChannel statusChannel = new NotificationChannel(
                CHANNEL_STATUS_ID,
                "后台监听保活状态",
                NotificationManager.IMPORTANCE_LOW
        );
        statusChannel.setDescription("保持与电脑端反重力/Codex 的实时连接状态提示（静音不弹窗）");
        statusChannel.setShowBadge(false);
        statusChannel.setSound(null, null);
        notifManager.createNotificationChannel(statusChannel);

        // 通道 2：会话完成高优先级弹窗通知（横幅 + 铃声 + 震动 + 锁屏可见）
        NotificationChannel alertChannel = new NotificationChannel(
                CHANNEL_ALERT_ID,
                "AI 会话完成弹窗提醒",
                NotificationManager.IMPORTANCE_HIGH
        );
        alertChannel.setDescription("当反重力或 Codex 会话完成、失败或中止时立即弹出横幅提醒");
        alertChannel.enableVibration(true);
        alertChannel.setVibrationPattern(new long[]{0, 180, 100, 220});
        alertChannel.enableLights(true);
        alertChannel.setLockscreenVisibility(Notification.VISIBILITY_PUBLIC);

        Uri defaultSound = RingtoneManager.getDefaultUri(RingtoneManager.TYPE_NOTIFICATION);
        AudioAttributes audioAttrs = new AudioAttributes.Builder()
                .setUsage(AudioAttributes.USAGE_NOTIFICATION)
                .setContentType(AudioAttributes.CONTENT_TYPE_SONIFICATION)
                .build();
        alertChannel.setSound(defaultSound, audioAttrs);
        notifManager.createNotificationChannel(alertChannel);
    }

    private void startAsForeground(String subtitle) {
        Notification notification = buildStatusNotification(subtitle);
        if (Build.VERSION.SDK_INT >= 34) {
            startForeground(FOREGROUND_NOTIF_ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_SPECIAL_USE);
        } else {
            startForeground(FOREGROUND_NOTIF_ID, notification);
        }
    }

    private void updateForegroundStatus(String subtitle) {
        if (notifManager != null && running.get()) {
            notifManager.notify(FOREGROUND_NOTIF_ID, buildStatusNotification(subtitle));
        }
    }

    private Notification buildStatusNotification(String subtitle) {
        Intent openIntent = new Intent(this, MainActivity.class);
        openIntent.setFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP | Intent.FLAG_ACTIVITY_CLEAR_TOP);
        PendingIntent openPi = PendingIntent.getActivity(
                this, 0, openIntent, PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE
        );

        Intent stopIntent = new Intent(this, MonitorService.class);
        stopIntent.setAction(ACTION_STOP);
        PendingIntent stopPi = PendingIntent.getService(
                this, 1, stopIntent, PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE
        );

        String routePrefix;
        String activeRoute = store.getActiveRoute();
        if ("lan".equals(activeRoute)) {
            routePrefix = "AI 会话哨兵 · 局域网直连";
        } else if ("cloud".equals(activeRoute)) {
            routePrefix = store.isCloudPcOnline() ? "AI 会话哨兵 · 云推送" : "AI 会话哨兵 · 云推送（电脑未连接）";
        } else {
            routePrefix = "AI 会话哨兵";
        }

        return new Notification.Builder(this, CHANNEL_STATUS_ID)
                .setSmallIcon(R.drawable.ic_stat_monitor)
                .setContentTitle(routePrefix)
                .setContentText(subtitle)
                .setOngoing(true)
                .setOnlyAlertOnce(true)
                .setContentIntent(openPi)
                .addAction(new Notification.Action.Builder(null, "停止监听", stopPi).build())
                .build();
    }

    private void registerNetworkWatcher() {
        if (connectivityManager == null) return;
        networkCallback = new ConnectivityManager.NetworkCallback() {
            @Override
            public void onAvailable(Network network) {
                handleNetworkChange();
            }

            @Override
            public void onLost(Network network) {
                handleNetworkChange();
            }

            @Override
            public void onCapabilitiesChanged(Network network, NetworkCapabilities caps) {
                // 二选一明确模式下按用户所选模式保持稳定连接，不再自动跨模式切换
            }
        };
        try {
            connectivityManager.registerDefaultNetworkCallback(networkCallback);
        } catch (Exception ignored) {
        }
    }

    private void unregisterNetworkWatcher() {
        if (connectivityManager != null && networkCallback != null) {
            try {
                connectivityManager.unregisterNetworkCallback(networkCallback);
            } catch (Exception ignored) {
            }
            networkCallback = null;
        }
    }

    private void handleNetworkChange() {
        if (!running.get()) return;
        // 网络切换后若当前尚未连上，立即触发一次快速重连
        if (!"connected".equals(store.getConnectionState())) {
            triggerImmediateReconnect();
        }
    }

    private void probeLanAndSwitchBack() {
        Thread t = new Thread(() -> {
            if (!running.get()) return;
            if (isLanReachable()) {
                triggerImmediateReconnect();
            }
        }, "LanProbeThread");
        t.setDaemon(true);
        t.start();
    }

    private boolean isOnWifi() {
        if (connectivityManager == null) return false;
        try {
            Network active = connectivityManager.getActiveNetwork();
            if (active == null) return false;
            NetworkCapabilities caps = connectivityManager.getNetworkCapabilities(active);
            return caps != null && caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI);
        } catch (Exception e) {
            return false;
        }
    }

    private void startWorkerLoop() {
        running.set(true);
        workerThread = new Thread(this::connectionLoop, "MonitorSseWorker");
        workerThread.setDaemon(true);
        workerThread.start();
    }

    private void disconnectQuietlyAsync(final HttpURLConnection conn) {
        if (conn == null) return;
        // 关键修复：Android 主线程调用 HttpURLConnection.disconnect() 会触发 NetworkOnMainThreadException，
        // 必须在后台线程中强断旧 Socket，否则切换模式时旧 SSE 长连接不会立即中断
        Thread t = new Thread(() -> {
            try {
                conn.disconnect();
            } catch (Exception ignored) {
            }
        }, "SseDisconnectThread");
        t.setDaemon(true);
        t.start();
    }

    private void triggerImmediateReconnect() {
        forceSwitchRequested = true;
        HttpURLConnection conn = activeConnection;
        activeConnection = null;
        disconnectQuietlyAsync(conn);
        Thread t = workerThread;
        if (t != null) {
            t.interrupt();
        }
    }

    private void stopMonitoringInternal() {
        running.set(false);
        HttpURLConnection conn = activeConnection;
        activeConnection = null;
        disconnectQuietlyAsync(conn);
        Thread t = workerThread;
        workerThread = null;
        if (t != null) {
            t.interrupt();
        }
        store.clearLiveRuntime();
        store.setConnectionStatus("disconnected", "none", "已停止监听", "");
        notifyUiListeners();
        stopForeground(STOP_FOREGROUND_REMOVE);
    }

    private boolean isLanReachable() {
        if (!store.hasLanConfig()) return false;
        HttpURLConnection conn = null;
        try {
            String urlStr = "http://" + store.getLanHost() + ":" + store.getLanPort() + "/api/health";
            conn = (HttpURLConnection) new URL(urlStr).openConnection();
            conn.setConnectTimeout(2400);
            conn.setReadTimeout(2400);
            conn.setRequestMethod("GET");
            int code = conn.getResponseCode();
            return code == 200;
        } catch (Exception ignored) {
            return false;
        } finally {
            if (conn != null) conn.disconnect();
        }
    }

    private static final class RouteTarget {
        final String routeType; // lan | cloud
        final String baseUrl;
        final String secret;
        final String displayLabel;

        RouteTarget(String routeType, String baseUrl, String secret, String displayLabel) {
            this.routeType = routeType;
            this.baseUrl = baseUrl;
            this.secret = secret;
            this.displayLabel = displayLabel;
        }
    }

    private RouteTarget selectBestRoute() {
        String mode = store.getRouteMode();
        if ("cloud".equals(mode)) {
            if (!store.hasCloudConfig()) return null;
            return new RouteTarget(
                    "cloud",
                    store.getCloudUrl(),
                    store.getCloudToken(),
                    "云推送服务");
        }

        if (!store.hasLanConfig()) return null;
        return new RouteTarget(
                "lan",
                "http://" + store.getLanHost() + ":" + store.getLanPort(),
                store.getLanPin(),
                "局域网 " + store.getLanHost());
    }

    private boolean tryAutoDiscoverLanEndpoint() {
        try {
            JSONArray found = LanDiscovery.discover(this, 1800);
            if (found != null && found.length() > 0) {
                JSONObject first = found.optJSONObject(0);
                if (first != null) {
                    String ip = first.optString("primaryIp", "").trim();
                    int port = first.optInt("port", 18765);
                    if (!ip.isEmpty()) {
                        store.saveLanEndpoint(ip, port);
                        notifyUiListeners();
                        return true;
                    }
                }
            }
        } catch (Exception ignored) {
        }
        return false;
    }

    private void connectionLoop() {
        int backoffMs = 2000;

        while (running.get()) {
            forceSwitchRequested = false;
            RouteTarget target = selectBestRoute();

            // 局域网模式若未保存 IP，先自动执行一次局域网 UDP 发现，免去手动扫描
            if (target == null && "lan".equals(store.getRouteMode())) {
                store.setConnectionStatus("connecting", "lan", "正在自动扫描局域网电脑…", "");
                updateForegroundStatus("正在自动扫描局域网电脑…");
                notifyUiListeners();
                if (tryAutoDiscoverLanEndpoint()) {
                    target = selectBestRoute();
                }
            }

            if (target == null) {
                String missingTip = "cloud".equals(store.getRouteMode())
                        ? "请前往设置填写云配对码"
                        : "局域网未发现您的电脑，请确认电脑已开启局域网模式";
                store.setConnectionStatus("connecting", store.getRouteMode(), missingTip, "");
                updateForegroundStatus(missingTip);
                notifyUiListeners();
                sleepInterruptible(4000);
                continue;
            }

            store.setConnectionStatus("connecting", target.routeType, "正在连接 " + target.displayLabel + "…", "");
            updateForegroundStatus("正在连接 " + target.displayLabel + "…");
            notifyUiListeners();

            int result = streamSse(target);

            if (!running.get()) break;

            if (forceSwitchRequested) {
                backoffMs = 1000;
                continue;
            }

            if (result == 401) {
                String authMsg = "lan".equals(target.routeType)
                        ? "局域网配对码错误，请核对电脑端配对码"
                        : "云配对码格式无效（至少 6 位），请检查";
                store.setConnectionStatus("error", target.routeType, authMsg, authMsg);
                updateForegroundStatus(authMsg);
                notifyUiListeners();
                sleepInterruptible(10000);
            } else {
                // 局域网直连失败时（例如电脑 IP 变化或刚从云模式切回局域网），自动静默重新扫描 UDP 获取最新 IP 与端口
                if ("lan".equals(target.routeType) && result == 0) {
                    if (tryAutoDiscoverLanEndpoint()) {
                        backoffMs = 1000;
                        continue;
                    }
                }
                if (result == 200) {
                    backoffMs = 2000;
                }
                String retryTip = "未连接到您的电脑，" + (backoffMs / 1000) + " 秒后自动重试…";
                store.setConnectionStatus("connecting", target.routeType, retryTip, "");
                updateForegroundStatus(retryTip);
                notifyUiListeners();
                sleepInterruptible(backoffMs);
                backoffMs = Math.min(backoffMs * 2, 12000);
            }
        }
    }

    private void sleepInterruptible(long ms) {
        try {
            Thread.sleep(ms);
        } catch (InterruptedException ignored) {
            Thread.interrupted();
        }
    }

    /**
     * 建立 SSE 长连接并持续消费事件流
     * @return HTTP 状态码（200 表示曾成功建立流后断开，401 表示鉴权失败，0 表示网络异常）
     */
    private int streamSse(RouteTarget target) {
        HttpURLConnection conn = null;
        boolean everConnected = false;
        try {
            long since = store.getLastSeq();
            StringBuilder urlBuilder = new StringBuilder();
            urlBuilder.append(target.baseUrl).append("/api/events?since=").append(since);
            if (!target.secret.isEmpty()) {
                String encoded = URLEncoder.encode(target.secret, "UTF-8");
                urlBuilder.append("&pin=").append(encoded).append("&token=").append(encoded);
            }

            conn = (HttpURLConnection) new URL(urlBuilder.toString()).openConnection();
            activeConnection = conn;
            conn.setRequestMethod("GET");
            conn.setConnectTimeout(8000);
            // 读超时 65 秒（兼容局域网 15s 心跳与云中继 45s 超省流心跳，超时即判定半开断线并重连）
            conn.setReadTimeout(65000);
            conn.setUseCaches(false);
            conn.setRequestProperty("Accept", "text/event-stream");
            conn.setRequestProperty("Cache-Control", "no-cache");
            if (!target.secret.isEmpty()) {
                conn.setRequestProperty("X-Monitor-Pin", target.secret);
                conn.setRequestProperty("X-Relay-Token", target.secret);
            }

            int code = conn.getResponseCode();
            if (code == 401 || code == 403) {
                return 401;
            }
            if (code != 200) {
                return code;
            }

            everConnected = true;
            String connectedText = "lan".equals(target.routeType)
                    ? "局域网直连已就绪（0 云流量）"
                    : "云中继在线（超省流模式）";
            store.setConnectionStatus("connected", target.routeType, connectedText, "");
            refreshOngoingNotificationSummary();
            notifyUiListeners();

            InputStream is = conn.getInputStream();
            BufferedReader reader = new BufferedReader(new InputStreamReader(is, StandardCharsets.UTF_8));

            String eventType = "message";
            StringBuilder dataBuf = new StringBuilder();
            String line;

            while (running.get() && (line = reader.readLine()) != null) {
                if (line.isEmpty()) {
                    if (dataBuf.length() > 0) {
                        handleSseEvent(eventType, dataBuf.toString());
                        dataBuf.setLength(0);
                    }
                    eventType = "message";
                    continue;
                }
                if (line.startsWith(":")) {
                    // 心跳注释帧，保持连接活跃
                    continue;
                }
                if (line.startsWith("event:")) {
                    eventType = line.substring(6).trim();
                } else if (line.startsWith("data:")) {
                    if (dataBuf.length() > 0) dataBuf.append('\n');
                    dataBuf.append(line.substring(5).trim());
                } else if (line.startsWith("id:")) {
                    try {
                        long seq = Long.parseLong(line.substring(3).trim());
                        store.updateLastSeq(seq);
                    } catch (NumberFormatException ignored) {
                    }
                }
            }
            return 200;
        } catch (Exception ignored) {
            return everConnected ? 200 : 0;
        } finally {
            if (conn != null) {
                try {
                    conn.disconnect();
                } catch (Exception ignored) {
                }
            }
            if (activeConnection == conn) {
                activeConnection = null;
            }
        }
    }

    private void handleSseEvent(String eventType, String jsonData) {
        try {
            JSONObject obj = new JSONObject(jsonData);

            if ("snapshot".equals(eventType)) {
                JSONArray active = obj.optJSONArray("activeSessions");
                JSONObject sources = obj.optJSONObject("sources");
                JSONObject serverInfo = obj.optJSONObject("serverInfo");
                JSONArray recent = obj.optJSONArray("recentEvents");
                JSONArray missed = obj.optJSONArray("missedEvents");
                long latestSeq = obj.optLong("latestSeq", 0L);

                store.updateLiveState(active, sources, serverInfo);
                // 先记录本次重连补发的遗漏事件并触发弹窗
                if (missed != null && missed.length() > 0) {
                    for (int i = 0; i < missed.length(); i++) {
                        JSONObject evt = missed.optJSONObject(i);
                        if (evt != null && store.recordEventAndShouldNotify(evt)) {
                            showTaskAlertNotification(evt);
                        }
                    }
                }
                // 其余历史事件合并展示并标记为已读（防止首次接入刷屏弹窗）
                if (recent != null) {
                    store.markIdsAsNotified(recent);
                    store.mergeEvents(recent);
                }
                if (latestSeq > 0) {
                    store.updateLastSeq(latestSeq);
                }

                refreshOngoingNotificationSummary();
                notifyUiListeners();
                return;
            }

            if ("active_update".equals(eventType)) {
                JSONArray active = obj.optJSONArray("activeSessions");
                JSONObject sources = obj.optJSONObject("sources");
                JSONObject remoteReply = obj.optJSONObject("remoteReply");
                Boolean pcOnline = obj.has("pcOnline") ? Boolean.valueOf(obj.optBoolean("pcOnline")) : null;
                store.updateLiveState(active, sources, null);
                store.updateServerLivePatch(pcOnline, remoteReply);
                refreshOngoingNotificationSummary();
                notifyUiListeners();
                return;
            }

            if ("task_event".equals(eventType)) {
                String evtId = obj.optString("id", "");
                if (!evtId.startsWith("cloud_test_")) {
                    store.updateServerLivePatch(Boolean.TRUE, null);
                }
                boolean shouldPopup = store.recordEventAndShouldNotify(obj);
                notifyUiListeners();
                if (shouldPopup) {
                    showTaskAlertNotification(obj);
                }
            }
        } catch (Exception ignored) {
        }
    }

    private void refreshOngoingNotificationSummary() {
        int activeCount = store.getActiveSessionCount();
        String routeText = "lan".equals(store.getActiveRoute())
                ? "局域网直连"
                : "云推送";
        String subtitle;
        if ("cloud".equals(store.getActiveRoute()) && !store.isCloudPcOnline()) {
            subtitle = "云推送 · 您的电脑当前未连接，等待上线";
        } else {
            subtitle = activeCount > 0
                    ? routeText + " · 当前 " + activeCount + " 个会话执行中"
                    : routeText + " · 正在后台静默守候反重力与 Codex";
        }
        updateForegroundStatus(subtitle);
    }

    /**
     * 弹出系统高优先级横幅提醒（显示来源、会话名、状态与最新结论输出，点击直达完整详情）
     */
    private void showTaskAlertNotification(JSONObject evt) {
        if (notifManager == null) return;

        PowerManager.WakeLock wakeLock = null;
        try {
            PowerManager pm = (PowerManager) getSystemService(Context.POWER_SERVICE);
            if (pm != null) {
                wakeLock = pm.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "AISessionMonitor:AlertWake");
                wakeLock.acquire(3000L);
            }
        } catch (Exception ignored) {
        }

        try {
            String eventId = evt.optString("id", "");
            String sourceLabel = evt.optString("sourceLabel", "AI");
            String sessionName = evt.optString("sessionName", "未命名会话");
            String status = evt.optString("status", "completed");
            String statusLabel = evt.optString("statusLabel", "已完成");
            String preview = evt.optString("preview", "会话已结束，点击查看详细结论。");
            String project = evt.optString("project", "");

            String tagPrefix = "[" + sourceLabel + "]";
            if ("failed".equals(status)) {
                tagPrefix = "[" + sourceLabel + " · 异常]";
            } else if ("cancelled".equals(status)) {
                tagPrefix = "[" + sourceLabel + " · 已中止]";
            } else if ("waiting".equals(status)) {
                tagPrefix = "[" + sourceLabel + " · 待回复]";
            }

            String title = tagPrefix + " " + sessionName;
            StringBuilder expanded = new StringBuilder();
            expanded.append("来源：").append(sourceLabel)
                    .append(" · 状态：").append(statusLabel);
            if (!project.isEmpty()) {
                expanded.append(" · 项目：").append(project);
            }
            expanded.append("\n").append(preview);

            Intent tapIntent = new Intent(this, MainActivity.class);
            tapIntent.setFlags(Intent.FLAG_ACTIVITY_NEW_TASK | Intent.FLAG_ACTIVITY_SINGLE_TOP | Intent.FLAG_ACTIVITY_CLEAR_TOP);
            tapIntent.putExtra("open_event_id", eventId);

            int notifId = ALERT_BASE_ID + ((++alertCounter) % 500);
            PendingIntent tapPi = PendingIntent.getActivity(
                    this,
                    notifId,
                    tapIntent,
                    PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE
            );

            Notification notification = new Notification.Builder(this, CHANNEL_ALERT_ID)
                    .setSmallIcon(R.drawable.ic_stat_monitor)
                    .setContentTitle(title)
                    .setContentText(preview)
                    .setSubText(sourceLabel + " · " + statusLabel)
                    .setStyle(new Notification.BigTextStyle()
                            .setBigContentTitle(title)
                            .bigText(expanded.toString()))
                    .setCategory(Notification.CATEGORY_MESSAGE)
                    .setVisibility(Notification.VISIBILITY_PUBLIC)
                    .setAutoCancel(true)
                    .setContentIntent(tapPi)
                    .build();

            notifManager.notify(notifId, notification);
        } catch (Exception ignored) {
        } finally {
            if (wakeLock != null && wakeLock.isHeld()) {
                try {
                    wakeLock.release();
                } catch (Exception ignored) {
                }
            }
        }
    }
}
