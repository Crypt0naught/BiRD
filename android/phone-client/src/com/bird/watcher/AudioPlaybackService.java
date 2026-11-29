package com.bird.watcher;

import android.app.*;
import android.content.*;
import android.content.pm.ServiceInfo;
import android.graphics.drawable.Icon;
import android.media.*;
import android.media.session.*;
import android.net.wifi.WifiManager;
import android.os.*;
import android.util.Log;

/** Keeps remote desktop audio playing smoothly in the background and with the screen off. */
public final class AudioPlaybackService extends Service {
    static final String STOP = "com.bird.watcher.STOP_BACKGROUND_AUDIO";
    static final String EXTRA_LABEL = "label";
    static final String EXTRA_GENERATION = "generation";
    private static final String CHANNEL_ID = "background-audio";
    private static final int NOTIFICATION_ID = 43;

    private WatcherApp app;
    private PowerManager.WakeLock wakeLock;
    private WifiManager.WifiLock wifiLock;
    private AudioManager audioManager;
    private AudioFocusRequest focusRequest;
    private MediaSession mediaSession;
    private long serviceGeneration;

    private final AudioManager.OnAudioFocusChangeListener focusListener = change -> {
        // Keep remote desktop audio and the foreground service alive across other apps'
        // transient/autoplay focus grabs (browsers, social feeds, ads, etc.) until the user
        // explicitly stops playback via Mute, lock-screen controls, the Audio toggle, or disconnect.
        Log.i("BiRDAudio", "Audio focus change=" + change + " (keeping background playback active)");
    };

    @Override public void onCreate() {
        super.onCreate();
        app = (WatcherApp) getApplication();
        audioManager = getSystemService(AudioManager.class);
        ensureChannel();
        initMediaSession();
    }

    @Override public int onStartCommand(Intent intent, int flags, int startId) {
        if (intent != null && intent.hasExtra(EXTRA_GENERATION)) {
            serviceGeneration = intent.getLongExtra(EXTRA_GENERATION, serviceGeneration);
        }
        if (intent != null && STOP.equals(intent.getAction())) {
            Log.i("BiRDAudio", "Background playback muted from notification");
            if (app != null && app.engine != null) app.engine.muteAllAudio();
            stopForeground(STOP_FOREGROUND_REMOVE);
            stopSelf();
            return START_NOT_STICKY;
        }
        String label = intent == null ? null : intent.getStringExtra(EXTRA_LABEL);
        if (label == null || label.isEmpty()) label = app != null ? app.engine.audioServiceLabel() : "";
        if (label == null || label.isEmpty()) label = "Remote desktop";

        // Publish MediaSession metadata/state before building the MediaStyle notification so
        // Android 13-15 media controls receive the title and playing state immediately.
        updateMediaSession(label);
        // Always enter foreground promptly so Android 12-15 never raises ForegroundServiceDidNotStartInTimeException.
        Notification notification = buildNotification(label);
        startForeground(NOTIFICATION_ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PLAYBACK);

        if (app == null || !app.signedIn || !app.engine.hasActiveAudio()) {
            Log.i("BiRDAudio", "AudioPlaybackService stopping: signedIn=" + (app != null && app.signedIn)
                + " hasActiveAudio=" + (app != null && app.engine != null && app.engine.hasActiveAudio()));
            stopForeground(STOP_FOREGROUND_REMOVE);
            stopSelf();
            return START_NOT_STICKY;
        }
        acquireLocks();
        requestFocus();
        Log.i("BiRDAudio", "AudioPlaybackService foreground active for " + label);
        return START_NOT_STICKY;
    }

    private void ensureChannel() {
        NotificationManager nm = getSystemService(NotificationManager.class);
        if (nm == null) return;
        NotificationChannel channel = new NotificationChannel(
            CHANNEL_ID, "Background remote audio", NotificationManager.IMPORTANCE_LOW);
        channel.setDescription("Keeps remote desktop audio playing while the screen is off or BiRD is in the background.");
        channel.setShowBadge(false);
        nm.createNotificationChannel(channel);
    }

    private void initMediaSession() {
        mediaSession = new MediaSession(this, "BiRDWatcherAudio");
        mediaSession.setCallback(new MediaSession.Callback() {
            @Override public void onPause() { muteAndStop(); }
            @Override public void onStop() { muteAndStop(); }
        });
        mediaSession.setActive(true);
    }

    private void updateMediaSession(String label) {
        if (mediaSession == null) return;
        mediaSession.setMetadata(new MediaMetadata.Builder()
            .putString(MediaMetadata.METADATA_KEY_TITLE, label)
            .putString(MediaMetadata.METADATA_KEY_ARTIST, "BiRD Watcher")
            .build());
        mediaSession.setPlaybackState(new PlaybackState.Builder()
            .setState(PlaybackState.STATE_PLAYING, PlaybackState.PLAYBACK_POSITION_UNKNOWN, 1.0f)
            .setActions(PlaybackState.ACTION_PAUSE | PlaybackState.ACTION_STOP)
            .build());
    }

    private void muteAndStop() {
        if (app != null && app.engine != null) app.engine.muteAllAudio();
        stopSelf();
    }

    private Notification buildNotification(String label) {
        PendingIntent open = PendingIntent.getActivity(this, 1,
            new Intent(this, MainActivity.class).addFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP | Intent.FLAG_ACTIVITY_CLEAR_TOP),
            PendingIntent.FLAG_IMMUTABLE | PendingIntent.FLAG_UPDATE_CURRENT);
        PendingIntent stop = PendingIntent.getService(this, 2,
            new Intent(this, AudioPlaybackService.class).setAction(STOP),
            PendingIntent.FLAG_IMMUTABLE | PendingIntent.FLAG_UPDATE_CURRENT);
        Icon muteIcon = Icon.createWithResource(this, android.R.drawable.ic_lock_silent_mode);
        Notification.Builder builder = new Notification.Builder(this, CHANNEL_ID)
            .setSmallIcon(android.R.drawable.ic_lock_silent_mode_off)
            .setContentTitle("Listening to " + label)
            .setContentText("Background Play · Video paused · Tap to return")
            .setCategory(Notification.CATEGORY_TRANSPORT)
            .setOngoing(true)
            .setOnlyAlertOnce(true)
            .setVisibility(Notification.VISIBILITY_PUBLIC)
            .setContentIntent(open)
            .addAction(new Notification.Action.Builder(muteIcon, "Mute", stop).build());
        if (mediaSession != null) {
            builder.setStyle(new Notification.MediaStyle()
                .setMediaSession(mediaSession.getSessionToken())
                .setShowActionsInCompactView(0));
        }
        return builder.build();
    }

    private void acquireLocks() {
        try {
            if (wakeLock == null) {
                PowerManager pm = getSystemService(PowerManager.class);
                if (pm != null) {
                    wakeLock = pm.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "BiRD:AudioPlayback");
                    wakeLock.setReferenceCounted(false);
                }
            }
            if (wakeLock != null && !wakeLock.isHeld()) wakeLock.acquire();
        } catch (SecurityException ignored) {}
        try {
            if (wifiLock == null) {
                WifiManager wm = getApplicationContext().getSystemService(WifiManager.class);
                if (wm != null) {
                    wifiLock = wm.createWifiLock(WifiManager.WIFI_MODE_FULL_LOW_LATENCY, "BiRD:AudioPlayback");
                    wifiLock.setReferenceCounted(false);
                }
            }
            if (wifiLock != null && !wifiLock.isHeld()) wifiLock.acquire();
        } catch (SecurityException ignored) {}
    }

    private void requestFocus() {
        if (audioManager == null || focusRequest != null) return;
        AudioAttributes attrs = new AudioAttributes.Builder()
            .setUsage(AudioAttributes.USAGE_MEDIA)
            .setContentType(AudioAttributes.CONTENT_TYPE_MOVIE)
            .build();
        focusRequest = new AudioFocusRequest.Builder(AudioManager.AUDIOFOCUS_GAIN)
            .setAudioAttributes(attrs)
            .setOnAudioFocusChangeListener(focusListener)
            .build();
        audioManager.requestAudioFocus(focusRequest);
    }

    private void releaseResources() {
        if (focusRequest != null && audioManager != null) {
            try { audioManager.abandonAudioFocusRequest(focusRequest); } catch (Exception ignored) {}
            focusRequest = null;
        }
        if (mediaSession != null) {
            try {
                mediaSession.setPlaybackState(new PlaybackState.Builder()
                    .setState(PlaybackState.STATE_STOPPED, PlaybackState.PLAYBACK_POSITION_UNKNOWN, 0f)
                    .build());
                mediaSession.setActive(false);
                mediaSession.release();
            } catch (Exception ignored) {}
            mediaSession = null;
        }
        if (wifiLock != null) {
            try { if (wifiLock.isHeld()) wifiLock.release(); } catch (Exception ignored) {}
            wifiLock = null;
        }
        if (wakeLock != null) {
            try { if (wakeLock.isHeld()) wakeLock.release(); } catch (Exception ignored) {}
            wakeLock = null;
        }
    }

    @Override public void onTaskRemoved(Intent rootIntent) {
        if (app != null && app.engine != null) app.engine.muteAllAudio();
        stopSelf();
        super.onTaskRemoved(rootIntent);
    }

    @Override public void onDestroy() {
        releaseResources();
        if (app != null) app.audioServiceStopped(serviceGeneration);
        stopForeground(STOP_FOREGROUND_REMOVE);
        super.onDestroy();
    }

    @Override public IBinder onBind(Intent intent) { return null; }
}
