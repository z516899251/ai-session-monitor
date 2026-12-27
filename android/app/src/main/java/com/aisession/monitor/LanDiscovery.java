package com.aisession.monitor;

import android.content.Context;
import android.net.wifi.WifiManager;

import org.json.JSONArray;
import org.json.JSONObject;

import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.Inet4Address;
import java.net.InetAddress;
import java.net.InterfaceAddress;
import java.net.NetworkInterface;
import java.net.SocketTimeoutException;
import java.nio.charset.StandardCharsets;
import java.util.Enumeration;
import java.util.LinkedHashMap;
import java.util.Map;

/**
 * 局域网 UDP 自动发现（默认端口 18766）
 * 向 255.255.255.255 与当前 Wi-Fi 子网广播地址发送发现请求，1~2 秒内列出局域网内运行中的电脑端服务。
 */
public final class LanDiscovery {

    private static final int DISCOVERY_PORT = 18766;
    private static final String PROBE_PAYLOAD = "AISESSION_DISCOVER_V1";

    private LanDiscovery() {
    }

    public static JSONArray discover(Context context, int timeoutMs) {
        JSONArray results = new JSONArray();
        Map<String, JSONObject> uniqueHosts = new LinkedHashMap<>();
        WifiManager.MulticastLock multicastLock = null;
        DatagramSocket socket = null;

        try {
            WifiManager wifi = (WifiManager) context.getApplicationContext().getSystemService(Context.WIFI_SERVICE);
            if (wifi != null) {
                multicastLock = wifi.createMulticastLock("AISessionDiscoveryLock");
                multicastLock.setReferenceCounted(true);
                multicastLock.acquire();
            }

            socket = new DatagramSocket();
            socket.setBroadcast(true);
            socket.setSoTimeout(400);

            byte[] sendBuf = PROBE_PAYLOAD.getBytes(StandardCharsets.UTF_8);

            // 1. 通用局域网广播
            try {
                InetAddress globalBroadcast = InetAddress.getByName("255.255.255.255");
                socket.send(new DatagramPacket(sendBuf, sendBuf.length, globalBroadcast, DISCOVERY_PORT));
            } catch (Exception ignored) {
            }

            // 2. 遍历所有活动 IPv4 网卡的子网定向广播地址（兼容部分屏蔽全局广播的路由器）
            try {
                Enumeration<NetworkInterface> ifaces = NetworkInterface.getNetworkInterfaces();
                while (ifaces != null && ifaces.hasMoreElements()) {
                    NetworkInterface nif = ifaces.nextElement();
                    if (!nif.isUp() || nif.isLoopback()) continue;
                    for (InterfaceAddress ifAddr : nif.getInterfaceAddresses()) {
                        InetAddress addr = ifAddr.getAddress();
                        InetAddress bcast = ifAddr.getBroadcast();
                        if (addr instanceof Inet4Address && bcast != null) {
                            try {
                                socket.send(new DatagramPacket(sendBuf, sendBuf.length, bcast, DISCOVERY_PORT));
                            } catch (Exception ignored) {
                            }
                        }
                    }
                }
            } catch (Exception ignored) {
            }

            // 3. 持续收集回包直至超时
            long deadline = System.currentTimeMillis() + Math.max(1000, timeoutMs);
            byte[] recvBuf = new byte[4096];
            while (System.currentTimeMillis() < deadline) {
                DatagramPacket packet = new DatagramPacket(recvBuf, recvBuf.length);
                try {
                    socket.receive(packet);
                    String text = new String(packet.getData(), 0, packet.getLength(), StandardCharsets.UTF_8).trim();
                    JSONObject obj = new JSONObject(text);
                    if (!"AISESSION_MONITOR_V1".equals(obj.optString("magic", ""))) {
                        continue;
                    }
                    String senderIp = packet.getAddress() != null ? packet.getAddress().getHostAddress() : "";
                    String primaryIp = obj.optString("primaryIp", "");
                    if (senderIp != null && !senderIp.isEmpty()) {
                        // 优先采用实际收到回包的源 IP，保证手机肯定能直达该网卡
                        primaryIp = senderIp;
                    }
                    int port = obj.optInt("port", 18765);
                    String key = primaryIp + ":" + port;
                    obj.put("primaryIp", primaryIp);
                    obj.put("port", port);
                    uniqueHosts.put(key, obj);
                } catch (SocketTimeoutException ignored) {
                    // 继续等待直至总超时
                } catch (Exception ignored) {
                }
            }

            for (JSONObject item : uniqueHosts.values()) {
                results.put(item);
            }
        } catch (Exception ignored) {
        } finally {
            if (socket != null) {
                try {
                    socket.close();
                } catch (Exception ignored) {
                }
            }
            if (multicastLock != null && multicastLock.isHeld()) {
                try {
                    multicastLock.release();
                } catch (Exception ignored) {
                }
            }
        }

        return results;
    }
}
