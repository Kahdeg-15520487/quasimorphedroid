package com.quasimorph.droid;

import android.app.Activity;
import android.app.Application;
import android.os.Bundle;

import com.unity3d.player.UnityPlayerActivity;

/** Tracks whether the Unity game activity is currently alive in this process. */
public class DroidApplication extends Application {
    private static boolean gameActivityAlive;

    public static boolean isGameActivityAlive() {
        return gameActivityAlive;
    }

    @Override
    public void onCreate() {
        super.onCreate();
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
