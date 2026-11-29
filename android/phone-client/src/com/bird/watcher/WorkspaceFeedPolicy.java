package com.bird.watcher;

import java.util.UUID;

/** Feed UI has no host input authority. Only explicit, account-authenticated replies can mutate Nest. */
final class WorkspaceFeedPolicy {
    static boolean feed(String kind){return "birdbox".equals(kind)||"codex-activity".equals(kind);}
    static String readOperation(String kind){if(!feed(kind))throw new IllegalArgumentException("Unknown workspace feed");return "birdbox".equals(kind)?"message-feed":"activity-feed";}
    static boolean human(String role){return "User".equals(role)||"Admin".equals(role);}
    static boolean rejected(String op,int status){return "message-reply".equals(op)&&(status==400||status==401||status==403||status==404);}
    static String uuid(String raw){if(raw==null||!raw.matches("(?i)[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}")||raw.equals("00000000-0000-0000-0000-000000000000"))throw new IllegalArgumentException("Supply the original message, participant and send UUID");return UUID.fromString(raw).toString();}
    static void text(String value){if(value==null||value.trim().isEmpty()||value.length()>4096)throw new IllegalArgumentException("Reply must contain 1–4096 characters");for(int i=0;i<value.length();i++){char c=value.charAt(i);if(Character.isISOControl(c)&&c!='\r'&&c!='\n'&&c!='\t')throw new IllegalArgumentException("Reply contains unsupported control characters");}}
}
