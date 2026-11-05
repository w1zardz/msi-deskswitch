using System;
using System.Collections.Generic;

internal sealed class FakeUtilityHost : IGoXlrUtilityHost {
    public bool Driver=true, Reachable=true, FailRestart;
    public List<string> Serials=new List<string>();
    public int Restarts, StatusCalls;
    // Serial that Utility reports after a restart (null keeps the current list).
    public string AfterRestart;
    public bool DriverSeesGoXlr() {return Driver;}
    public GoXlrMixer[] Mixers(int port) {
        StatusCalls++;
        if(!Reachable) throw new Exception("offline");
        var result=new List<GoXlrMixer>();
        foreach(var serial in Serials) result.Add(new GoXlrMixer {Serial=serial,Name="GoXLR",Headphones=100});
        return result.ToArray();
    }
    public void Restart(int port) {
        Restarts++;
        if(FailRestart) throw new Exception("boom");
        if(AfterRestart!=null) Serials.Add(AfterRestart);
    }
}

internal static class GoXlrUtilityWatchdogTests {
    static int count;
    static DateTime clock=new DateTime(2026,11,5,12,0,0,DateTimeKind.Utc);
    static readonly List<string> logs=new List<string>();
    static void Check(bool condition,string message) {if(!condition) throw new Exception(message); count++;}
    static GoXlrUtilityWatchdog Create(FakeUtilityHost host) {
        return new GoXlrUtilityWatchdog(host,delegate(string m){logs.Add(m);},delegate {return clock;},
            TimeSpan.FromSeconds(20),TimeSpan.FromSeconds(10),TimeSpan.FromSeconds(30),TimeSpan.FromMinutes(3));
    }
    static void Advance(int seconds) {clock=clock.AddSeconds(seconds);}

    static void ColdBootArrival() {
        // Windows booted with USB on the Mac: driver sees GoXLR later, Utility never loads it.
        var host=new FakeUtilityHost {AfterRestart="S1"};
        var dog=Create(host);
        dog.DeviceChanged();
        Check(!dog.Due,"Checked before the USB device settled.");
        Check(dog.Check("S1",14564)==GoXlrWatchdogResult.Waiting && host.StatusCalls==0,"Early check touched Utility.");
        Advance(20);
        Check(dog.Check("S1",14564)==GoXlrWatchdogResult.Waiting && host.Restarts==0,"Restarted on the first miss.");
        Advance(10);
        Check(dog.Check("S1",14564)==GoXlrWatchdogResult.Restarted && host.Restarts==1,"Missed device did not restart Utility.");
        Advance(10);
        Check(!dog.Due,"Post-restart check came too early.");
        Advance(20);
        Check(dog.Check("S1",14564)==GoXlrWatchdogResult.Healthy && !dog.Pending,"Recovered Utility was not accepted.");
        Check(host.Restarts==1,"Healthy Utility restarted again.");
    }
    static void HealthyNeverRestarts() {
        var host=new FakeUtilityHost(); host.Serials.Add("S1");
        var dog=Create(host); dog.DeviceChanged(); Advance(20);
        Check(dog.Check("S1",14564)==GoXlrWatchdogResult.Healthy && host.Restarts==0,"Loaded GoXLR caused a restart.");
        Check(dog.Check("S1",14564)==GoXlrWatchdogResult.Idle,"Watchdog kept polling after success.");
        // Without a selected serial any loaded mixer counts.
        dog.DeviceChanged(); Advance(20);
        Check(dog.Check("",14564)==GoXlrWatchdogResult.Healthy,"Unselected serial ignored a loaded mixer.");
    }
    static void UsbOnMac() {
        var host=new FakeUtilityHost {Driver=false};
        var dog=Create(host); dog.DeviceChanged(); Advance(20);
        Check(dog.Check("S1",14564)==GoXlrWatchdogResult.Absent && host.StatusCalls==0 && host.Restarts==0,"Absent GoXLR touched Utility.");
        Check(!dog.Pending,"Absent GoXLR kept the watchdog active.");
    }
    static void UtilityClosed() {
        var host=new FakeUtilityHost {Reachable=false};
        var dog=Create(host); dog.DeviceChanged(); Advance(20);
        Check(dog.Check("S1",14564)==GoXlrWatchdogResult.Unreachable && host.Restarts==0,"Closed Utility was started by DeskSwitch.");
    }
    static void GivesUpAfterOneRestart() {
        var host=new FakeUtilityHost();
        var dog=Create(host); dog.DeviceChanged();
        Advance(20); dog.Check("S1",14564); Advance(10);
        Check(dog.Check("S1",14564)==GoXlrWatchdogResult.Restarted,"Expected one restart.");
        Advance(30);
        Check(dog.Check("S1",14564)==GoXlrWatchdogResult.GaveUp && host.Restarts==1 && !dog.Pending,"Restart loop after a failed recovery.");
        // A new arrival inside the cooldown does not restart again.
        dog.DeviceChanged(); Advance(20); dog.Check("S1",14564); Advance(10);
        Check(dog.Check("S1",14564)==GoXlrWatchdogResult.GaveUp && host.Restarts==1,"Cooldown did not limit restarts.");
        // After the cooldown a new arrival may restart once more.
        Advance(180); dog.DeviceChanged(); Advance(20); dog.Check("S1",14564); Advance(10);
        Check(dog.Check("S1",14564)==GoXlrWatchdogResult.Restarted && host.Restarts==2,"Cooldown blocked a later arrival forever.");
    }
    static void RestartFailure() {
        var host=new FakeUtilityHost {FailRestart=true};
        var dog=Create(host); dog.DeviceChanged(); Advance(20); dog.Check("S1",14564); Advance(10);
        Check(dog.Check("S1",14564)==GoXlrWatchdogResult.GaveUp && !dog.Pending,"Restart failure was not reported.");
    }
    static void Parsing() {
        Check(GoXlrUtilityHost.ArgumentsAfterProgram("\"C:\\A B\\goxlr-daemon.exe\" --config \"C:\\x y\\s.json\"")=="--config \"C:\\x y\\s.json\"","Quoted program arguments were lost.");
        Check(GoXlrUtilityHost.ArgumentsAfterProgram("C:\\goxlr-daemon.exe --config a")=="--config a","Unquoted program arguments were lost.");
        Check(GoXlrUtilityHost.ArgumentsAfterProgram("\"C:\\goxlr-daemon.exe\"")=="","Program without arguments produced garbage.");
        Check(GoXlrUtilityHost.ArgumentsAfterProgram(null)=="","Missing command line produced garbage.");
        Check(GoXlrUtilityHost.CountInterfaces("\\\\?\\usb#a\0\\\\?\\usb#b\0\0".ToCharArray())==2,"Interface list count is wrong.");
        Check(GoXlrUtilityHost.CountInterfaces("\0".ToCharArray())==0,"Empty interface list counted a device.");
    }
    public static int Main() {
        try {ColdBootArrival(); HealthyNeverRestarts(); UsbOnMac(); UtilityClosed(); GivesUpAfterOneRestart(); RestartFailure(); Parsing();
            Console.WriteLine("GoXLR watchdog: "+count+" checks passed."); return 0;}
        catch(Exception error) {Console.Error.WriteLine(error); return 1;}
    }
}
