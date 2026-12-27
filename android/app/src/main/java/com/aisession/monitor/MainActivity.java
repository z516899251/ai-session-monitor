package com.aisession.monitor;

import android.Manifest;
import android.annotation.SuppressLint;
import android.app.Activity;
import android.app.NotificationManager;
import android.content.ClipData;
import android.content.ClipboardManager;
import android.content.Context;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.graphics.Color;
import android.graphics.Insets;
import android.net.ConnectivityManager;
import android.net.Network;
import android.net.NetworkCapabilities;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.os.PowerManager;
import android.provider.Settings;
import android.util.Base64;
import android.util.LruCache;
import android.view.ViewGroup;
import android.view.WindowInsets;
import android.view.WindowInsetsController;
import android.webkit.JavascriptInterface;
import android.webkit.WebChromeClient;
import android.webkit.WebSettings;
import android.webkit.WebView;
import android.webkit.WebViewClient;
import android.widget.FrameLayout;
import android.widget.Toast;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.BufferedReader;
import java.io.ByteArrayOutputStream;
import java.io.InputStream;
import java.io.InputStreamReader;
import java.io.OutputStream;
import java.net.HttpURLConnection;
import java.net.URL;
import java.net.URLEncoder;
import java.nio.charset.StandardCharsets;

/**
 * 主界面 Activity：原生 WebView 控制台 + JavaScript 原生桥接
 * - 启动时自动恢复监听服务（若用户此前已开启）
 * - 点击系统弹窗通知时直接跳转到该条会话的完整结论详情
 */
public final class MainActivity extends Activity implements MonitorService.StateListener {

    private static final int REQ_POST_NOTIFICATIONS = 3001;

    private WebView webView;
    private SessionStore store;
    private boolean pageReady = false;
    private String pendingOpenEventId = null;
    private final LruCache<String, String> mediaDataUrlCache = new LruCache<>(36);

    @SuppressLint("SetJavaScriptEnabled")
    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);

        store = SessionStore.getInstance(this);
        extractDeepLink(getIntent());

        webView = new WebView(this);
        webView.setBackgroundColor(Color.parseColor("#F5F6F8"));
        webView.setHorizontalScrollBarEnabled(false);
        webView.setOverScrollMode(WebView.OVER_SCROLL_NEVER);

        WebSettings settings = webView.getSettings();
        settings.setJavaScriptEnabled(true);
        settings.setDomStorageEnabled(true);
        settings.setAllowFileAccess(true);
        settings.setUseWideViewPort(false);
        settings.setLoadWithOverviewMode(false);
        settings.setBuiltInZoomControls(false);
        settings.setDisplayZoomControls(false);
        settings.setTextZoom(100);

        webView.addJavascriptInterface(new AndroidBridge(), "AndroidBridge");
        webView.setWebChromeClient(new WebChromeClient());
        webView.setWebViewClient(new WebViewClient() {
            @Override
            public void onPageFinished(WebView view, String url) {
                pageReady = true;
                pushStateToWeb();
                flushPendingDeepLink();
            }
        });

        FrameLayout rootContainer = new FrameLayout(this);
        rootContainer.setBackgroundColor(Color.WHITE);
        rootContainer.addView(webView, new FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT,
                ViewGroup.LayoutParams.MATCH_PARENT
        ));

        // 适配 Android 15 强制 Edge-to-Edge 及刘海屏/手势导航栏/输入法高度，顶部与底部白底自然衔接
        rootContainer.setOnApplyWindowInsetsListener((view, insets) -> {
            if (Build.VERSION.SDK_INT >= 30) {
                Insets sysBars = insets.getInsets(
                        WindowInsets.Type.systemBars() | WindowInsets.Type.displayCutout()
                );
                Insets ime = insets.getInsets(WindowInsets.Type.ime());
                view.setPadding(
                        sysBars.left,
                        sysBars.top,
                        sysBars.right,
                        Math.max(sysBars.bottom, ime.bottom)
                );
                return WindowInsets.CONSUMED;
            } else {
                view.setPadding(
                        insets.getSystemWindowInsetLeft(),
                        insets.getSystemWindowInsetTop(),
                        insets.getSystemWindowInsetRight(),
                        insets.getSystemWindowInsetBottom()
                );
                return insets.consumeSystemWindowInsets();
            }
        });

        setContentView(rootContainer);
        rootContainer.requestApplyInsets();

        // 浅色主题：设置状态栏与导航栏为深色清晰图标
        if (Build.VERSION.SDK_INT >= 30) {
            WindowInsetsController controller = getWindow().getInsetsController();
            if (controller != null) {
                int lightBars = WindowInsetsController.APPEARANCE_LIGHT_STATUS_BARS
                        | WindowInsetsController.APPEARANCE_LIGHT_NAVIGATION_BARS;
                controller.setSystemBarsAppearance(lightBars, lightBars);
            }
        }

        webView.loadUrl("file:///android_asset/www/index.html");

        requestNotificationPermissionIfNeeded();

        // 若上次处于开启状态且已有配置，打开 App 时确保后台监听服务处于运行中
        if (store.isServiceEnabled() && (store.hasLanConfig() || store.hasCloudConfig()) && !MonitorService.isRunning()) {
            Intent svc = new Intent(this, MonitorService.class);
            svc.setAction(MonitorService.ACTION_START);
            startForegroundService(svc);
        }
    }

    @Override
    protected void onNewIntent(Intent intent) {
        super.onNewIntent(intent);
        setIntent(intent);
        extractDeepLink(intent);
        flushPendingDeepLink();
    }

    @Override
    protected void onResume() {
        super.onResume();
        MonitorService.addListener(this);
        if (pageReady) {
            pushStateToWeb();
        }
    }

    @Override
    protected void onPause() {
        MonitorService.removeListener(this);
        super.onPause();
    }

    @Override
    protected void onDestroy() {
        MonitorService.removeListener(this);
        if (webView != null) {
            webView.destroy();
            webView = null;
        }
        super.onDestroy();
    }

    @Override
    public void onBackPressed() {
        if (webView != null && pageReady) {
            webView.evaluateJavascript("window.__handleAndroidBack ? window.__handleAndroidBack() : false", value -> {
                if (!"true".equals(value)) {
                    super.onBackPressed();
                }
            });
        } else {
            super.onBackPressed();
        }
    }

    @Override
    public void onStateChanged() {
        runOnUiThread(this::pushStateToWeb);
    }

    @Override
    public void onRequestPermissionsResult(int requestCode, String[] permissions, int[] grantResults) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == REQ_POST_NOTIFICATIONS) {
            pushStateToWeb();
        }
    }

    private void extractDeepLink(Intent intent) {
        if (intent == null) return;
        String eventId = intent.getStringExtra("open_event_id");
        if (eventId != null && !eventId.isEmpty()) {
            pendingOpenEventId = eventId;
            intent.removeExtra("open_event_id");
        }
    }

    private void flushPendingDeepLink() {
        if (!pageReady || pendingOpenEventId == null || webView == null) return;
        String eventId = pendingOpenEventId;
        pendingOpenEventId = null;
        String safeJson = JSONObject.quote(eventId);
        evalJs("window.__openEventById && window.__openEventById(" + safeJson + ");");
    }

    private void requestNotificationPermissionIfNeeded() {
        if (Build.VERSION.SDK_INT >= 33) {
            if (checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED) {
                requestPermissions(new String[]{Manifest.permission.POST_NOTIFICATIONS}, REQ_POST_NOTIFICATIONS);
            }
        }
    }

    private boolean isNotificationGranted() {
        if (Build.VERSION.SDK_INT >= 33) {
            if (checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED) {
                return false;
            }
        }
        NotificationManager nm = (NotificationManager) getSystemService(Context.NOTIFICATION_SERVICE);
        return nm == null || nm.areNotificationsEnabled();
    }

    private boolean isBatteryOptimizationIgnored() {
        PowerManager pm = (PowerManager) getSystemService(Context.POWER_SERVICE);
        return pm != null && pm.isIgnoringBatteryOptimizations(getPackageName());
    }

    private boolean isWifiConnected() {
        ConnectivityManager cm = (ConnectivityManager) getSystemService(Context.CONNECTIVITY_SERVICE);
        if (cm == null) return false;
        try {
            Network net = cm.getActiveNetwork();
            if (net == null) return false;
            NetworkCapabilities caps = cm.getNetworkCapabilities(net);
            return caps != null && caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI);
        } catch (Exception e) {
            return false;
        }
    }

    private JSONObject buildFullPayload() {
        JSONObject payload = store.buildSnapshotJson();
        try {
            JSONObject env = new JSONObject();
            env.put("notificationsGranted", isNotificationGranted());
            env.put("batteryOptimizationIgnored", isBatteryOptimizationIgnored());
            env.put("wifiConnected", isWifiConnected());
            env.put("serviceRunning", MonitorService.isRunning());
            env.put("appVersion", "2.5.0");
            payload.put("device", env);
        } catch (Exception ignored) {
        }
        return payload;
    }

    private void pushStateToWeb() {
        if (!pageReady || webView == null) return;
        String json = buildFullPayload().toString()
                .replace("\u2028", "\\u2028")
                .replace("\u2029", "\\u2029");
        evalJs("window.__onNativeState && window.__onNativeState(" + json + ");");
    }

    private void evalJs(String script) {
        runOnUiThread(() -> {
            if (webView != null) {
                webView.evaluateJavascript(script, null);
            }
        });
    }

    private final class AndroidBridge {

        @JavascriptInterface
        public String getInitialState() {
            return buildFullPayload().toString();
        }

        @JavascriptInterface
        public void saveAndConnect(String configJson) {
            try {
                JSONObject cfg = new JSONObject(configJson);
                String prevMode = store.getRouteMode();
                store.saveConfig(cfg);
                String nextMode = store.getRouteMode();
                if (!prevMode.equals(nextMode)) {
                    store.clearLiveRuntime();
                }
                store.setServiceEnabled(true);
                Intent intent = new Intent(MainActivity.this, MonitorService.class);
                intent.setAction(MonitorService.isRunning() ? MonitorService.ACTION_RECONNECT : MonitorService.ACTION_START);
                startForegroundService(intent);
                runOnUiThread(() -> {
                    Toast.makeText(MainActivity.this,
                            !prevMode.equals(nextMode) ? "已切换模式，正在连接监听服务…" : "配置已保存，正在连接监听服务…",
                            Toast.LENGTH_SHORT).show();
                    pushStateToWeb();
                });
            } catch (Exception e) {
                runOnUiThread(() -> Toast.makeText(MainActivity.this, "配置保存失败: " + e.getMessage(), Toast.LENGTH_SHORT).show());
            }
        }

        @JavascriptInterface
        public void disconnect() {
            store.setServiceEnabled(false);
            Intent intent = new Intent(MainActivity.this, MonitorService.class);
            intent.setAction(MonitorService.ACTION_STOP);
            startService(intent);
            runOnUiThread(() -> {
                Toast.makeText(MainActivity.this, "已停止后台监听", Toast.LENGTH_SHORT).show();
                pushStateToWeb();
            });
        }

        @JavascriptInterface
        public void scanLan() {
            Thread t = new Thread(() -> {
                JSONArray found = LanDiscovery.discover(MainActivity.this, 2200);
                String safe = found.toString()
                        .replace("\u2028", "\\u2028")
                        .replace("\u2029", "\\u2029");
                evalJs("window.__onLanScanResult && window.__onLanScanResult(" + safe + ");");
            }, "LanScanThread");
            t.setDaemon(true);
            t.start();
        }

        @JavascriptInterface
        public void sendTestPush(String source) {
            Thread t = new Thread(() -> {
                String targetUrl;
                String secret;

                if ("cloud".equals(store.getRouteMode())) {
                    if (!store.hasCloudConfig()) {
                        runOnUiThread(() -> Toast.makeText(MainActivity.this, "请先填写自建云中继地址与云配对码并保存", Toast.LENGTH_SHORT).show());
                        return;
                    }
                    targetUrl = store.getCloudUrl() + "/api/test-push";
                    secret = store.getCloudToken();
                } else {
                    if (!store.hasLanConfig()) {
                        runOnUiThread(() -> Toast.makeText(MainActivity.this, "请先扫描局域网电脑并保存", Toast.LENGTH_SHORT).show());
                        return;
                    }
                    targetUrl = "http://" + store.getLanHost() + ":" + store.getLanPort() + "/api/test-push";
                    secret = store.getLanPin();
                }

                HttpURLConnection conn = null;
                try {
                    conn = (HttpURLConnection) new URL(targetUrl).openConnection();
                    conn.setRequestMethod("POST");
                    conn.setConnectTimeout(5000);
                    conn.setReadTimeout(5000);
                    conn.setDoOutput(true);
                    conn.setRequestProperty("Content-Type", "application/json");
                    if (!secret.isEmpty()) {
                        conn.setRequestProperty("X-Monitor-Pin", secret);
                        conn.setRequestProperty("X-Relay-Token", secret);
                    }
                    String body = "{\"source\":" + JSONObject.quote(source) + "}";
                    try (OutputStream os = conn.getOutputStream()) {
                        os.write(body.getBytes(StandardCharsets.UTF_8));
                    }
                    int code = conn.getResponseCode();
                    String msg = (code == 200)
                            ? "已触发测试弹窗，请留意顶部横幅通知"
                            : (code == 401 ? "配对码或中继密钥错误（HTTP 401）" : "请求失败（HTTP " + code + "）");
                    runOnUiThread(() -> Toast.makeText(MainActivity.this, msg, Toast.LENGTH_SHORT).show());
                } catch (Exception e) {
                    boolean isCloud = "cloud".equals(store.getRouteMode());
                    String friendly = isCloud
                            ? "无法连接云中继服务器，请确认云端服务已启动"
                            : "无法连接您的电脑，请确认电脑端已开启局域网监听且同 Wi-Fi";
                    runOnUiThread(() -> Toast.makeText(MainActivity.this, friendly, Toast.LENGTH_LONG).show());
                } finally {
                    if (conn != null) conn.disconnect();
                }
            }, "TestPushThread");
            t.setDaemon(true);
            t.start();
        }

        private String[] resolveActiveEndpoint() {
            if ("cloud".equals(store.getRouteMode())) {
                if (!store.hasCloudConfig()) return null;
                return new String[]{store.getCloudUrl(), store.getCloudToken()};
            }
            if (!store.hasLanConfig()) return null;
            return new String[]{"http://" + store.getLanHost() + ":" + store.getLanPort(), store.getLanPin()};
        }

        private void dispatchJsonCallback(String fnName, String requestId, JSONObject payload) {
            try {
                if (requestId != null && !payload.has("requestId")) {
                    payload.put("requestId", requestId);
                }
            } catch (Exception ignored) {
            }
            String json = payload.toString()
                    .replace("\u2028", "\\u2028")
                    .replace("\u2029", "\\u2029");
            evalJs("window." + fnName + " && window." + fnName + "(" + json + ");");
        }

        @JavascriptInterface
        public void fetchSessionsList(String requestId, String sourceFilter, int limit) {
            Thread t = new Thread(() -> {
                JSONObject fallback = new JSONObject();
                try {
                    String[] ep = resolveActiveEndpoint();
                    if (ep == null) {
                        fallback.put("ok", false);
                        fallback.put("error", "尚未配置连接参数");
                        dispatchJsonCallback("__onSessionsListResult", requestId, fallback);
                        return;
                    }
                    String src = (sourceFilter == null || sourceFilter.isEmpty()) ? "all" : sourceFilter;
                    int lim = Math.max(10, Math.min(200, limit <= 0 ? 100 : limit));
                    String urlStr = ep[0] + "/api/sessions?source=" + URLEncoder.encode(src, "UTF-8") + "&limit=" + lim;
                    JSONObject res = httpGetJson(urlStr, ep[1], 8000, 20000);
                    dispatchJsonCallback("__onSessionsListResult", requestId, res);
                } catch (Exception e) {
                    try {
                        fallback.put("ok", false);
                        fallback.put("error", "拉取会话列表失败：" + e.getMessage());
                    } catch (Exception ignored) {
                    }
                    dispatchJsonCallback("__onSessionsListResult", requestId, fallback);
                }
            }, "FetchSessionsThread");
            t.setDaemon(true);
            t.start();
        }

        @JavascriptInterface
        public void fetchSessionMessages(String requestId, String source, String sessionId, int limit) {
            Thread t = new Thread(() -> {
                JSONObject fallback = new JSONObject();
                try {
                    String[] ep = resolveActiveEndpoint();
                    if (ep == null) {
                        fallback.put("ok", false);
                        fallback.put("error", "尚未配置连接参数");
                        dispatchJsonCallback("__onSessionMessagesResult", requestId, fallback);
                        return;
                    }
                    int lim = Math.max(10, Math.min(200, limit <= 0 ? 80 : limit));
                    String urlStr = ep[0] + "/api/session/messages?source="
                            + URLEncoder.encode(source != null ? source : "", "UTF-8")
                            + "&id=" + URLEncoder.encode(sessionId != null ? sessionId : "", "UTF-8")
                            + "&limit=" + lim;
                    JSONObject res = httpGetJson(urlStr, ep[1], 8000, 22000);
                    dispatchJsonCallback("__onSessionMessagesResult", requestId, res);
                } catch (Exception e) {
                    try {
                        fallback.put("ok", false);
                        fallback.put("error", "拉取对话记录失败：" + e.getMessage());
                    } catch (Exception ignored) {
                    }
                    dispatchJsonCallback("__onSessionMessagesResult", requestId, fallback);
                }
            }, "FetchMessagesThread");
            t.setDaemon(true);
            t.start();
        }

        @JavascriptInterface
        public void fetchMediaDataUrl(String mediaId) {
            if (mediaId == null || mediaId.trim().isEmpty()) return;
            final String key = mediaId.trim();
            String cached = mediaDataUrlCache.get(key);
            if (cached != null) {
                JSONObject hit = new JSONObject();
                try {
                    hit.put("mediaId", key);
                    hit.put("ok", true);
                    hit.put("dataUrl", cached);
                } catch (Exception ignored) {
                }
                dispatchJsonCallback("__onMediaLoaded", null, hit);
                return;
            }

            Thread t = new Thread(() -> {
                JSONObject out = new JSONObject();
                try {
                    out.put("mediaId", key);
                    String[] ep = resolveActiveEndpoint();
                    if (ep == null) {
                        out.put("ok", false);
                        out.put("error", "未连接");
                        dispatchJsonCallback("__onMediaLoaded", null, out);
                        return;
                    }
                    String urlStr = ep[0] + "/api/media?id=" + URLEncoder.encode(key, "UTF-8");
                    HttpURLConnection conn = null;
                    try {
                        conn = (HttpURLConnection) new URL(urlStr).openConnection();
                        conn.setRequestMethod("GET");
                        conn.setConnectTimeout(8000);
                        conn.setReadTimeout(22000);
                        if (!ep[1].isEmpty()) {
                            conn.setRequestProperty("X-Monitor-Pin", ep[1]);
                            conn.setRequestProperty("X-Relay-Token", ep[1]);
                        }
                        int code = conn.getResponseCode();
                        if (code >= 200 && code < 300) {
                            String ct = conn.getContentType();
                            if (ct == null || ct.isEmpty()) ct = "image/jpeg";
                            int semi = ct.indexOf(';');
                            if (semi > 0) ct = ct.substring(0, semi).trim();

                            ByteArrayOutputStream baos = new ByteArrayOutputStream();
                            try (InputStream is = conn.getInputStream()) {
                                byte[] buf = new byte[8192];
                                int n;
                                while ((n = is.read(buf)) > 0) {
                                    baos.write(buf, 0, n);
                                    if (baos.size() > 3 * 1024 * 1024) break;
                                }
                            }
                            String b64 = Base64.encodeToString(baos.toByteArray(), Base64.NO_WRAP);
                            String dataUrl = "data:" + ct + ";base64," + b64;
                            mediaDataUrlCache.put(key, dataUrl);
                            out.put("ok", true);
                            out.put("dataUrl", dataUrl);
                        } else {
                            out.put("ok", false);
                            out.put("error", "图片加载失败（HTTP " + code + "）");
                        }
                    } finally {
                        if (conn != null) conn.disconnect();
                    }
                } catch (Exception e) {
                    try {
                        out.put("ok", false);
                        out.put("error", "图片加载失败：" + e.getMessage());
                    } catch (Exception ignored) {
                    }
                }
                dispatchJsonCallback("__onMediaLoaded", null, out);
            }, "FetchMediaThread");
            t.setDaemon(true);
            t.start();
        }

        private JSONObject httpGetJson(String urlStr, String secret, int connectTimeout, int readTimeout) throws Exception {
            HttpURLConnection conn = null;
            try {
                conn = (HttpURLConnection) new URL(urlStr).openConnection();
                conn.setRequestMethod("GET");
                conn.setConnectTimeout(connectTimeout);
                conn.setReadTimeout(readTimeout);
                conn.setUseCaches(false);
                if (secret != null && !secret.isEmpty()) {
                    conn.setRequestProperty("X-Monitor-Pin", secret);
                    conn.setRequestProperty("X-Relay-Token", secret);
                }
                int code = conn.getResponseCode();
                InputStream is = (code >= 200 && code < 300) ? conn.getInputStream() : conn.getErrorStream();
                String respText = "";
                if (is != null) {
                    StringBuilder sb = new StringBuilder();
                    try (BufferedReader br = new BufferedReader(new InputStreamReader(is, StandardCharsets.UTF_8))) {
                        String line;
                        while ((line = br.readLine()) != null) sb.append(line);
                    }
                    respText = sb.toString().trim();
                }
                JSONObject obj = null;
                if (!respText.isEmpty()) {
                    try {
                        obj = new JSONObject(respText);
                    } catch (Exception ignored) {
                    }
                }
                if (obj == null) obj = new JSONObject();
                if (code < 200 || code >= 300) {
                    obj.put("ok", false);
                    obj.put("statusCode", code);
                    if (obj.optString("error", "").isEmpty()) {
                        obj.put("error", code == 404
                                ? "服务端版本偏旧，请更新电脑端与云中继"
                                : (code == 401 ? "配对码校验失败（HTTP 401）" : "请求失败（HTTP " + code + "）"));
                    }
                }
                return obj;
            } finally {
                if (conn != null) conn.disconnect();
            }
        }

        @JavascriptInterface
        public void sendSessionReply(String requestId, String source, String sessionId, String sessionName, String message) {
            Thread t = new Thread(() -> {
                JSONObject result = new JSONObject();
                try {
                    result.put("requestId", requestId != null ? requestId : "");
                    result.put("source", source != null ? source : "");
                    result.put("sessionId", sessionId != null ? sessionId : "");

                    String targetUrl;
                    String secret;
                    if ("cloud".equals(store.getRouteMode())) {
                        if (!store.hasCloudConfig()) {
                            result.put("ok", false);
                            result.put("error", "请先填写云配对码并连接");
                            dispatchReplyResult(result);
                            return;
                        }
                        targetUrl = store.getCloudUrl() + "/api/reply";
                        secret = store.getCloudToken();
                    } else {
                        if (!store.hasLanConfig()) {
                            result.put("ok", false);
                            result.put("error", "请先扫描局域网电脑并连接");
                            dispatchReplyResult(result);
                            return;
                        }
                        targetUrl = "http://" + store.getLanHost() + ":" + store.getLanPort() + "/api/reply";
                        secret = store.getLanPin();
                    }

                    JSONObject bodyObj = new JSONObject();
                    bodyObj.put("source", source != null ? source : "");
                    bodyObj.put("sessionId", sessionId != null ? sessionId : "");
                    bodyObj.put("sessionName", sessionName != null ? sessionName : "");
                    bodyObj.put("message", message != null ? message : "");

                    HttpURLConnection conn = null;
                    try {
                        conn = (HttpURLConnection) new URL(targetUrl).openConnection();
                        conn.setRequestMethod("POST");
                        conn.setConnectTimeout(8000);
                        conn.setReadTimeout(28000);
                        conn.setDoOutput(true);
                        conn.setRequestProperty("Content-Type", "application/json; charset=utf-8");
                        if (!secret.isEmpty()) {
                            conn.setRequestProperty("X-Monitor-Pin", secret);
                            conn.setRequestProperty("X-Relay-Token", secret);
                        }
                        byte[] outBytes = bodyObj.toString().getBytes(StandardCharsets.UTF_8);
                        try (OutputStream os = conn.getOutputStream()) {
                            os.write(outBytes);
                        }

                        int code = conn.getResponseCode();
                        InputStream is = (code >= 200 && code < 300) ? conn.getInputStream() : conn.getErrorStream();
                        String respText = "";
                        if (is != null) {
                            StringBuilder sb = new StringBuilder();
                            try (BufferedReader br = new BufferedReader(new InputStreamReader(is, StandardCharsets.UTF_8))) {
                                String line;
                                while ((line = br.readLine()) != null) {
                                    sb.append(line);
                                }
                            }
                            respText = sb.toString().trim();
                        }

                        JSONObject respJson = null;
                        if (!respText.isEmpty()) {
                            try {
                                respJson = new JSONObject(respText);
                            } catch (Exception ignored) {
                            }
                        }

                        boolean ok = (code >= 200 && code < 300) && (respJson == null || respJson.optBoolean("ok", true));
                        result.put("ok", ok);
                        result.put("statusCode", code);
                        if (respJson != null) {
                            result.put("mode", respJson.optString("mode", ""));
                            result.put("message", respJson.optString("message", ""));
                            result.put("error", respJson.optString("error", ""));
                        }
                        if (!ok && result.optString("error", "").isEmpty()) {
                            if (code == 401) {
                                result.put("error", "配对码校验失败（HTTP 401）");
                            } else if (code == 404) {
                                result.put("error", "当前服务端暂不支持远程回复，请升级电脑端与云中继");
                            } else {
                                result.put("error", "投递失败（HTTP " + code + "）");
                            }
                        }
                    } finally {
                        if (conn != null) conn.disconnect();
                    }
                } catch (Exception e) {
                    try {
                        result.put("ok", false);
                        result.put("error", "发送失败：" + e.getMessage());
                    } catch (Exception ignored) {
                    }
                }
                dispatchReplyResult(result);
            }, "SessionReplyThread");
            t.setDaemon(true);
            t.start();
        }

        private void dispatchReplyResult(JSONObject result) {
            String json = result.toString()
                    .replace("\u2028", "\\u2028")
                    .replace("\u2029", "\\u2029");
            evalJs("window.__onReplyResult && window.__onReplyResult(" + json + ");");
        }

        @JavascriptInterface
        public void requestNotificationPermission() {
            runOnUiThread(() -> {
                if (Build.VERSION.SDK_INT >= 33
                        && checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED) {
                    requestPermissions(new String[]{Manifest.permission.POST_NOTIFICATIONS}, REQ_POST_NOTIFICATIONS);
                } else {
                    openNotificationChannelSettings();
                }
            });
        }

        @JavascriptInterface
        public void openNotificationChannelSettings() {
            runOnUiThread(() -> {
                try {
                    Intent intent = new Intent(Settings.ACTION_CHANNEL_NOTIFICATION_SETTINGS);
                    intent.putExtra(Settings.EXTRA_APP_PACKAGE, getPackageName());
                    intent.putExtra(Settings.EXTRA_CHANNEL_ID, MonitorService.CHANNEL_ALERT_ID);
                    startActivity(intent);
                } catch (Exception e) {
                    Intent fallback = new Intent(Settings.ACTION_APP_NOTIFICATION_SETTINGS);
                    fallback.putExtra(Settings.EXTRA_APP_PACKAGE, getPackageName());
                    startActivity(fallback);
                }
            });
        }

        @JavascriptInterface
        @SuppressLint("BatteryLife")
        public void requestIgnoreBatteryOptimization() {
            runOnUiThread(() -> {
                try {
                    Intent intent = new Intent(Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS);
                    intent.setData(Uri.parse("package:" + getPackageName()));
                    startActivity(intent);
                } catch (Exception e) {
                    Intent fallback = new Intent(Settings.ACTION_IGNORE_BATTERY_OPTIMIZATION_SETTINGS);
                    startActivity(fallback);
                }
            });
        }

        @JavascriptInterface
        public void copyToClipboard(String text) {
            runOnUiThread(() -> {
                ClipboardManager cm = (ClipboardManager) getSystemService(Context.CLIPBOARD_SERVICE);
                if (cm != null) {
                    cm.setPrimaryClip(ClipData.newPlainText("AI会话结论", text));
                    Toast.makeText(MainActivity.this, "结论已复制到剪贴板", Toast.LENGTH_SHORT).show();
                }
            });
        }

        @JavascriptInterface
        public void openExternalUrl(String url) {
            if (url == null) return;
            final String clean = url.trim();
            if (!clean.startsWith("https://")) return;
            runOnUiThread(() -> {
                try {
                    Intent intent = new Intent(Intent.ACTION_VIEW, Uri.parse(clean));
                    startActivity(intent);
                } catch (Exception e) {
                    Toast.makeText(MainActivity.this, "无法打开链接：" + e.getMessage(), Toast.LENGTH_SHORT).show();
                }
            });
        }

        @JavascriptInterface
        public void clearHistory() {
            store.clearHistory();
            runOnUiThread(() -> {
                Toast.makeText(MainActivity.this, "已清空本地完成记录", Toast.LENGTH_SHORT).show();
                pushStateToWeb();
            });
        }
    }
}
