using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;

// GoXLR Utility on Windows initialises GoXLR audio itself. When Windows boots while the
// MSI KVM gives USB to the Mac, Utility starts with no device and may never pick up the
// GoXLR that arrives later: the driver sees it, Utility shows no mixers, there is no sound.
// Restarting Utility with its own command line is the confirmed recovery; do it once per
// arrival, only when the driver sees GoXLR and a running Utility does not.
internal interface IGoXlrUtilityHost {
    bool DriverSeesGoXlr();
    // Throws when Utility is not reachable.
    GoXlrMixer[] Mixers(int port);
    void Restart(int port);
}

internal enum GoXlrWatchdogResult { Idle, Waiting, Absent, Unreachable, Healthy, Restarted, GaveUp }

internal sealed class GoXlrUtilityWatchdog {
    readonly object gate=new object();
    readonly IGoXlrUtilityHost host;
    readonly Func<DateTime> now;
    readonly Action<string> log;
    readonly TimeSpan settle,confirm,afterRestart,cooldown;
    bool pending,restartedThisArrival;
    int strikes;
    DateTime dueUtc;
    DateTime lastRestartUtc=DateTime.MinValue;
    int running;
    public GoXlrUtilityWatchdog(IGoXlrUtilityHost value,Action<string> logger) :
        this(value,logger,delegate {return DateTime.UtcNow;},TimeSpan.FromSeconds(20),TimeSpan.FromSeconds(10),TimeSpan.FromSeconds(30),TimeSpan.FromMinutes(3)) { }
    internal GoXlrUtilityWatchdog(IGoXlrUtilityHost value,Action<string> logger,Func<DateTime> clock,TimeSpan settleDelay,TimeSpan confirmDelay,TimeSpan restartDelay,TimeSpan restartCooldown) {
        host=value; log=logger; now=clock;
        settle=settleDelay; confirm=confirmDelay; afterRestart=restartDelay; cooldown=restartCooldown;
    }
    // USB arrival/removal, resume, or start: check again after the device settles.
    public void DeviceChanged() {
        lock(gate) {pending=true; strikes=0; restartedThisArrival=false; dueUtc=now()+settle;}
    }
    internal bool Pending { get { lock(gate) {return pending;} } }
    public bool Due { get { lock(gate) {return pending && now()>=dueUtc;} } }
    // Runs blocking HTTP/process work: call off the UI thread. Overlapping calls are skipped.
    public GoXlrWatchdogResult Check(string serial,int port) {
        if(Interlocked.CompareExchange(ref running,1,0)!=0) return GoXlrWatchdogResult.Waiting;
        try {return CheckCore(serial??"",port);}
        finally {Interlocked.Exchange(ref running,0);}
    }
    GoXlrWatchdogResult CheckCore(string serial,int port) {
        lock(gate) {
            if(!pending) return GoXlrWatchdogResult.Idle;
            if(now()<dueUtc) return GoXlrWatchdogResult.Waiting;
        }
        if(!host.DriverSeesGoXlr()) {
            // USB is on the Mac or the device failed to enumerate (code 43 needs a replug).
            lock(gate) {pending=false;}
            return GoXlrWatchdogResult.Absent;
        }
        GoXlrMixer[] mixers;
        try {mixers=host.Mixers(port);}
        catch(Exception error) {
            // Not running or closed by the owner: DeskSwitch never starts Utility on its own.
            lock(gate) {pending=false;}
            log("GoXLR watchdog: драйвер видит GoXLR, Utility не отвечает — не трогаю. "+error.Message);
            return GoXlrWatchdogResult.Unreachable;
        }
        bool loaded=false;
        foreach(var mixer in mixers) if(serial.Length==0 || mixer.Serial==serial) loaded=true;
        if(loaded) {
            lock(gate) {pending=false;}
            return GoXlrWatchdogResult.Healthy;
        }
        lock(gate) {
            strikes++;
            if(strikes<2) {dueUtc=now()+confirm; return GoXlrWatchdogResult.Waiting;}
            if(restartedThisArrival || (lastRestartUtc!=DateTime.MinValue && now()-lastRestartUtc<cooldown)) {
                pending=false;
                log("GoXLR watchdog: после перезапуска Utility всё ещё не видит GoXLR. Нужна ручная проверка (переподключить USB GoXLR).");
                return GoXlrWatchdogResult.GaveUp;
            }
        }
        log("GoXLR watchdog: драйвер видит GoXLR, Utility — нет (mixers="+mixers.Length+"). Перезапускаю Utility.");
        try {host.Restart(port);}
        catch(Exception error) {
            lock(gate) {pending=false; lastRestartUtc=now();}
            log("GoXLR watchdog: перезапуск Utility не удался: "+error.Message);
            return GoXlrWatchdogResult.GaveUp;
        }
        lock(gate) {
            restartedThisArrival=true; lastRestartUtc=now(); strikes=1;
            dueUtc=now()+afterRestart;
        }
        log("GoXLR watchdog: Utility перезапущена, проверю снова через "+(int)afterRestart.TotalSeconds+" с.");
        return GoXlrWatchdogResult.Restarted;
    }
}

internal sealed class GoXlrUtilityHost : IGoXlrUtilityHost {
    // Interface class registered by the TC-Helicon driver; the same one Utility polls.
    static Guid GoXlrInterface=new Guid("024D0372-641F-4B7B-8140-F4DFE458C982");
    [DllImport("cfgmgr32.dll",CharSet=CharSet.Unicode)]
    static extern int CM_Get_Device_Interface_List_SizeW(out uint length,ref Guid guid,string device,uint flags);
    [DllImport("cfgmgr32.dll",CharSet=CharSet.Unicode)]
    static extern int CM_Get_Device_Interface_ListW(ref Guid guid,string device,char[] buffer,uint length,uint flags);
    const string DaemonName="goxlr-daemon";
    readonly Action<string> log;
    public GoXlrUtilityHost(Action<string> logger) {log=logger;}

    public bool DriverSeesGoXlr() {
        for(int attempt=0;attempt<3;attempt++) {
            uint length;
            if(CM_Get_Device_Interface_List_SizeW(out length,ref GoXlrInterface,null,0)!=0) return false;
            if(length<=1) return false;
            var buffer=new char[length];
            int result=CM_Get_Device_Interface_ListW(ref GoXlrInterface,null,buffer,length,0);
            if(result==0x1A) continue; // CR_BUFFER_SMALL: list changed between calls.
            if(result!=0) return false;
            return CountInterfaces(buffer)>0;
        }
        return false;
    }
    internal static int CountInterfaces(char[] buffer) {
        int count=0,start=0;
        for(int i=0;i<buffer.Length;i++) {
            if(buffer[i]!='\0') continue;
            if(i>start) count++;
            start=i+1;
        }
        return count;
    }
    public GoXlrMixer[] Mixers(int port) {
        return new GoXlrApi(port).GetMixers(new GoXlrOperation());
    }
    // Splits "\"C:\\path\\goxlr-daemon.exe\" --config \"x\"" into the arguments after the program.
    internal static string ArgumentsAfterProgram(string commandLine) {
        if(String.IsNullOrEmpty(commandLine)) return "";
        string line=commandLine.TrimStart();
        int end;
        if(line.StartsWith("\"")) {
            end=line.IndexOf('"',1);
            if(end<0) return "";
            end++;
        } else {
            end=line.IndexOf(' ');
            if(end<0) return "";
        }
        return line.Substring(end).Trim();
    }
    static string CommandLine(int processId) {
        using(var searcher=new ManagementObjectSearcher("SELECT CommandLine FROM Win32_Process WHERE ProcessId="+processId))
        using(var results=searcher.Get()) {
            foreach(ManagementObject item in results) {
                using(item) {return Convert.ToString(item["CommandLine"]);}
            }
        }
        return null;
    }
    public void Restart(int port) {
        int session=Process.GetCurrentProcess().SessionId;
        var candidates=new List<Process>();
        foreach(var process in Process.GetProcessesByName(DaemonName)) {
            if(process.SessionId==session) candidates.Add(process); else process.Dispose();
        }
        if(candidates.Count!=1) {
            foreach(var process in candidates) process.Dispose();
            throw new Exception("ожидался один "+DaemonName+" в текущем сеансе, найдено "+candidates.Count+".");
        }
        using(var daemon=candidates[0]) {
            string exe=daemon.MainModule.FileName;
            string line=CommandLine(daemon.Id);
            if(line==null) throw new Exception("не удалось прочитать командную строку "+DaemonName+".");
            string arguments=ArgumentsAfterProgram(line);
            try {new GoXlrApi(port).StopDaemon(new GoXlrOperation());}
            catch(Exception) { } // The daemon may close the connection while stopping.
            if(!daemon.WaitForExit(8000)) {
                daemon.Kill();
                if(!daemon.WaitForExit(4000)) throw new Exception(DaemonName+" не завершился.");
            }
            log("GoXLR watchdog: запуск "+exe+" "+arguments);
            var start=new ProcessStartInfo(exe,arguments) {UseShellExecute=false,WorkingDirectory=Path.GetDirectoryName(exe)};
            using(Process.Start(start)) { }
        }
    }
}
