/* Generated from ui/birdseye.json; run Sync-BRDBirdsEyeAssets.ps1. */
window.BirdEyeDesign={
  "format": 1,
  "rowHeight": 50,
  "nameFontPoints": 10,
  "versionFontPoints": 8.5,
  "columns": [
    { "key": "online", "width": 28, "icon": "status-dot" },
    { "key": "machine", "width": 0, "icon": null },
    { "key": "viewers", "width": 38, "icon": "eye-count" },
    { "key": "activity", "width": 42, "icon": "codex-or-cli" },
    { "key": "notice", "width": 26, "icon": "attention-failure-disconnect" },
    { "key": "local", "width": 36, "icon": "verified-lan" }
  ],
  "labels": {
    "title": "Bird's Eye",
    "search": "Find a machine",
    "versionPrefix": "v",
    "offlineVersionPrefix": "Last ",
    "unknownVersion": "Host version not reported",
    "unknownViewers": "Unavailable",
    "verifiedLocal": "LAN"
  },
  "themes": {
    "light": { "background": "#F5F7FB", "text": "#1B2434", "muted": "#4E5B70", "selection": "#E9F2FF", "online": "#23784F", "border": "#D7DFEB", "attention": "#9A6200", "failure": "#B63030" },
    "dark": { "background": "#20242C", "text": "#E8EDF6", "muted": "#B3BED0", "selection": "#293F5E", "online": "#78D7A7", "border": "#414B5D", "attention": "#F6BD58", "failure": "#FF8585" }
  },
  "semantics": {
    "hostVersionSource": "host-report-or-authenticated-host-status",
    "offlineVersion": "last-reported",
    "missingVersion": "unknown",
    "missingViewerCount": "unknown-never-zero",
    "presenceFreshnessSeconds": 20,
    "presenceClock": "local-monotonic-since-inventory-receipt",
    "localIndicator": "identity-verified-same-subnet-route-only",
    "unverifiedLocalRoute": "unknown-never-inferred-cloud",
    "activityGlow": "fresh-persistent-codex-connection-only",
    "transferLine": "fresh-host-reported-transfer-only",
    "reducedMotion": "steady-transfer-line",
    "viewerAction": "inspect-viewers-without-opening-desktop",
    "tv": "view-only-existing-capabilities"
  }
};
