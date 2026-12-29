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
import android.database.Cursor;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.graphics.Color;
import android.graphics.Insets;
import android.graphics.Matrix;
import android.media.ExifInterface;
import android.content.res.AssetFileDescriptor;
import android.net.ConnectivityManager;
import android.net.Network;
import android.net.NetworkCapabilities;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.os.PowerManager;
import android.provider.OpenableColumns;
import android.provider.Settings;
import android.util.Base64;
import android.util.LruCache;
import android.view.ViewGroup;
import android.view.WindowInsets;
import android.view.WindowInsetsController;
import android.webkit.JavascriptInterface;
import android.webkit.MimeTypeMap;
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
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.InputStream;
import java.io.InputStreamReader;
import java.io.OutputStream;
import java.net.HttpURLConnection;
import java.net.URL;
import java.net.URLEncoder;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.atomic.AtomicInteger;

/**
 * 主界面 Activity：原生 WebView 控制台 + JavaScript 原生桥接
 * - 启动时自动恢复监听服务（若用户此前已开启）
 * - 点击系统弹窗通知时直接跳转到该条会话的完整结论详情
 */
public final class MainActivity extends Activity implements MonitorService.StateListener {

    private static final int REQ_POST_NOTIFICATIONS = 3001;
    private static final int REQ_PICK_IMAGE = 3002;
    private static final int REQ_PICK_FILE = 3003;
    private static final int MAX_IMAGE_UPLOAD_EDGE = 1600;
    private static final int IMAGE_UPLOAD_JPEG_QUALITY = 82;
    private static final int MAX_ATTACHMENTS_PER_REPLY = 20;

    private static final class LocalPickedAttachment {
        final String localId;
        final Uri uri;
        final String name;
        final String mime;
        final long size;
        final boolean isImage;
        final String thumbDataUrl;

        LocalPickedAttachment(String localId, Uri uri, String name, String mime, long size, boolean isImage, String thumbDataUrl) {
            this.localId = localId;
            this.uri = uri;
            this.name = name;
            this.mime = mime;
            this.size = size;
            this.isImage = isImage;
            this.thumbDataUrl = thumbDataUrl;
        }
    }

    private WebView webView;
    private SessionStore store;
    private boolean pageReady = false;
    private String pendingOpenEventId = null;
    private final LruCache<String, String> mediaDataUrlCache = new LruCache<>(36);
    private final Map<String, LocalPickedAttachment> pendingLocalAttachments = new ConcurrentHashMap<>();
    private final AtomicInteger localAttachmentSeq = new AtomicInteger(1);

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

    @Override
    protected void onActivityResult(int requestCode, int resultCode, Intent data) {
        super.onActivityResult(requestCode, resultCode, data);
        if ((requestCode != REQ_PICK_IMAGE && requestCode != REQ_PICK_FILE) || resultCode != RESULT_OK || data == null) {
            return;
        }
        final List<Uri> pickedUris = new ArrayList<>();
        ClipData clip = data.getClipData();
        if (clip != null && clip.getItemCount() > 0) {
            for (int i = 0; i < clip.getItemCount(); i++) {
                Uri u = clip.getItemAt(i).getUri();
                if (u != null) pickedUris.add(u);
            }
        } else if (data.getData() != null) {
            pickedUris.add(data.getData());
        }
        if (pickedUris.isEmpty()) return;

        final boolean forceImageHint = (requestCode == REQ_PICK_IMAGE);
        Thread t = new Thread(() -> {
            JSONArray outArr = new JSONArray();
            for (Uri uri : pickedUris) {
                try {
                    LocalPickedAttachment item = inspectPickedUri(uri, forceImageHint);
                    if (item == null) continue;
                    pendingLocalAttachments.put(item.localId, item);
                    JSONObject obj = new JSONObject();
                    obj.put("localId", item.localId);
                    obj.put("name", item.name);
                    obj.put("mime", item.mime);
                    obj.put("size", item.size);
                    obj.put("isImage", item.isImage);
                    obj.put("thumbDataUrl", item.thumbDataUrl != null ? item.thumbDataUrl : "");
                    outArr.put(obj);
                } catch (Exception ignored) {
                }
            }
            if (outArr.length() == 0) return;
            JSONObject payload = new JSONObject();
            try {
                payload.put("ok", true);
                payload.put("items", outArr);
            } catch (Exception ignored) {
            }
            String json = payload.toString()
                    .replace("\u2028", "\\u2028")
                    .replace("\u2029", "\\u2029");
            evalJs("window.__onAttachmentsPicked && window.__onAttachmentsPicked(" + json + ");");
        }, "InspectPickedAttachments");
        t.setDaemon(true);
        t.start();
    }

    private LocalPickedAttachment inspectPickedUri(Uri uri, boolean forceImageHint) {
        String name = "";
        long size = -1;
        try (Cursor cursor = getContentResolver().query(uri, new String[]{OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE}, null, null, null)) {
            if (cursor != null && cursor.moveToFirst()) {
                int nameIdx = cursor.getColumnIndex(OpenableColumns.DISPLAY_NAME);
                if (nameIdx >= 0) name = cursor.getString(nameIdx);
                int sizeIdx = cursor.getColumnIndex(OpenableColumns.SIZE);
                if (sizeIdx >= 0 && !cursor.isNull(sizeIdx)) size = cursor.getLong(sizeIdx);
            }
        } catch (Exception ignored) {
        }

        if (size <= 0) {
            try (AssetFileDescriptor afd = getContentResolver().openAssetFileDescriptor(uri, "r")) {
                if (afd != null && afd.getLength() > 0) size = afd.getLength();
            } catch (Exception ignored) {
            }
        }

        String mime = null;
        try {
            mime = getContentResolver().getType(uri);
        } catch (Exception ignored) {
        }
        if (name == null || name.trim().isEmpty()) {
            String lastSeg = uri.getLastPathSegment();
            if (lastSeg != null && !lastSeg.trim().isEmpty()) {
                int slash = lastSeg.lastIndexOf('/');
                name = slash >= 0 ? lastSeg.substring(slash + 1) : lastSeg;
            }
        }
        if (name == null || name.trim().isEmpty()) {
            String ext = (mime != null) ? MimeTypeMap.getSingleton().getExtensionFromMimeType(mime) : null;
            name = (forceImageHint ? "photo" : "file") + "_" + (System.currentTimeMillis() % 100000) + (ext != null ? "." + ext : ".bin");
        }
        name = name.trim();

        if (mime == null || mime.trim().isEmpty()) {
            String lower = name.toLowerCase(Locale.US);
            int dot = lower.lastIndexOf('.');
            if (dot >= 0 && dot < lower.length() - 1) {
                String guess = MimeTypeMap.getSingleton().getMimeTypeFromExtension(lower.substring(dot + 1));
                if (guess != null) mime = guess;
            }
        }
        if (mime == null || mime.trim().isEmpty()) {
            mime = forceImageHint ? "image/jpeg" : "application/octet-stream";
        }
        mime = mime.split(";")[0].trim();

        boolean isImage = isRasterImageFile(name, mime, forceImageHint);
        String thumb = isImage ? buildTinyThumbnailDataUrl(uri) : "";
        String localId = "loc_" + localAttachmentSeq.getAndIncrement() + "_" + (System.currentTimeMillis() % 10000);
        return new LocalPickedAttachment(localId, uri, name, mime, Math.max(0, size), isImage, thumb);
    }

    private static boolean isRasterImageFile(String name, String mime, boolean forceImageHint) {
        String m = mime != null ? mime.toLowerCase(Locale.US) : "";
        if (m.startsWith("image/") && !m.contains("svg")) return true;
        String lower = name != null ? name.toLowerCase(Locale.US) : "";
        if (lower.endsWith(".png") || lower.endsWith(".jpg") || lower.endsWith(".jpeg")
                || lower.endsWith(".webp") || lower.endsWith(".gif") || lower.endsWith(".bmp")
                || lower.endsWith(".heic") || lower.endsWith(".heif")) {
            return true;
        }
        return forceImageHint && m.isEmpty();
    }

    private int readExifRotationDegrees(Uri uri) {
        try (InputStream is = getContentResolver().openInputStream(uri)) {
            if (is == null) return 0;
            ExifInterface exif = new ExifInterface(is);
            int ori = exif.getAttributeInt(ExifInterface.TAG_ORIENTATION, ExifInterface.ORIENTATION_NORMAL);
            if (ori == ExifInterface.ORIENTATION_ROTATE_90) return 90;
            if (ori == ExifInterface.ORIENTATION_ROTATE_180) return 180;
            if (ori == ExifInterface.ORIENTATION_ROTATE_270) return 270;
        } catch (Exception ignored) {
        }
        return 0;
    }

    private Bitmap decodeSampledBitmap(Uri uri, int maxEdgePx) {
        try {
            BitmapFactory.Options bounds = new BitmapFactory.Options();
            bounds.inJustDecodeBounds = true;
            try (InputStream is = getContentResolver().openInputStream(uri)) {
                if (is == null) return null;
                BitmapFactory.decodeStream(is, null, bounds);
            }
            if (bounds.outWidth <= 0 || bounds.outHeight <= 0) return null;

            int sample = 1;
            int maxDim = Math.max(bounds.outWidth, bounds.outHeight);
            while ((maxDim / (sample * 2)) >= maxEdgePx) {
                sample *= 2;
            }

            BitmapFactory.Options opts = new BitmapFactory.Options();
            opts.inSampleSize = sample;
            opts.inPreferredConfig = Bitmap.Config.ARGB_8888;
            Bitmap bmp;
            try (InputStream is = getContentResolver().openInputStream(uri)) {
                if (is == null) return null;
                bmp = BitmapFactory.decodeStream(is, null, opts);
            }
            if (bmp == null) return null;

            int deg = readExifRotationDegrees(uri);
            int curMax = Math.max(bmp.getWidth(), bmp.getHeight());
            float scale = curMax > maxEdgePx ? ((float) maxEdgePx / curMax) : 1.0f;
            if (deg != 0 || scale < 0.99f) {
                Matrix matrix = new Matrix();
                if (scale < 0.99f) matrix.postScale(scale, scale);
                if (deg != 0) matrix.postRotate(deg);
                Bitmap transformed = Bitmap.createBitmap(bmp, 0, 0, bmp.getWidth(), bmp.getHeight(), matrix, true);
                if (transformed != bmp) bmp.recycle();
                return transformed;
            }
            return bmp;
        } catch (Exception e) {
            return null;
        }
    }

    private String buildTinyThumbnailDataUrl(Uri uri) {
        Bitmap bmp = decodeSampledBitmap(uri, 160);
        if (bmp == null) return "";
        try {
            ByteArrayOutputStream baos = new ByteArrayOutputStream();
            bmp.compress(Bitmap.CompressFormat.JPEG, 72, baos);
            String b64 = Base64.encodeToString(baos.toByteArray(), Base64.NO_WRAP);
            return "data:image/jpeg;base64," + b64;
        } catch (Exception e) {
            return "";
        } finally {
            bmp.recycle();
        }
    }

    private File maybePrepareCompressedImageFile(LocalPickedAttachment item) {
        if (!item.isImage) return null;
        String lowerMime = item.mime != null ? item.mime.toLowerCase(Locale.US) : "";
        if ("image/gif".equals(lowerMime)) return null; // 保留 GIF 动图原字节

        try {
            BitmapFactory.Options bounds = new BitmapFactory.Options();
            bounds.inJustDecodeBounds = true;
            try (InputStream is = getContentResolver().openInputStream(item.uri)) {
                if (is == null) return null;
                BitmapFactory.decodeStream(is, null, bounds);
            }
            if (bounds.outWidth <= 0 || bounds.outHeight <= 0) return null;

            int maxEdge = Math.max(bounds.outWidth, bounds.outHeight);
            int rot = readExifRotationDegrees(item.uri);
            boolean isSpecialFmt = lowerMime.contains("heic") || lowerMime.contains("heif") || lowerMime.contains("bmp");
            boolean needCompress = isSpecialFmt || rot != 0 || maxEdge > MAX_IMAGE_UPLOAD_EDGE || item.size > 480 * 1024;
            if (!needCompress) return null;

            Bitmap bmp = decodeSampledBitmap(item.uri, MAX_IMAGE_UPLOAD_EDGE);
            if (bmp == null) return null;
            File tmp = new File(getCacheDir(), "upload_img_" + System.currentTimeMillis() + "_" + localAttachmentSeq.getAndIncrement() + ".jpg");
            try (FileOutputStream fos = new FileOutputStream(tmp)) {
                bmp.compress(Bitmap.CompressFormat.JPEG, IMAGE_UPLOAD_JPEG_QUALITY, fos);
                fos.flush();
            } finally {
                bmp.recycle();
            }
            if (tmp.length() > 0) return tmp;
            tmp.delete();
        } catch (Exception ignored) {
        }
        return null;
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
            env.put("appVersion", "2.7.0");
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
        public void pickAttachment(String kind) {
            final boolean isImg = "image".equalsIgnoreCase(kind);
            runOnUiThread(() -> {
                try {
                    Intent intent;
                    if (isImg) {
                        intent = new Intent(Intent.ACTION_GET_CONTENT);
                        intent.setType("image/*");
                        intent.addCategory(Intent.CATEGORY_OPENABLE);
                        intent.putExtra(Intent.EXTRA_ALLOW_MULTIPLE, true);
                        startActivityForResult(Intent.createChooser(intent, "选择图片"), REQ_PICK_IMAGE);
                    } else {
                        intent = new Intent(Intent.ACTION_OPEN_DOCUMENT);
                        intent.setType("*/*");
                        intent.addCategory(Intent.CATEGORY_OPENABLE);
                        intent.putExtra(Intent.EXTRA_ALLOW_MULTIPLE, true);
                        startActivityForResult(intent, REQ_PICK_FILE);
                    }
                } catch (Exception e) {
                    Toast.makeText(MainActivity.this, "无法打开系统选择器：" + e.getMessage(), Toast.LENGTH_SHORT).show();
                }
            });
        }

        @JavascriptInterface
        public void removePickedAttachment(String localId) {
            if (localId != null && !localId.isEmpty()) {
                pendingLocalAttachments.remove(localId);
            }
        }

        @JavascriptInterface
        public void clearPickedAttachments() {
            pendingLocalAttachments.clear();
        }

        @JavascriptInterface
        public void sendSessionReply(String requestId, String source, String sessionId, String sessionName, String message) {
            sendSessionReplyFull(requestId, source, sessionId, sessionName, message, "[]", false);
        }

        @JavascriptInterface
        public void sendSessionReplyWithAttachments(
                String requestId,
                String source,
                String sessionId,
                String sessionName,
                String message,
                String attachmentIdsJson) {
            sendSessionReplyFull(requestId, source, sessionId, sessionName, message, attachmentIdsJson, false);
        }

        @JavascriptInterface
        public void sendSessionReplyFull(
                String requestId,
                String source,
                String sessionId,
                String sessionName,
                String message,
                String attachmentIdsJson,
                boolean steer) {
            Thread t = new Thread(() -> {
                JSONObject result = new JSONObject();
                try {
                    result.put("requestId", requestId != null ? requestId : "");
                    result.put("source", source != null ? source : "");
                    result.put("sessionId", sessionId != null ? sessionId : "");

                    boolean isCloud = "cloud".equals(store.getRouteMode());
                    String baseUrl;
                    String secret;
                    if (isCloud) {
                        if (!store.hasCloudConfig()) {
                            result.put("ok", false);
                            result.put("error", "请先填写自建云中继地址与云配对码并连接");
                            dispatchReplyResult(result);
                            return;
                        }
                        baseUrl = store.getCloudUrl();
                        secret = store.getCloudToken();
                    } else {
                        if (!store.hasLanConfig()) {
                            result.put("ok", false);
                            result.put("error", "请先扫描局域网电脑并连接");
                            dispatchReplyResult(result);
                            return;
                        }
                        baseUrl = "http://" + store.getLanHost() + ":" + store.getLanPort();
                        secret = store.getLanPin();
                    }

                    List<LocalPickedAttachment> toUpload = new ArrayList<>();
                    if (attachmentIdsJson != null && !attachmentIdsJson.trim().isEmpty()) {
                        try {
                            JSONArray idArr = new JSONArray(attachmentIdsJson);
                            for (int i = 0; i < idArr.length() && toUpload.size() < MAX_ATTACHMENTS_PER_REPLY; i++) {
                                String lid = idArr.optString(i, "").trim();
                                LocalPickedAttachment item = pendingLocalAttachments.get(lid);
                                if (item != null) toUpload.add(item);
                            }
                        } catch (Exception ignored) {
                        }
                    }

                    JSONArray uploadedAttachments = new JSONArray();
                    for (int idx = 0; idx < toUpload.size(); idx++) {
                        LocalPickedAttachment item = toUpload.get(idx);
                        dispatchReplyProgress(requestId, "uploading", idx + 1, toUpload.size(), item.name, 0, "");
                        JSONObject upRes = streamUploadSingleAttachment(baseUrl, secret, item, requestId, idx + 1, toUpload.size());
                        if (!upRes.optBoolean("ok", false)) {
                            result.put("ok", false);
                            result.put("statusCode", upRes.optInt("statusCode", 502));
                            result.put("error", upRes.optString("error", "上传附件「" + item.name + "」失败"));
                            dispatchReplyResult(result);
                            return;
                        }
                        JSONObject attObj = upRes.optJSONObject("attachment");
                        if (attObj != null) uploadedAttachments.put(attObj);
                    }

                    if (uploadedAttachments.length() > 0) {
                        dispatchReplyProgress(
                                requestId,
                                "delivering",
                                toUpload.size(),
                                toUpload.size(),
                                "",
                                100,
                                isCloud ? "附件已上传云中继，正在同步到您的电脑…" : "附件已送达电脑，正在投递会话…"
                        );
                    }

                    JSONObject bodyObj = new JSONObject();
                    bodyObj.put("source", source != null ? source : "");
                    bodyObj.put("sessionId", sessionId != null ? sessionId : "");
                    bodyObj.put("sessionName", sessionName != null ? sessionName : "");
                    bodyObj.put("message", message != null ? message : "");
                    if (steer) {
                        bodyObj.put("steer", true);
                    }
                    if (uploadedAttachments.length() > 0) {
                        bodyObj.put("attachments", uploadedAttachments);
                    }

                    String targetUrl = baseUrl + "/api/reply";
                    HttpURLConnection conn = null;
                    try {
                        conn = (HttpURLConnection) new URL(targetUrl).openConnection();
                        conn.setRequestMethod("POST");
                        conn.setConnectTimeout(10000);
                        conn.setReadTimeout(uploadedAttachments.length() > 0 ? 190000 : 28000);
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
                        String respText = readStreamUtf8(is);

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
                        if (ok) {
                            for (LocalPickedAttachment item : toUpload) {
                                pendingLocalAttachments.remove(item.localId);
                            }
                        } else if (result.optString("error", "").isEmpty()) {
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

        private JSONObject streamUploadSingleAttachment(
                String baseUrl,
                String secret,
                LocalPickedAttachment item,
                String requestId,
                int index,
                int totalCount) {
            JSONObject out = new JSONObject();
            File tempCompressed = null;
            HttpURLConnection conn = null;
            try {
                tempCompressed = maybePrepareCompressedImageFile(item);
                String sendName = item.name;
                String sendMime = item.mime;
                long contentLen = -1;

                if (tempCompressed != null && tempCompressed.exists()) {
                    contentLen = tempCompressed.length();
                    sendMime = "image/jpeg";
                    String lower = sendName.toLowerCase(Locale.US);
                    if (!lower.endsWith(".jpg") && !lower.endsWith(".jpeg")) {
                        int dot = sendName.lastIndexOf('.');
                        sendName = (dot > 0 ? sendName.substring(0, dot) : sendName) + ".jpg";
                    }
                } else {
                    if (item.size > 0) {
                        contentLen = item.size;
                    } else {
                        try (AssetFileDescriptor afd = getContentResolver().openAssetFileDescriptor(item.uri, "r")) {
                            if (afd != null && afd.getLength() > 0) contentLen = afd.getLength();
                        } catch (Exception ignored) {
                        }
                    }
                }

                String urlStr = baseUrl + "/api/upload?name="
                        + URLEncoder.encode(sendName, "UTF-8")
                        + "&mime=" + URLEncoder.encode(sendMime, "UTF-8");

                conn = (HttpURLConnection) new URL(urlStr).openConnection();
                conn.setRequestMethod("POST");
                conn.setConnectTimeout(15000);
                conn.setReadTimeout(120000);
                conn.setDoOutput(true);
                conn.setUseCaches(false);
                conn.setRequestProperty("Content-Type", sendMime);
                conn.setRequestProperty("X-File-Name", URLEncoder.encode(sendName, "UTF-8"));
                conn.setRequestProperty("X-File-Mime", sendMime);
                if (!secret.isEmpty()) {
                    conn.setRequestProperty("X-Monitor-Pin", secret);
                    conn.setRequestProperty("X-Relay-Token", secret);
                }

                // 真流式上传：64 KB 固定缓冲区直传，大文件零 OOM、无单文件上限
                if (contentLen > 0) {
                    conn.setFixedLengthStreamingMode(contentLen);
                } else {
                    conn.setChunkedStreamingMode(65536);
                }

                InputStream sourceStream = tempCompressed != null
                        ? new FileInputStream(tempCompressed)
                        : getContentResolver().openInputStream(item.uri);
                if (sourceStream == null) {
                    out.put("ok", false);
                    out.put("error", "无法读取本地附件「" + item.name + "」");
                    return out;
                }

                long sentBytes = 0;
                long lastProgressTs = 0;
                int lastPct = -1;
                byte[] buf = new byte[65536];
                try (InputStream in = sourceStream; OutputStream os = conn.getOutputStream()) {
                    int n;
                    while ((n = in.read(buf)) > 0) {
                        os.write(buf, 0, n);
                        sentBytes += n;
                        long now = System.currentTimeMillis();
                        int pct = contentLen > 0 ? (int) Math.min(99, (sentBytes * 100L) / contentLen) : -1;
                        if (now - lastProgressTs >= 250 || (pct >= 0 && pct >= lastPct + 5)) {
                            lastProgressTs = now;
                            lastPct = pct;
                            dispatchReplyProgress(requestId, "uploading", index, totalCount, item.name, pct, "");
                        }
                    }
                    os.flush();
                }

                int code = conn.getResponseCode();
                InputStream respStream = (code >= 200 && code < 300) ? conn.getInputStream() : conn.getErrorStream();
                String respText = readStreamUtf8(respStream);

                JSONObject respJson = null;
                if (!respText.isEmpty()) {
                    try {
                        respJson = new JSONObject(respText);
                    } catch (Exception ignored) {
                    }
                }
                if (code >= 200 && code < 300 && respJson != null && respJson.optBoolean("ok", false)) {
                    return respJson;
                }

                out.put("ok", false);
                out.put("statusCode", code);
                String err = respJson != null ? respJson.optString("error", "") : "";
                if (err.isEmpty()) {
                    if (code == 404) {
                        err = "服务端版本偏旧暂不支持附件上传，请更新电脑端（v2.7.0+）与云中继（v2.5.0+）";
                    } else if (code == 401) {
                        err = "配对码校验失败（HTTP 401）";
                    } else if (code == 429) {
                        err = "云服务器本月流量已达上限（HTTP 429）";
                    } else {
                        err = "上传附件「" + item.name + "」失败（HTTP " + code + "）";
                    }
                }
                out.put("error", err);
                return out;
            } catch (Exception e) {
                try {
                    out.put("ok", false);
                    out.put("error", "上传附件「" + item.name + "」失败：" + e.getMessage());
                } catch (Exception ignored) {
                }
                return out;
            } finally {
                if (conn != null) conn.disconnect();
                if (tempCompressed != null && tempCompressed.exists()) {
                    //noinspection ResultOfMethodCallIgnored
                    tempCompressed.delete();
                }
            }
        }

        private String readStreamUtf8(InputStream is) {
            if (is == null) return "";
            StringBuilder sb = new StringBuilder();
            try (BufferedReader br = new BufferedReader(new InputStreamReader(is, StandardCharsets.UTF_8))) {
                String line;
                while ((line = br.readLine()) != null) {
                    sb.append(line);
                }
            } catch (Exception ignored) {
            }
            return sb.toString().trim();
        }

        private void dispatchReplyProgress(
                String requestId,
                String stage,
                int index,
                int total,
                String fileName,
                int percent,
                String message) {
            JSONObject obj = new JSONObject();
            try {
                obj.put("requestId", requestId != null ? requestId : "");
                obj.put("stage", stage);
                obj.put("index", index);
                obj.put("total", total);
                obj.put("name", fileName != null ? fileName : "");
                obj.put("percent", percent);
                obj.put("message", message != null ? message : "");
            } catch (Exception ignored) {
            }
            String json = obj.toString()
                    .replace("\u2028", "\\u2028")
                    .replace("\u2029", "\\u2029");
            evalJs("window.__onReplyProgress && window.__onReplyProgress(" + json + ");");
        }

        @JavascriptInterface
        public void controlSession(String requestId, String source, String sessionId, String sessionName, String action) {
            Thread t = new Thread(() -> {
                JSONObject result = new JSONObject();
                try {
                    result.put("requestId", requestId != null ? requestId : "");
                    result.put("source", source != null ? source : "");
                    result.put("sessionId", sessionId != null ? sessionId : "");
                    result.put("action", action != null ? action : "");

                    String[] ep = resolveActiveEndpoint();
                    if (ep == null) {
                        result.put("ok", false);
                        result.put("error", "尚未配置或连接到电脑端服务");
                        dispatchJsonCallback("__onSessionControlResult", requestId, result);
                        return;
                    }

                    JSONObject bodyObj = new JSONObject();
                    bodyObj.put("source", source != null ? source : "");
                    bodyObj.put("sessionId", sessionId != null ? sessionId : "");
                    bodyObj.put("sessionName", sessionName != null ? sessionName : "");
                    bodyObj.put("action", action != null ? action : "stop");

                    HttpURLConnection conn = null;
                    try {
                        conn = (HttpURLConnection) new URL(ep[0] + "/api/session/control").openConnection();
                        conn.setRequestMethod("POST");
                        conn.setConnectTimeout(10000);
                        conn.setReadTimeout(28000);
                        conn.setDoOutput(true);
                        conn.setRequestProperty("Content-Type", "application/json; charset=utf-8");
                        if (!ep[1].isEmpty()) {
                            conn.setRequestProperty("X-Monitor-Pin", ep[1]);
                            conn.setRequestProperty("X-Relay-Token", ep[1]);
                        }
                        try (OutputStream os = conn.getOutputStream()) {
                            os.write(bodyObj.toString().getBytes(StandardCharsets.UTF_8));
                        }

                        int code = conn.getResponseCode();
                        InputStream is = (code >= 200 && code < 300) ? conn.getInputStream() : conn.getErrorStream();
                        String respText = readStreamUtf8(is);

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
                            result.put("status", respJson.optString("status", ""));
                            result.put("message", respJson.optString("message", ""));
                            result.put("error", respJson.optString("error", ""));
                        }
                        if (!ok && result.optString("error", "").isEmpty()) {
                            if (code == 404) {
                                result.put("error", "当前服务端暂不支持停止控制，请升级电脑端（v2.8.0+）与云中继（v2.6.0+）");
                            } else if (code == 401) {
                                result.put("error", "配对码校验失败（HTTP 401）");
                            } else {
                                result.put("error", "控制指令失败（HTTP " + code + "）");
                            }
                        }
                    } finally {
                        if (conn != null) conn.disconnect();
                    }
                } catch (Exception e) {
                    try {
                        result.put("ok", false);
                        result.put("error", "控制请求失败：" + e.getMessage());
                    } catch (Exception ignored) {
                    }
                }
                dispatchJsonCallback("__onSessionControlResult", requestId, result);
            }, "SessionControlThread");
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
