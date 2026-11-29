package com.bird.watcher.link;

import android.app.Activity;
import android.app.AlertDialog;
import android.content.Intent;
import android.net.Uri;
import java.net.URI;
import java.net.URISyntaxException;
import java.util.Collections;
import java.util.function.Consumer;
import java.util.function.Predicate;

public final class NestSetupLink {
    private NestSetupLink() {}

    public static void offer(Activity activity, Intent intent, String scheme, Predicate<String> save,
                             Consumer<String> accepted) {
        if (!Intent.ACTION_VIEW.equals(intent.getAction())) return;
        Uri data = intent.getData();
        activity.setIntent(new Intent(Intent.ACTION_MAIN).setComponent(activity.getComponentName()));
        if (data == null || !scheme.equals(data.getScheme()) || !"setup".equals(data.getEncodedAuthority()) ||
            !"".equals(data.getEncodedPath()) || data.getFragment() != null || data.toString().length() > 2048) return;
        if (!data.getQueryParameterNames().equals(Collections.singleton("relay")) ||
            data.getQueryParameters("relay").size() != 1) return;
        String relay = secureRelay(data.getQueryParameter("relay"));
        if (relay == null) return;

        new AlertDialog.Builder(activity).setTitle("Use this Nest?").setMessage(relay)
            .setNegativeButton("Cancel", null)
            .setPositiveButton("Use relay", (dialog, which) -> { if (save.test(relay)) accepted.accept(relay); })
            .show();
    }

    static String secureRelay(String value) {
        if (value == null || value.length() > 512) return null;
        try {
            URI uri = new URI(value);
            if (!"wss".equals(uri.getScheme()) || uri.getHost() == null || uri.getUserInfo() != null ||
                uri.getRawQuery() != null || uri.getRawFragment() != null || uri.getPort() == 0 || uri.getPort() > 65535 ||
                uri.getRawPath().isEmpty() || uri.getRawPath().equals("/")) return null;
            return uri.toASCIIString();
        } catch (URISyntaxException e) { return null; }
    }
}
