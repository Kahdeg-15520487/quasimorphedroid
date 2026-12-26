package com.quasimorph.droid;

import android.app.Activity;
import android.app.Application;
import android.content.Context;
import android.os.Bundle;
import android.util.Log;

import com.unity3d.player.UnityPlayerActivity;

import java.io.File;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;

/** Tracks whether the Unity game activity is currently alive in this process. */
public class DroidApplication extends Application {
    private static final String TAG = "QuasimorphDroid";
    private static final String RUNTIME_ASSET_DIR = "qsm-runtime";
    private static final String[] RUNTIME_FILES = {
            "QuasimorphDroid.dll", "0Harmony.dll", "ZstdSharp.dll"
    };
    private static boolean gameActivityAlive;

    /** Extract the port runtime assemblies from the APK next to Unity's files/il2cpp dir. */
    public static void installRuntimePayload(Context context) throws IOException {
        File base = context.getExternalFilesDir(null);
        if (base == null) throw new IOException("external files directory is unavailable");
        File dir = new File(base, "runtime");
        if (!dir.isDirectory() && !dir.mkdirs()) {
            throw new IOException("cannot create runtime directory " + dir.getAbsolutePath());
        }
        byte[] buf = new byte[65536];
        for (String name : RUNTIME_FILES) {
            File dst = new File(dir, name);
            File tmp = new File(dir, name + ".tmp");
            try (InputStream in = context.getAssets().open(RUNTIME_ASSET_DIR + "/" + name);
                 FileOutputStream out = new FileOutputStream(tmp)) {
                int n;
                while ((n = in.read(buf)) > 0) out.write(buf, 0, n);
            } catch (IOException e) {
                tmp.delete();
                throw new IOException("cannot extract " + name + ": " + e.getMessage(), e);
            }
            if (!tmp.renameTo(dst)) {
                if (dst.exists() && !dst.delete()) {
                    tmp.delete();
                    throw new IOException("cannot replace runtime file " + dst.getAbsolutePath());
                }
                if (!tmp.renameTo(dst)) {
                    tmp.delete();
                    throw new IOException("cannot install runtime file " + dst.getAbsolutePath());
                }
            }
        }
    }

    public static boolean isGameActivityAlive() {
        return gameActivityAlive;
    }

    @Override
    public void onCreate() {
        super.onCreate();
        try {
            installRuntimePayload(this);
        } catch (Exception e) {
            Log.w(TAG, "runtime payload extraction failed: " + e.getMessage());
        }
        registerActivityLifecycleCallbacks(new ActivityLifecycleCallbacks() {
            @Override public void onActivityCreated(Activity activity, Bundle savedInstanceState) {
                if (activity instanceof UnityPlayerActivity) gameActivityAlive = true;
            }
            @Override public void onActivityStarted(Activity activity) {}
            @Override public void onActivityResumed(Activity activity) {}
            @Override public void onActivityPaused(Activity activity) {}
            @Override public void onActivityStopped(Activity activity) {}
            @Override public void onActivitySaveInstanceState(Activity activity, Bundle outState) {}
            @Override public void onActivityDestroyed(Activity activity) {
                if (activity instanceof UnityPlayerActivity) gameActivityAlive = false;
            }
        });
    }
}
