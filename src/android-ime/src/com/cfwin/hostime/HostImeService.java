package com.cfwin.hostime;

import android.content.ClipData;
import android.content.ClipboardManager;
import android.content.res.Configuration;
import android.graphics.Point;
import android.hardware.display.DisplayManager;
import android.inputmethodservice.InputMethodService;
import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import android.util.Base64;
import android.util.Log;
import android.view.Display;
import android.view.KeyEvent;
import android.view.View;
import android.view.inputmethod.EditorInfo;
import android.view.inputmethod.InputConnection;

import java.io.BufferedReader;
import java.io.BufferedWriter;
import java.io.InputStreamReader;
import java.io.OutputStreamWriter;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.nio.charset.StandardCharsets;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

public class HostImeService extends InputMethodService {
    private static final String TAG = "HostImeBridge";
    private static final String HOST_IP = "10.0.2.2";
    private static final int HOST_PORT = 27183;
    private static final int MAX_CLIP_BYTES = 2 * 1024 * 1024;
    private static final long ECHO_GUARD_MS = 1000L;

    private final Handler mainHandler = new Handler(Looper.getMainLooper());
    private final ExecutorService sendExecutor = Executors.newSingleThreadExecutor(r -> {
        Thread t = new Thread(r, "HostImeBridgeSend");
        t.setDaemon(true);
        return t;
    });

    private volatile boolean running = false;
    private Thread netThread;
    private volatile BufferedWriter writer;
    private volatile Socket activeSocket;
    private volatile boolean inputActive = false;

    private ClipboardManager clipboardManager;
    private DisplayManager displayManager;
    private String lastSyncedClip = null;
    private long lastHostClipSetMs = 0L;
    private int lastReportedRotation = -1;
    private int lastReportedWidth = 0;
    private int lastReportedHeight = 0;

    private final ClipboardManager.OnPrimaryClipChangedListener clipChangedListener =
            this::onGuestClipboardChanged;

    private final DisplayManager.DisplayListener displayListener =
            new DisplayManager.DisplayListener() {
                @Override
                public void onDisplayAdded(int displayId) {
                    if (displayId == Display.DEFAULT_DISPLAY) {
                        reportDisplayRotation(false);
                    }
                }

                @Override
                public void onDisplayRemoved(int displayId) {}

                @Override
                public void onDisplayChanged(int displayId) {
                    if (displayId == Display.DEFAULT_DISPLAY) {
                        reportDisplayRotation(false);
                    }
                }
            };

    @Override
    public void onCreate() {
        super.onCreate();
        Log.i(TAG, "HostImeService created, connecting to " + HOST_IP + ":" + HOST_PORT);
        clipboardManager = (ClipboardManager) getSystemService(CLIPBOARD_SERVICE);
        if (clipboardManager != null) {
            try {
                clipboardManager.addPrimaryClipChangedListener(clipChangedListener);
                Log.i(TAG, "Registered Android ClipboardManager listener");
            } catch (Exception e) {
                Log.w(TAG, "Failed to register clipboard listener", e);
            }
        }
        displayManager = (DisplayManager) getSystemService(DISPLAY_SERVICE);
        if (displayManager != null) {
            try {
                displayManager.registerDisplayListener(displayListener, mainHandler);
                Log.i(TAG, "Registered Android DisplayManager rotation listener");
            } catch (Exception e) {
                Log.w(TAG, "Failed to register display listener", e);
            }
        }
        running = true;
        netThread = new Thread(this::connectionLoop, "HostImeBridgeNet");
        netThread.setDaemon(true);
        netThread.start();
    }

    @Override
    public void onDestroy() {
        running = false;
        if (clipboardManager != null) {
            try {
                clipboardManager.removePrimaryClipChangedListener(clipChangedListener);
            } catch (Exception ignored) {}
        }
        if (displayManager != null) {
            try {
                displayManager.unregisterDisplayListener(displayListener);
            } catch (Exception ignored) {}
        }
        closeSocket();
        sendExecutor.shutdownNow();
        super.onDestroy();
    }

    @Override
    public boolean onEvaluateInputViewShown() {
        // Keep physical PC keyboard workflow clean: never pop up an on-screen keyboard.
        return false;
    }

    @Override
    public View onCreateInputView() {
        View v = new View(this);
        v.setVisibility(View.GONE);
        return v;
    }

    @Override
    public void onStartInput(EditorInfo attribute, boolean restarting) {
        super.onStartInput(attribute, restarting);
        inputActive = (attribute != null && attribute.inputType != EditorInfo.TYPE_NULL);
        sendLine("FOCUS " + (inputActive ? "1" : "0"));
    }

    @Override
    public void onFinishInput() {
        super.onFinishInput();
        inputActive = false;
        sendLine("FOCUS 0");
    }

    @Override
    public void onConfigurationChanged(Configuration newConfig) {
        super.onConfigurationChanged(newConfig);
        reportDisplayRotation(false);
    }

    private void reportDisplayRotation(boolean force) {
        if (displayManager == null) return;
        try {
            Display display = displayManager.getDisplay(Display.DEFAULT_DISPLAY);
            if (display == null) return;
            int rot = display.getRotation() & 3;
            Point size = new Point();
            display.getRealSize(size);
            int w = Math.max(1, size.x);
            int h = Math.max(1, size.y);
            if (!force && rot == lastReportedRotation && w == lastReportedWidth && h == lastReportedHeight) {
                return;
            }
            lastReportedRotation = rot;
            lastReportedWidth = w;
            lastReportedHeight = h;
            sendLine("ROTATION " + rot + " " + w + " " + h);
            Log.i(TAG, "Reported guest display rotation -> host: rot=" + rot + " (" + w + "x" + h + ")");
        } catch (Exception e) {
            Log.w(TAG, "Failed querying display rotation", e);
        }
    }

    private void onGuestClipboardChanged() {
        if (clipboardManager == null) return;
        try {
            ClipData clip = clipboardManager.getPrimaryClip();
            if (clip == null || clip.getItemCount() == 0) {
                return;
            }
            ClipData.Item item = clip.getItemAt(0);
            if (item == null) return;
            CharSequence cs = item.coerceToText(this);
            if (cs == null) return;
            String text = cs.toString();
            if (text.isEmpty()) return;

            long now = SystemClock.elapsedRealtime();
            if (text.equals(lastSyncedClip)) {
                return;
            }
            if ((now - lastHostClipSetMs) < ECHO_GUARD_MS && text.equals(lastSyncedClip)) {
                return;
            }

            byte[] utf8 = text.getBytes(StandardCharsets.UTF_8);
            if (utf8.length > MAX_CLIP_BYTES) {
                Log.w(TAG, "Skipping oversized guest clipboard (" + utf8.length + " bytes)");
                return;
            }

            lastSyncedClip = text;
            String b64 = Base64.encodeToString(utf8, Base64.NO_WRAP);
            sendLine("CLIP " + b64);
            Log.i(TAG, "Synced guest clipboard -> host (" + text.length() + " chars)");
        } catch (Exception e) {
            Log.w(TAG, "Failed reading guest clipboard", e);
        }
    }

    private void applyHostClipboard(String text) {
        if (clipboardManager == null || text == null || text.isEmpty()) return;
        if (text.equals(lastSyncedClip)) return;
        lastSyncedClip = text;
        lastHostClipSetMs = SystemClock.elapsedRealtime();
        try {
            clipboardManager.setPrimaryClip(ClipData.newPlainText("Windows", text));
            Log.i(TAG, "Applied host clipboard -> guest (" + text.length() + " chars)");
        } catch (Exception e) {
            Log.w(TAG, "setPrimaryClip failed", e);
        }
    }

    private void closeSocket() {
        Socket s = activeSocket;
        activeSocket = null;
        writer = null;
        if (s != null) {
            try { s.close(); } catch (Exception ignored) {}
        }
    }

    private void sendLine(String line) {
        if (writer == null) return;
        try {
            sendExecutor.execute(() -> {
                try {
                    synchronized (HostImeService.this) {
                        if (writer != null) {
                            writer.write(line);
                            writer.write('\n');
                            writer.flush();
                        }
                    }
                } catch (Exception ignored) {}
            });
        } catch (Exception ignored) {}
    }

    private void connectionLoop() {
        while (running) {
            Socket sock = null;
            try {
                sock = new Socket();
                sock.setTcpNoDelay(true);
                sock.connect(new InetSocketAddress(HOST_IP, HOST_PORT), 2000);
                synchronized (HostImeService.this) {
                    activeSocket = sock;
                    writer = new BufferedWriter(new OutputStreamWriter(sock.getOutputStream(), StandardCharsets.UTF_8));
                }
                BufferedReader reader = new BufferedReader(new InputStreamReader(sock.getInputStream(), StandardCharsets.UTF_8));

                Log.i(TAG, "Connected to Windows Host IME + Clipboard + Rotation bridge");
                sendLine("HELLO HostImeBridge 1.2");
                sendLine("FOCUS " + (inputActive ? "1" : "0"));
                mainHandler.post(() -> reportDisplayRotation(true));

                String line;
                while (running && (line = reader.readLine()) != null) {
                    handleCommand(line);
                }
            } catch (Exception e) {
                // Host app may not be listening yet; retry quietly.
            } finally {
                closeSocket();
                if (sock != null) {
                    try { sock.close(); } catch (Exception ignored) {}
                }
            }
            try { Thread.sleep(1000); } catch (InterruptedException ignored) {}
        }
    }

    private void handleCommand(String line) {
        if (line.isEmpty()) return;
        if (line.equals("PING")) {
            sendLine("PONG");
            return;
        }
        int sp = line.indexOf(' ');
        String cmd = (sp > 0) ? line.substring(0, sp) : line;
        String arg = (sp > 0) ? line.substring(sp + 1) : "";

        // Clipboard commands work regardless of whether an EditText currently has InputConnection focus.
        if ("SET_CLIP".equals(cmd)) {
            try {
                byte[] raw = Base64.decode(arg, Base64.NO_WRAP);
                if (raw.length > 0 && raw.length <= MAX_CLIP_BYTES) {
                    String text = new String(raw, StandardCharsets.UTF_8);
                    mainHandler.post(() -> applyHostClipboard(text));
                }
            } catch (Exception e) {
                Log.w(TAG, "SET_CLIP decode failed", e);
            }
            return;
        }

        mainHandler.post(() -> {
            InputConnection ic = getCurrentInputConnection();
            if (ic == null) return;
            try {
                switch (cmd) {
                    case "COMMIT": {
                        String text = new String(Base64.decode(arg, Base64.NO_WRAP), StandardCharsets.UTF_8);
                        ic.commitText(text, 1);
                        break;
                    }
                    case "COMPOSE": {
                        String text = new String(Base64.decode(arg, Base64.NO_WRAP), StandardCharsets.UTF_8);
                        ic.setComposingText(text, 1);
                        break;
                    }
                    case "FINISH": {
                        ic.finishComposingText();
                        break;
                    }
                    case "BACKSPACE": {
                        CharSequence selected = ic.getSelectedText(0);
                        if (selected != null && selected.length() > 0) {
                            ic.commitText("", 1);
                        } else {
                            ic.deleteSurroundingText(1, 0);
                        }
                        break;
                    }
                    case "ENTER": {
                        EditorInfo ei = getCurrentInputEditorInfo();
                        int action = (ei != null) ? (ei.imeOptions & EditorInfo.IME_MASK_ACTION) : EditorInfo.IME_ACTION_NONE;
                        if (action != EditorInfo.IME_ACTION_NONE && action != EditorInfo.IME_ACTION_UNSPECIFIED
                                && (ei.inputType & EditorInfo.TYPE_TEXT_FLAG_MULTI_LINE) == 0) {
                            ic.performEditorAction(action);
                        } else {
                            sendDownUpKeyEvents(KeyEvent.KEYCODE_ENTER);
                        }
                        break;
                    }
                    default:
                        break;
                }
            } catch (Exception e) {
                Log.w(TAG, "Command failed: " + cmd, e);
            }
        });
    }
}
