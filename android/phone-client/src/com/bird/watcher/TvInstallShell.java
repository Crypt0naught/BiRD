package com.bird.watcher;

import java.io.BufferedReader;
import java.io.IOException;
import java.io.InputStream;
import java.io.InputStreamReader;
import java.nio.charset.StandardCharsets;

final class TvInstallShell {
    private static final String STATUS="BiRD ADB status: ";
    private static final int MAX_RESPONSE=32768;

    static String withStatus(String command){
        return command+"; printf '\\n"+STATUS+"%s\\n' \"$?\"";
    }

    static final class Result {
        final String output;
        final int exitCode;
        Result(String output,int exitCode){this.output=output;this.exitCode=exitCode;}
    }

    static Result read(InputStream input)throws IOException{
        // libadb can wait indefinitely for EOF after delivering the final response.
        BufferedReader reader=new BufferedReader(new InputStreamReader(input,StandardCharsets.UTF_8));
        StringBuilder output=new StringBuilder(),line=new StringBuilder();
        for(int i=0;i<MAX_RESPONSE;i++){
            int next=reader.read();
            if(next<0)throw new IOException("The TV closed the command before confirming it.");
            if(next!='\n'){line.append((char)next);continue;}
            String value=line.toString();
            if(value.startsWith(STATUS)){
                String status=value.substring(STATUS.length()).trim();
                if(!status.matches("[0-9]{1,3}"))throw new IOException("Unexpected command status from the TV.");
                return new Result(output.toString(),Integer.parseInt(status));
            }
            output.append(value).append('\n');
            line.setLength(0);
        }
        throw new IOException("Unexpected response from the TV.");
    }
}
