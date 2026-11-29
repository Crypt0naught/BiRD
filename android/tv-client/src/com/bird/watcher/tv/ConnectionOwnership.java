package com.bird.watcher.tv;

/** Pure ownership decisions; callers serialize identity/session mutation with
 * their auth lock. No network, Android or UI dependencies. */
final class ConnectionOwnership {
    static boolean current(long authorizedEpoch,long expectedEpoch,long actualEpoch,
            Object session,Object currentSession,Object wire,Object currentWire,
            int generation,int currentGeneration){
        return authorizedEpoch==expectedEpoch&&expectedEpoch==actualEpoch&&session!=null&&
            session==currentSession&&wire!=null&&wire==currentWire&&generation==currentGeneration;
    }
    static final class Selection {
        private int value;
        synchronized int incrementAndGet(){return ++value;}
        synchronized int get(){return value;}
        synchronized boolean runIfCurrent(int ticket,Runnable commit){if(ticket!=value)return false;commit.run();return true;}
    }
}
