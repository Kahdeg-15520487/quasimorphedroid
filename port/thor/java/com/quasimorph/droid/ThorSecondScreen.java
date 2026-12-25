package com.quasimorph.droid;

import android.app.Activity;
import android.app.Application;
import android.app.Presentation;
import android.content.Context;
import android.graphics.Bitmap;
import android.graphics.Canvas;
import android.graphics.Color;
import android.graphics.Paint;
import android.graphics.PixelFormat;
import android.graphics.Rect;
import android.graphics.drawable.ColorDrawable;
import android.hardware.display.DisplayManager;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.util.Log;
import android.view.Display;
import android.view.MotionEvent;
import android.view.View;
import android.view.Window;
import android.view.WindowManager;

import java.nio.ByteBuffer;

/**
 * AYN Thor bottom-screen presentation for the Quasimorph companion.
 *
 * The image itself is rendered by Unity from the game's own UGUI prefabs (HealthMonitorWindow,
 * MinimapScreen, ManageRaidScreen) and pushed here as raw RGBA frames. This class only owns an
 * unfocusable, view-only Android Presentation on the first secondary display and draws the latest
 * bitmap scaled to fill it.
 */
public final class ThorSecondScreen {
    private static final String TAG = "QuasimorphThor";

    private static Activity activity;
    private static DisplayManager displayManager;
    private static Handler mainHandler;
    private static boolean enabled;
    private static volatile int secondaryCount;
    private static volatile Presentation presentation;
    private static volatile CompanionView view;
    private static boolean listenerRegistered;
    private static boolean lifecycleRegistered;
    private static volatile boolean activityStopped;
    private static boolean showFailureLogged;
    private static long lastShowErrorAt;
    private static volatile boolean tapQueued;

    private ThorSecondScreen() {}

    public static void init(final Activity a) {
        if (a == null) return;
        activity = a;
        activityStopped = false;
        if (mainHandler == null) mainHandler = new Handler(Looper.getMainLooper());
        a.runOnUiThread(new Runnable() {
            @Override public void run() {
                try {
                    if (displayManager == null)
                        displayManager = (DisplayManager) a.getSystemService(Context.DISPLAY_SERVICE);
                    if (!listenerRegistered && displayManager != null) {
                        listenerRegistered = true;
                        displayManager.registerDisplayListener(new DisplayManager.DisplayListener() {
                            @Override public void onDisplayAdded(int displayId) { postResync(); }
                            @Override public void onDisplayRemoved(int displayId) { postResync(); }
                            @Override public void onDisplayChanged(int displayId) { postResync(); }
                        }, mainHandler);
                    }
                    if (!lifecycleRegistered && a.getApplication() != null) {
                        try {
                            a.getApplication().registerActivityLifecycleCallbacks(new Application.ActivityLifecycleCallbacks() {
                                @Override public void onActivityCreated(Activity act, Bundle savedInstanceState) {}
                                @Override public void onActivityStarted(Activity act) {
                                    if (act == activity) {
                                        activityStopped = false;
                                        lastShowErrorAt = 0;
                                        postResync();
                                    }
                                }
                                @Override public void onActivityResumed(Activity act) {}
                                @Override public void onActivityPaused(Activity act) {}
                                @Override public void onActivityStopped(Activity act) {
                                    if (act == activity) {
                                        activityStopped = true;
                                        dismissPresentation();
                                    }
                                }
                                @Override public void onActivitySaveInstanceState(Activity act, Bundle outState) {}
                                @Override public void onActivityDestroyed(Activity act) {
                                    if (act == activity) {
                                        activityStopped = true;
                                        dismissPresentation();
                                    }
                                }
                            });
                            lifecycleRegistered = true;
                        } catch (Throwable t) { Log.w(TAG, "lifecycle register failed", t); }
                    }
                    resyncOnUiThread();
                } catch (Throwable t) { Log.w(TAG, "init failed", t); }
            }
        });
    }

    public static int getSecondaryDisplayCount() {
        return secondaryCount;
    }

    /** True while the companion Presentation is open on the secondary display. */
    public static boolean isShown() {
        Presentation p = presentation;
        CompanionView v = view;
        if (p == null || v == null) return false;
        try { return p.isShowing(); } catch (Throwable t) { return false; }
    }

    /** True while the game activity is stopped (backgrounded); the Presentation is dismissed then. */
    public static boolean isStopped() {
        return activityStopped;
    }

    /** Called by the Unity host to poll screen taps (false when none). */
    public static boolean consumeTap() {
        boolean t = tapQueued;
        tapQueued = false;
        return t;
    }

    public static void setEnabled(final boolean on) {
        enabled = on;
        final Activity a = activity;
        if (a == null) return;
        a.runOnUiThread(new Runnable() {
            @Override public void run() {
                try { resyncOnUiThread(); } catch (Throwable t) { Log.w(TAG, "setEnabled failed", t); }
            }
        });
    }

    /** Called from Unity with a top-down RGBA frame. */
    public static void update(byte[] rgba, int w, int h) {
        if (rgba == null || w <= 0 || h <= 0) return;
        if (rgba.length < w * h * 4) return;
        final CompanionView v = view;
        if (v == null) return;
        final byte[] copy = new byte[w * h * 4];
        System.arraycopy(rgba, 0, copy, 0, copy.length);
        if (mainHandler != null) {
            mainHandler.post(new Runnable() {
                @Override public void run() {
                    try { if (view != null) view.setFrame(copy, w, h); }
                    catch (Throwable t) { Log.w(TAG, "frame failed", t); }
                }
            });
        }
    }

    private static void postResync() {
        if (mainHandler == null) return;
        mainHandler.post(new Runnable() {
            @Override public void run() {
                try { resyncOnUiThread(); } catch (Throwable t) { Log.w(TAG, "resync failed", t); }
            }
        });
    }

    private static int activityDisplayId() {
        Activity a = activity;
        if (a == null) return -1;
        try {
            Display d = a.getDisplay();
            if (d != null) return d.getDisplayId();
        } catch (Throwable ignored) {}
        try {
            Display d = a.getWindowManager().getDefaultDisplay();
            if (d != null) return d.getDisplayId();
        } catch (Throwable ignored) {}
        return -1;
    }

    private static Display pickSecondary() {
        if (displayManager == null) return null;
        int ownDisplay = activityDisplayId();
        Display[] lists;
        try { lists = displayManager.getDisplays(DisplayManager.DISPLAY_CATEGORY_PRESENTATION); }
        catch (Throwable t) { lists = null; }
        if (lists != null) {
            for (Display d : lists) {
                if (d == null || d.getDisplayId() == Display.DEFAULT_DISPLAY) continue;
                if (d.getDisplayId() == ownDisplay) continue;   // never cover the game's own activity
                return d;
            }
        }
        try { lists = displayManager.getDisplays(); }
        catch (Throwable t) { return null; }
        if (lists == null) return null;
        for (Display d : lists) {
            if (d == null || d.getDisplayId() == Display.DEFAULT_DISPLAY) continue;
            if (d.getDisplayId() == ownDisplay) continue;
            if (d.getFlags() == Display.FLAG_PRIVATE) continue;
            return d;
        }
        return null;
    }

    private static void resyncOnUiThread() {
        Display d = pickSecondary();
        int ownDisplay = activityDisplayId();
        int count = 0;
        try {
            if (displayManager != null) {
                Display[] all = displayManager.getDisplays();
                if (all != null)
                    for (Display x : all)
                        if (x != null && x.getDisplayId() != Display.DEFAULT_DISPLAY
                                && x.getDisplayId() != ownDisplay) count++;
            }
        } catch (Throwable t) { count = d == null ? 0 : 1; }
        secondaryCount = count;
        if (activityStopped || !enabled || activity == null || d == null) {
            dismissPresentation();
            return;
        }
        if (presentation != null) {
            try {
                if (presentation.getDisplay() != null &&
                        presentation.getDisplay().getDisplayId() == d.getDisplayId()) return;
            } catch (Throwable ignored) {}
            dismissPresentation();
        }
        long now = System.currentTimeMillis();
        if (now - lastShowErrorAt < 4000) return;
        try {
            CompanionPresentation p = new CompanionPresentation(activity, d);
            p.setOnDismissListener(dialog -> {
                if (presentation == dialog) { presentation = null; view = null; }
            });
            p.show();
            presentation = p;
            showFailureLogged = false;
            Log.i(TAG, "companion shown on display " + d.getDisplayId() + " (" + count + " secondary)");
        } catch (Throwable t) {
            lastShowErrorAt = now;
            presentation = null;
            view = null;
            if (!showFailureLogged) {
                showFailureLogged = true;
                Log.w(TAG, "show failed: " + t, t);
            }
        }
    }

    private static void dismissPresentation() {
        tapQueued = false;
        Presentation p = presentation;
        presentation = null;
        view = null;
        if (p != null) {
            try { p.dismiss(); } catch (Throwable ignored) {}
        }
    }

    private static final class CompanionPresentation extends Presentation {
        CompanionPresentation(Context outer, Display display) { super(outer, display); }

        @Override protected void onCreate(Bundle savedInstanceState) {
            super.onCreate(savedInstanceState);
            try {
                Window w = getWindow();
                if (w != null) {
                    w.addFlags(WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE
                            | WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON
                            | WindowManager.LayoutParams.FLAG_SHOW_WHEN_LOCKED
                            | WindowManager.LayoutParams.FLAG_FULLSCREEN);
                    w.setBackgroundDrawable(new ColorDrawable(0xFF05090C));
                    // Presentation windows default to a translucent surface on some builds; force an
                    // opaque surface so the bottom display never blends the primary screen through.
                    try {
                        w.setFormat(PixelFormat.OPAQUE);
                        WindowManager.LayoutParams lp = w.getAttributes();
                        lp.format = PixelFormat.OPAQUE;
                        w.setAttributes(lp);
                    } catch (Throwable t) { Log.w(TAG, "opaque format: " + t); }
                    View decor = w.getDecorView();
                    if (decor != null) {
                        decor.setSystemUiVisibility(View.SYSTEM_UI_FLAG_FULLSCREEN
                                | View.SYSTEM_UI_FLAG_HIDE_NAVIGATION
                                | View.SYSTEM_UI_FLAG_LAYOUT_FULLSCREEN
                                | View.SYSTEM_UI_FLAG_LAYOUT_HIDE_NAVIGATION
                                | View.SYSTEM_UI_FLAG_LAYOUT_STABLE
                                | View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY);
                    }
                }
            } catch (Throwable t) { Log.w(TAG, "window setup: " + t); }
            CompanionView cv = new CompanionView(getContext());
            view = cv;
            setContentView(cv);
        }
    }

    private static final class CompanionView extends View {
        private Bitmap bitmap;
        private int bw, bh;
        private final Paint paint = new Paint(Paint.FILTER_BITMAP_FLAG);
        private final Rect dst = new Rect();

        CompanionView(Context c) {
            super(c);
            setBackgroundColor(0xFF05090C);
            setClickable(true);
            setFocusable(false);
        }

        @Override public boolean onTouchEvent(MotionEvent event) {
            try {
                int action = event.getActionMasked();
                if (action == MotionEvent.ACTION_DOWN) return true;
                if (action == MotionEvent.ACTION_UP) { tapQueued = true; return true; }
            } catch (Throwable ignored) {}
            return true;
        }

        void setFrame(byte[] rgba, int w, int h) {
            try {
                if (bitmap == null || bw != w || bh != h) {
                    bitmap = Bitmap.createBitmap(w, h, Bitmap.Config.ARGB_8888);
                    bw = w; bh = h;
                }
                bitmap.copyPixelsFromBuffer(ByteBuffer.wrap(rgba));
                invalidate();
            } catch (Throwable t) { Log.w(TAG, "bitmap update failed", t); }
        }

        @Override protected void onDraw(Canvas canvas) {
            super.onDraw(canvas);
            if (bitmap == null) return;
            int W = getWidth(), H = getHeight();
            float scale = Math.min(W / (float) bw, H / (float) bh);
            float dw = bw * scale, dh = bh * scale;
            float left = (W - dw) * 0.5f, top = (H - dh) * 0.5f;
            dst.set(Math.round(left), Math.round(top), Math.round(left + dw), Math.round(top + dh));
            paint.setFilterBitmap(false);
            canvas.drawBitmap(bitmap, null, dst, paint);
        }
    }
}
