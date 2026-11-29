package com.bird.watcher;
public final class HostUpdatePolicyCheck {
 public static void main(String[] args){
  int checks=0;
  if(!HostUpdatePolicy.available(4)||!HostUpdatePolicy.available("Available"))throw new AssertionError("actual numeric and legacy string available states");checks++;
  for(Object state:new Object[]{null,0,1,2,3,5,4.1,true,"Current"}){if(HostUpdatePolicy.available(state))throw new AssertionError("invalid available state");checks++;}
  if(!HostUpdatePolicy.notChecked(null)||!HostUpdatePolicy.notChecked(0)||HostUpdatePolicy.notChecked(4))throw new AssertionError("unknown state");checks++;
  for(String version:new String[]{null,"","Unknown","Not reported"}){if(!HostUpdatePolicy.unknownVersion(version))throw new AssertionError("unknown version");checks++;}
  if(HostUpdatePolicy.unknownVersion("1.0.28"))throw new AssertionError("reported version");checks++;
  System.out.println("Host update wire policy checks passed: "+checks);
 }
}
