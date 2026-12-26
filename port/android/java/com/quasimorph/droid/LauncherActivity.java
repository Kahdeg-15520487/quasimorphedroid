package com.quasimorph.droid;

import android.app.Activity;
import android.content.ActivityNotFoundException;
import android.content.ContentResolver;
import android.content.Intent;
import android.content.SharedPreferences;
import android.content.pm.PackageInfo;
import android.content.pm.PackageManager;
import android.content.pm.Signature;
import android.graphics.Color;
import android.net.Uri;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.util.TypedValue;
import android.view.Gravity;
import android.view.KeyEvent;
import android.view.View;
import android.widget.Button;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;

import com.unity3d.player.UnityPlayerActivity;

import org.json.JSONObject;

import java.io.BufferedInputStream;
import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.util.Locale;
import java.util.zip.ZipEntry;
import java.util.zip.ZipFile;
import java.util.zip.ZipInputStream;

/**
 * Minimal native launcher for the thin APK.
 *
 * <p>The Quasimorph game data is not in the APK. It arrives as {@code Quasimorph-data.zip}, a
 * bundle containing a manifest and a Unity OBB. This activity lets the player pick that ZIP with
 * Android's document picker, validates the manifest and SHA-256, installs the OBB atomically under
 * getObbDir(), and only then starts UnityPlayerActivity. Nothing from the OBB is logged.</p>
 */
public class LauncherActivity extends Activity {
    private static final int REQ_IMPORT = 1001;
    private static final int BUFFER_SIZE = 1 << 20;
    private static final int MAX_MANIFEST_BYTES = 256 * 1024;
    private static final long MIN_FREE_MARGIN = 64L * 1024 * 1024;
    private static final String BUNDLE_OBB_NAME = "Quasimorph-data.obb";
    private static final String PREFS = "data_pack";
    private static final String GUID_ASSET = "unity_obb_guid";

    private final Handler ui = new Handler(Looper.getMainLooper());
    private TextView statusView;
    private TextView detailsView;
    private Button importButton;
    private Button playButton;
    private volatile boolean importing;
    private volatile boolean verifying;
    private boolean integrityOk = true;
    private File obbDir;
    private File canonicalObb;

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        // The launcher intent still targets this activity. If Unity is already running
        // behind it, hand the task straight back to the game instead of showing the import screen.
        if (DroidApplication.isGameActivityAlive()) {
            finish();
            return;
        }
        buildUi();
        integrityOk = verifyInstallIdentity();
        if (!integrityOk) showIntegrityFailure();
        else refreshState();
    }

    @Override
    protected void onResume() {
        super.onResume();
        if (!importing && !verifying) refreshState();
    }

    private void buildUi() {
        int pad = dp(28);
        LinearLayout root = new LinearLayout(this);
        root.setOrientation(LinearLayout.VERTICAL);
        root.setGravity(Gravity.CENTER_VERTICAL);
        root.setPadding(pad, pad, pad, pad);
        root.setBackgroundColor(Color.rgb(10, 13, 20));

        TextView title = new TextView(this);
        title.setText("Quasimorph");
        title.setTextColor(Color.rgb(245, 247, 250));
        title.setTextSize(TypedValue.COMPLEX_UNIT_SP, 30);
        title.setGravity(Gravity.CENTER_HORIZONTAL);
        root.addView(title, new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT));

        TextView subtitle = new TextView(this);
        subtitle.setText("Android port — thin APK / prepared data");
        subtitle.setTextColor(Color.rgb(150, 160, 175));
        subtitle.setTextSize(TypedValue.COMPLEX_UNIT_SP, 14);
        subtitle.setGravity(Gravity.CENTER_HORIZONTAL);
        subtitle.setPadding(0, dp(4), 0, dp(22));
        root.addView(subtitle, new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT));

        statusView = new TextView(this);
        statusView.setTextColor(Color.rgb(235, 238, 242));
        statusView.setTextSize(TypedValue.COMPLEX_UNIT_SP, 18);
        statusView.setGravity(Gravity.CENTER_HORIZONTAL);
        root.addView(statusView, new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT));

        detailsView = new TextView(this);
        detailsView.setTextColor(Color.rgb(165, 175, 190));
        detailsView.setTextSize(TypedValue.COMPLEX_UNIT_SP, 13);
        detailsView.setGravity(Gravity.CENTER_HORIZONTAL);
        detailsView.setPadding(0, dp(10), 0, dp(22));
        root.addView(detailsView, new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT));

        importButton = makeButton("Import Quasimorph-data.zip");
        importButton.setOnClickListener(new View.OnClickListener() {
            @Override public void onClick(View v) { pickImportFile(); }
        });
        root.addView(importButton, buttonParams());

        playButton = makeButton("Play");
        playButton.setOnClickListener(new View.OnClickListener() {
            @Override public void onClick(View v) { play(); }
        });
        root.addView(playButton, buttonParams());

        TextView hint = new TextView(this);
        hint.setText("Import the Quasimorph-data.zip made from your own Steam copy with makepack.sh. "
                + "The file stays on this device.");
        hint.setTextColor(Color.rgb(120, 130, 145));
        hint.setTextSize(TypedValue.COMPLEX_UNIT_SP, 12);
        hint.setGravity(Gravity.CENTER_HORIZONTAL);
        hint.setPadding(0, dp(18), 0, 0);
        root.addView(hint, new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT));

        ScrollView scroll = new ScrollView(this);
        scroll.setFillViewport(true);
        scroll.setBackgroundColor(Color.rgb(10, 13, 20));
        scroll.addView(root, new ScrollView.LayoutParams(
                ScrollView.LayoutParams.MATCH_PARENT, ScrollView.LayoutParams.WRAP_CONTENT));
        setContentView(scroll);
    }

    private Button makeButton(String text) {
        Button b = new Button(this);
        b.setText(text);
        b.setTextSize(TypedValue.COMPLEX_UNIT_SP, 17);
        b.setAllCaps(false);
        b.setFocusable(true);
        b.setFocusableInTouchMode(true);
        return b;
    }

    private LinearLayout.LayoutParams buttonParams() {
        LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, dp(56));
        lp.setMargins(0, dp(5), 0, dp(5));
        return lp;
    }

    private int dp(int value) {
        return Math.round(value * getResources().getDisplayMetrics().density);
    }

    private int versionCode() {
        try {
            PackageInfo pi = getPackageManager().getPackageInfo(getPackageName(), 0);
            return pi.versionCode;
        } catch (Exception e) {
            throw new IllegalStateException("cannot read this APK's versionCode: " + e.getMessage());
        }
    }

    private File findOrRenameExistingObb() {
        File dir = getObbDir();
        if (dir == null) return null;
        File current = new File(dir, "main." + versionCode() + "." + getPackageName() + ".obb");
        if (current.isFile() && current.length() > 0) return current;
        File[] files = dir.listFiles();
        if (files == null) return null;
        File newest = null;
        for (File f : files) {
            String n = f.getName();
            if (f.isFile() && n.startsWith("main.") && n.endsWith("." + getPackageName() + ".obb")) {
                if (newest == null || f.lastModified() > newest.lastModified()) newest = f;
            }
        }
        if (newest != null && newest.renameTo(current)) return current;
        return newest; // a previous-version OBB may be visible until the next import
    }

    private void refreshState() {
        if (importing || verifying || !integrityOk) return;
        obbDir = getObbDir();
        canonicalObb = null;
        if (obbDir != null) {
            canonicalObb = findOrRenameExistingObb();
        }
        boolean ready = canonicalObb != null && canonicalObb.isFile() && canonicalObb.length() > 0;
        if (ready) {
            SharedPreferences p = getSharedPreferences(PREFS, MODE_PRIVATE);
            String sha = p.getString("sha256", "");
            String guid = p.getString("guid", "");
            String fp = p.getString("fingerprint", "");
            statusView.setText("Data ready");
            StringBuilder sb = new StringBuilder();
            sb.append(canonicalObb.getName()).append('\n');
            sb.append(String.format(Locale.ROOT, "%.1f MiB", canonicalObb.length() / 1048576.0));
            if (!sha.isEmpty()) sb.append("\nSHA-256 ").append(sha.substring(0, Math.min(16, sha.length()))).append("…");
            if (!guid.isEmpty()) sb.append("\nguid ").append(guid);
            if (!fp.isEmpty()) sb.append("\nsource ").append(fp.substring(0, Math.min(16, fp.length()))).append("…");
            detailsView.setText(sb.toString());
            importButton.setText("Replace data…");
            playButton.setEnabled(true);
            playButton.requestFocus();
        } else {
            statusView.setText("Quasimorph data not installed");
            detailsView.setText("Copy Quasimorph-data.zip to this device, then tap Import.\n"
                    + "It must be made for this app from your own Steam copy.");
            importButton.setText("Import Quasimorph-data.zip");
            playButton.setEnabled(false);
            importButton.requestFocus();
        }
        importButton.setEnabled(true);
    }

    private void pickImportFile() {
        if (importing || verifying || !integrityOk) return;
        Intent intent = new Intent(Intent.ACTION_OPEN_DOCUMENT);
        intent.addCategory(Intent.CATEGORY_OPENABLE);
        intent.setType("*/*");
        intent.putExtra(Intent.EXTRA_MIME_TYPES, new String[]{
                "application/zip", "application/x-zip-compressed", "application/octet-stream"
        });
        try {
            startActivityForResult(intent, REQ_IMPORT);
        } catch (ActivityNotFoundException e) {
            showFailure("No Android document picker is available on this device. "
                    + "Copy Quasimorph-data.zip to internal storage and use the system Files app to import it.");
        }
    }

    @Override
    protected void onActivityResult(int requestCode, int resultCode, Intent data) {
        super.onActivityResult(requestCode, resultCode, data);
        if (requestCode != REQ_IMPORT) return;
        if (resultCode != RESULT_OK || data == null || data.getData() == null) {
            if (resultCode != RESULT_CANCELED) {
                showFailure("The document picker returned without a file. Choose Quasimorph-data.zip again.");
            }
            return;
        }
        final Uri uri = data.getData();
        setImporting(true, "Importing Quasimorph-data.zip…",
                "Validating the bundle and writing the OBB. Keep the app open and the device plugged in.");
        new Thread(new Runnable() {
            @Override public void run() {
                try {
                    final String summary = importBundle(uri);
                    ui.post(new Runnable() {
                        @Override public void run() {
                            importing = false;
                            refreshState();
                            statusView.setText("Data installed");
                            detailsView.setText(summary);
                            importButton.setText("Replace data…");
                        }
                    });
                } catch (Throwable t) {
                    final String msg = describeFailure(t);
                    ui.post(new Runnable() {
                        @Override public void run() {
                            importing = false;
                            refreshState();
                            showFailure(msg);
                        }
                    });
                }
            }
        }, "quasimorph-import").start();
    }

    private void setImporting(boolean active, String status, String details) {
        importing = active;
        statusView.setText(status);
        detailsView.setText(details);
        importButton.setEnabled(!active);
        playButton.setEnabled(!active && canonicalObb != null && canonicalObb.isFile());
    }

    private void showFailure(String message) {
        statusView.setText("Import failed");
        detailsView.setText(message);
        importButton.setEnabled(true);
        boolean ready = canonicalObb != null && canonicalObb.isFile() && canonicalObb.length() > 0;
        playButton.setEnabled(ready);
        if (!ready) importButton.requestFocus();
    }

    private String describeFailure(Throwable t) {
        String m = t.getMessage();
        if (m == null || m.trim().isEmpty()) m = t.getClass().getSimpleName();
        return m;
    }

    private String readApkGuid() throws IOException {
        String guid;
        try (InputStream in = getAssets().open(GUID_ASSET)) {
            ByteArrayOutputStream out = new ByteArrayOutputStream();
            byte[] buf = new byte[256];
            int n;
            while ((n = in.read(buf)) > 0) {
                out.write(buf, 0, n);
                if (out.size() > 256) throw new IOException("APK asset " + GUID_ASSET + " is too large");
            }
            guid = new String(out.toByteArray(), StandardCharsets.US_ASCII).trim();
        } catch (IOException e) {
            throw new IOException("this APK is missing assets/" + GUID_ASSET + " (it was not built as a thin data-pack APK)", e);
        }
        if (!BuildIntegrity.OBB_GUID.equals(guid)) {
            throw new IOException("APK package profile does not match its OBB identifier");
        }
        return guid;
    }

    private void validateManifest(JSONObject m, String apkGuid) throws IOException {
        try {
            int format = m.getInt("format");
            if (format != 1) throw new IOException("unsupported bundle format " + format + " (this APK needs format 1)");
            String kind = m.getString("kind");
            if (!"quasimorph-data".equals(kind)) throw new IOException("unexpected bundle kind: " + kind);
            String obb = m.getString("obb");
            if (!BUNDLE_OBB_NAME.equals(obb)) throw new IOException("unexpected OBB entry name: " + obb);
            String guid = m.getString("obb_guid");
            if (!apkGuid.equals(guid) || !BuildIntegrity.OBB_GUID.equals(guid)) {
                throw new IOException("data pack guid " + guid + " does not match this APK (" + BuildIntegrity.OBB_GUID
                        + "). Use a data pack made for this app version.");
            }
            if (m.optInt("steam_appid", -1) != BuildIntegrity.STEAM_APPID) {
                throw new IOException("data pack profile does not identify the supported Steam app");
            }
            if (!BuildIntegrity.PACKAGE_NAME.equals(m.optString("package", ""))) {
                throw new IOException("data pack package does not match this app build");
            }
            String shimSha = m.optString("shim_sha256", "").toLowerCase(Locale.ROOT);
            if (!BuildIntegrity.SHIM_SHA256.equals(shimSha)) {
                throw new IOException("data pack runtime does not match this app build. Use the data pack made for this release.");
            }
            String harmonySha = m.optString("harmony_sha256", "").toLowerCase(Locale.ROOT);
            if (!BuildIntegrity.HARMONY_SHA256.equals(harmonySha)) {
                throw new IOException("data pack support library does not match this app build. Use the data pack made for this release.");
            }
            String zstdSha = m.optString("zstd_sha256", "").toLowerCase(Locale.ROOT);
            if (!BuildIntegrity.ZSTD_SHA256.equals(zstdSha)) {
                throw new IOException("data pack compression library does not match this app build. Use the data pack made for this release.");
            }
            long size = m.getLong("obb_size");
            if (size <= 0) throw new IOException("invalid OBB size in manifest: " + size);
            if (size > (2L << 30)) throw new IOException("OBB size " + size + " exceeds the 2 GiB Unity OBB limit");
            String sha = m.getString("obb_sha256").toLowerCase(Locale.ROOT);
            if (sha.length() != 64) throw new IOException("invalid OBB SHA-256 in manifest");
            for (int i = 0; i < 64; i++) {
                char c = sha.charAt(i);
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) {
                    throw new IOException("invalid OBB SHA-256 in manifest");
                }
            }
        } catch (org.json.JSONException e) {
            throw new IOException("manifest.json is missing a required field: " + e.getMessage(), e);
        }
    }

    private void checkFreeSpace(File dir, long obbSize) throws IOException {
        long usable = dir.getUsableSpace();
        if (usable > 0 && usable < obbSize + MIN_FREE_MARGIN) {
            throw new IOException(String.format(Locale.ROOT,
                    "not enough free space in %s: need about %.0f MiB (OBB %.0f MiB + 64 MiB spare), have %.0f MiB. "
                            + "Free space and import again.",
                    dir.getAbsolutePath(), (obbSize + MIN_FREE_MARGIN) / 1048576.0,
                    obbSize / 1048576.0, usable / 1048576.0));
        }
    }

    private String importBundle(Uri uri) throws Exception {
        final String apkGuid = readApkGuid();
        final File dir = getObbDir();
        if (dir == null) throw new IOException("Android did not provide an OBB directory for this app");
        if (!dir.isDirectory() && !dir.mkdirs()) {
            throw new IOException("cannot create the OBB directory " + dir.getAbsolutePath()
                    + " (check that internal storage is available and has free space)");
        }
        if (!dir.canWrite()) {
            throw new IOException("the OBB directory is not writable: " + dir.getAbsolutePath());
        }
        final File target = new File(dir, "main." + versionCode() + "." + getPackageName() + ".obb");
        final File temp = new File(dir, ".quasimorph-import-" + System.currentTimeMillis() + ".tmp");
        temp.delete();

        JSONObject manifest = null;
        long expectedSize = -1;
        MessageDigest digest = MessageDigest.getInstance("SHA-256");
        long written = 0;
        boolean haveObb = false;
        try (InputStream raw = getContentResolver().openInputStream(uri)) {
            if (raw == null) throw new IOException("cannot open the selected file");
            try (ZipInputStream zip = new ZipInputStream(new BufferedInputStream(raw, BUFFER_SIZE))) {
                ZipEntry entry;
                byte[] buf = new byte[BUFFER_SIZE];
                while ((entry = zip.getNextEntry()) != null) {
                    String name = entry.getName();
                    if (name.endsWith("/")) continue;
                    if ("manifest.json".equals(name)) {
                        ByteArrayOutputStream out = new ByteArrayOutputStream();
                        int n;
                        while ((n = zip.read(buf)) > 0) {
                            out.write(buf, 0, n);
                            if (out.size() > MAX_MANIFEST_BYTES) {
                                throw new IOException("manifest.json is too large (over " + MAX_MANIFEST_BYTES + " bytes)");
                            }
                        }
                        try {
                            manifest = new JSONObject(new String(out.toByteArray(), StandardCharsets.UTF_8));
                        } catch (Exception e) {
                            throw new IOException("manifest.json is not valid JSON: " + e.getMessage(), e);
                        }
                        validateManifest(manifest, apkGuid);
                        expectedSize = manifest.getLong("obb_size");
                        checkFreeSpace(dir, expectedSize);
                        final long totalForProgress = expectedSize;
                        ui.post(new Runnable() {
                            @Override public void run() {
                                if (importing) detailsView.setText("Checking bundle…\nOBB: "
                                        + String.format(Locale.ROOT, "%.1f MiB", totalForProgress / 1048576.0));
                            }
                        });
                    } else if (BUNDLE_OBB_NAME.equals(name)) {
                        if (haveObb) throw new IOException("bundle contains more than one " + BUNDLE_OBB_NAME);
                        try (FileOutputStream fos = new FileOutputStream(temp)) {
                            int n;
                            long lastReport = 0;
                            while ((n = zip.read(buf)) > 0) {
                                fos.write(buf, 0, n);
                                digest.update(buf, 0, n);
                                written += n;
                                if (written > (2L << 30) + 1) {
                                    throw new IOException("OBB is larger than 2 GiB");
                                }
                                if (written - lastReport >= 64L * 1024 * 1024) {
                                    lastReport = written;
                                    final long progress = written;
                                    ui.post(new Runnable() {
                                        @Override public void run() {
                                            if (importing) detailsView.setText("Writing OBB… "
                                                    + String.format(Locale.ROOT, "%.0f MiB", progress / 1048576.0));
                                        }
                                    });
                                }
                            }
                            fos.getFD().sync();
                        }
                        haveObb = true;
                    } else {
                        throw new IOException("unexpected entry in bundle: " + name
                                + " (expected manifest.json and " + BUNDLE_OBB_NAME + ")");
                    }
                    zip.closeEntry();
                }
            }
        } catch (IOException e) {
            temp.delete();
            throw e;
        } catch (Exception e) {
            temp.delete();
            throw e;
        }
        try {
            if (manifest == null) throw new IOException("manifest.json is missing from the bundle; choose Quasimorph-data.zip made by makepack.sh");
            if (!haveObb) throw new IOException(BUNDLE_OBB_NAME + " is missing from the bundle; choose Quasimorph-data.zip made by makepack.sh");
            if (!manifest.has("obb_sha256")) throw new IOException("manifest.json has no obb_sha256");
            if (manifest.getLong("obb_size") != written) {
                throw new IOException("OBB size mismatch: manifest says " + manifest.getLong("obb_size")
                        + " bytes, read " + written + " bytes");
            }
            String actual = hex(digest.digest());
            String expected = manifest.getString("obb_sha256").toLowerCase(Locale.ROOT);
            if (!actual.equals(expected)) {
                throw new IOException("OBB SHA-256 mismatch: manifest says " + expected + ", read " + actual
                        + ". The file was changed or damaged; copy Quasimorph-data.zip again.");
            }
            verifyPackPayload(temp, apkGuid);
            installAtomically(temp, target);
            SharedPreferences.Editor ed = getSharedPreferences(PREFS, MODE_PRIVATE).edit();
            ed.putString("sha256", actual);
            ed.putLong("size", written);
            ed.putString("guid", manifest.getString("obb_guid"));
            ed.putString("fingerprint", manifest.optString("source_fingerprint", ""));
            ed.putLong("installed_at", System.currentTimeMillis());
            ed.apply();
            deleteOtherObbs(dir, target);
            StringBuilder sb = new StringBuilder();
            sb.append(target.getName()).append('\n');
            sb.append(String.format(Locale.ROOT, "%.1f MiB", written / 1048576.0));
            sb.append("\nSHA-256 ").append(actual.substring(0, 16)).append("…");
            return sb.toString();
        } catch (Exception e) {
            temp.delete();
            throw e;
        }
    }

    private boolean verifyInstallIdentity() {
        try {
            PackageInfo info = getPackageManager().getPackageInfo(getPackageName(), PackageManager.GET_SIGNATURES);
            Signature[] signatures = info.signatures;
            if (signatures == null) return false;
            for (Signature signature : signatures) {
                MessageDigest digest = MessageDigest.getInstance("SHA-256");
                String cert = hex(digest.digest(signature.toByteArray()));
                if (BuildIntegrity.CERT_SHA256.equalsIgnoreCase(cert)) return true;
            }
            return false;
        } catch (Exception e) {
            return false;
        }
    }

    private void showIntegrityFailure() {
        importing = false;
        statusView.setText("App verification failed");
        detailsView.setText("This installation is not the official Quasimorph Android build. "
                + "Reinstall the official APK from the release page.");
        importButton.setEnabled(false);
        playButton.setEnabled(false);
    }

    private void verifyPackPayload(File obb, String apkGuid) throws IOException {
        try (ZipFile zip = new ZipFile(obb)) {
            String obbGuid = readZipText(zip, GUID_ASSET, 256).trim();
            if (!BuildIntegrity.OBB_GUID.equals(obbGuid) || !apkGuid.equals(obbGuid)) {
                throw new IOException("data pack identifier does not match this app build");
            }
            String profileText = readZipText(zip, "assets/quasimorph-runtime.json", 64 * 1024);
            JSONObject rm;
            try {
                rm = new JSONObject(profileText);
            } catch (Exception e) {
                throw new IOException("data pack runtime profile is malformed: " + e.getMessage(), e);
            }
            if (rm.optInt("format", -1) != BuildIntegrity.PACK_FORMAT
                    || !BuildIntegrity.PACK_KIND.equals(rm.optString("kind", ""))
                    || !BuildIntegrity.PACKAGE_NAME.equals(rm.optString("package", ""))
                    || !BuildIntegrity.OBB_GUID.equals(rm.optString("obb_guid", ""))
                    || rm.optInt("steam_appid", -1) != BuildIntegrity.STEAM_APPID) {
                throw new IOException("data pack runtime profile does not match this app build");
            }
            String shim = sha256Entry(zip, "assets/bin/Data/Managed/QuasimorphDroid.dll", 16 * 1024 * 1024);
            if (!BuildIntegrity.SHIM_SHA256.equalsIgnoreCase(shim)
                    || !shim.equalsIgnoreCase(rm.optString("shim_sha256", ""))) {
                throw new IOException("data pack managed runtime does not match this release");
            }
            String harmony = sha256Entry(zip, "assets/bin/Data/Managed/0Harmony.dll", 16 * 1024 * 1024);
            if (!BuildIntegrity.HARMONY_SHA256.equalsIgnoreCase(harmony)
                    || !harmony.equalsIgnoreCase(rm.optString("harmony_sha256", ""))) {
                throw new IOException("data pack support library does not match this release");
            }
            String zstd = sha256Entry(zip, "assets/bin/Data/Managed/ZstdSharp.dll", 16 * 1024 * 1024);
            if (!BuildIntegrity.ZSTD_SHA256.equalsIgnoreCase(zstd)
                    || !zstd.equalsIgnoreCase(rm.optString("zstd_sha256", ""))) {
                throw new IOException("data pack compression library does not match this release");
            }
            requireEntry(zip, "assets/bin/Data/Managed/Assembly-CSharp.dll");
            requireEntry(zip, "assets/GameData.zip");
            requireEntry(zip, "assets/aa/catalog.bin");
        } catch (IOException e) {
            throw e;
        } catch (Exception e) {
            throw new IOException("data pack runtime could not be verified: " + e.getMessage(), e);
        }
    }

    private static ZipEntry requireEntry(ZipFile zip, String name) throws IOException {
        ZipEntry entry = zip.getEntry(name);
        if (entry == null || entry.getSize() <= 0) throw new IOException("data pack is missing " + name);
        return entry;
    }

    private static String readZipText(ZipFile zip, String name, int limit) throws IOException {
        ZipEntry entry = requireEntry(zip, name);
        if (entry.getSize() > limit) throw new IOException("data pack entry is too large: " + name);
        try (InputStream in = zip.getInputStream(entry)) {
            ByteArrayOutputStream out = new ByteArrayOutputStream();
            byte[] buf = new byte[8192];
            int n;
            while ((n = in.read(buf)) > 0) {
                if (out.size() + n > limit) throw new IOException("data pack entry is too large: " + name);
                out.write(buf, 0, n);
            }
            return new String(out.toByteArray(), StandardCharsets.UTF_8);
        }
    }

    private static String sha256Entry(ZipFile zip, String name, long maxBytes) throws IOException {
        ZipEntry entry = requireEntry(zip, name);
        if (entry.getSize() > maxBytes) throw new IOException("data pack entry is too large: " + name);
        try (InputStream in = zip.getInputStream(entry)) {
            MessageDigest digest = MessageDigest.getInstance("SHA-256");
            byte[] buf = new byte[65536];
            long total = 0;
            int n;
            while ((n = in.read(buf)) > 0) {
                total += n;
                if (total > maxBytes) throw new IOException("data pack entry is too large: " + name);
                digest.update(buf, 0, n);
            }
            return hex(digest.digest());
        } catch (java.security.NoSuchAlgorithmException e) {
            throw new IOException("SHA-256 unavailable", e);
        }
    }

    private void installAtomically(File temp, File target) throws IOException {
        File backup = new File(target.getParentFile(), target.getName() + ".old");
        if (backup.exists()) backup.delete();
        boolean hadOld = target.exists();
        if (hadOld && !target.renameTo(backup)) {
            throw new IOException("cannot move the old OBB out of the way: " + target.getAbsolutePath());
        }
        if (!temp.renameTo(target)) {
            if (hadOld) backup.renameTo(target);
            throw new IOException("cannot install the OBB at " + target.getAbsolutePath()
                    + " (free space or storage permission problem)");
        }
        if (hadOld) backup.delete();
    }

    private void deleteOtherObbs(File dir, File keep) {
        File[] files = dir.listFiles();
        if (files == null) return;
        String suffix = "." + getPackageName() + ".obb";
        for (File f : files) {
            String n = f.getName();
            if (f.getName().equals(keep.getName())) continue;
            if (f.isFile() && n.startsWith("main.") && n.endsWith(suffix)) f.delete();
            if (n.endsWith(".old") && n.startsWith(keep.getName())) f.delete();
        }
    }

    private static String hex(byte[] bytes) {
        char[] digits = "0123456789abcdef".toCharArray();
        char[] out = new char[bytes.length * 2];
        for (int i = 0; i < bytes.length; i++) {
            int v = bytes[i] & 0xff;
            out[i * 2] = digits[v >>> 4];
            out[i * 2 + 1] = digits[v & 0xf];
        }
        return new String(out);
    }

    @Override
    protected void onNewIntent(Intent intent) {
        super.onNewIntent(intent);
        if (DroidApplication.isGameActivityAlive()) finish();
    }

    private void play() {
        if (importing || verifying || !integrityOk) return;
        if (!verifyInstallIdentity()) {
            integrityOk = false;
            showIntegrityFailure();
            return;
        }
        final File gameObb = canonicalObb != null ? canonicalObb : findOrRenameExistingObb();
        if (gameObb == null || !gameObb.isFile() || gameObb.length() == 0) {
            showFailure("No game data is installed. Import Quasimorph-data.zip first.");
            return;
        }
        verifying = true;
        importButton.setEnabled(false);
        playButton.setEnabled(false);
        statusView.setText("Verifying data…");
        new Thread(new Runnable() {
            @Override public void run() {
                try {
                    String apkGuid = readApkGuid();
                    verifyPackPayload(gameObb, apkGuid);
                    ui.post(new Runnable() {
                        @Override public void run() {
                            verifying = false;
                            if (!integrityOk) return;
                            try {
                                startActivity(new Intent(LauncherActivity.this, UnityPlayerActivity.class));
                                finish();
                            } catch (Throwable t) {
                                refreshState();
                                showFailure("Could not start the game: " + describeFailure(t));
                            }
                        }
                    });
                } catch (final Throwable t) {
                    final String msg = describeFailure(t);
                    ui.post(new Runnable() {
                        @Override public void run() {
                            verifying = false;
                            refreshState();
                            statusView.setText("Data verification failed");
                            detailsView.setText(msg);
                        }
                    });
                }
            }
        }, "quasimorph-verify").start();
    }

    @Override
    public boolean onKeyDown(int keyCode, KeyEvent event) {
        if (keyCode == KeyEvent.KEYCODE_BUTTON_A || keyCode == KeyEvent.KEYCODE_DPAD_CENTER
                || keyCode == KeyEvent.KEYCODE_ENTER) {
            View focused = getCurrentFocus();
            if (focused != null && focused.isEnabled() && focused.isClickable()) {
                return focused.performClick();
            }
        }
        return super.onKeyDown(keyCode, event);
    }
}
