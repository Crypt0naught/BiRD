package com.bird.watcher;

import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;
import com.bird.watcher.update.AppUpdater;

public final class UpdateReceiver extends BroadcastReceiver {
    @Override
    public void onReceive(Context context, Intent intent) {
        AppUpdater.handleInstallBroadcast(context, intent, "BiRD Watcher updated", false);
    }
}
