using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Ice;

class UpgradeChecks {
    static int failures;
    static readonly DateTime Now = new DateTime(2026,12,28,17,0,0);
    static void Verify(bool ok,string msg) {
        if(!ok) failures++;
        Console.WriteLine((ok ? "PASS " : "FAIL ") + msg);
    }
    static Snapshot Make(int hours,bool complete) {
        var s=new Snapshot{Drive=@"D:\", Time=Now.AddHours(hours), Total=100000*Local.MB, Free=20000*Local.MB, Files=60000};
        s.Sizes[@"D:\"]=(complete?10000L:1000L)*Local.MB;
        for(int i=1;i<=40;i++) s.Sizes[@"D:\Dir"+i]=25*Local.MB;
        if(complete) s.Sizes[@"D:\project"]=9000*Local.MB;
        return s;
    }
    static void Legacy(Snapshot s,int version) {
        string file=Local.FileAt("D-"+s.Time.ToString("yyyyMMdd-HHmmssfff")+".ice");
        using(var f=File.Create(file))
        using(var z=new GZipStream(f,CompressionLevel.Fastest))
        using(var w=new BinaryWriter(z)){
            w.Write(version);w.Write(s.Drive);w.Write(s.Time.Ticks);w.Write(s.Free);w.Write(s.Total);w.Write(s.Files);
            w.Write(0);w.Write(0);
            if(version==3202){
                w.Write(5000L);w.Write(0L);w.Write(0);w.Write(0);w.Write("");w.Write(false);
            }
            w.Write(0);w.Write(s.Sizes.Count);
            foreach(var p in s.Sizes){ w.Write(p.Key);w.Write(p.Value); }
            if(version==3202)w.Write(0);
        }
    }
    static void CheckMigration(int version){
        Local.Data=Path.Combine(Path.GetTempPath(),"IceUpgrade-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Local.Data);
        Snapshot good=Make(-6,true),bad=Make(-3,false),restored=Make(0,true);
        if(version==3203)good.Write();else Legacy(good,version);
        var baseline=Snapshot.LatestBaselineSafe("D",2).Value;
        bad.Write();
        var panelDecision=SnapshotComparer.EvaluateScanQuality(baseline,bad);
        var next=Snapshot.LatestBaselineSafe("D",2).Value;
        int n=SnapshotComparer.Compare(next,restored,1024*Local.MB).TotalIncreasedCount;
        Verify(panelDecision.IsDegraded && next.Time==good.Time && n==0,version+" -> 3203: UI quality degraded="+panelDecision.IsDegraded+", persisted degraded="+bad.IsDegraded+", recovery alerts="+n);
    }
    static void DelayedCallback(){
        var clock=new FixedClock(Now);
        var mgr=new NotificationManager(null,clock);
        foreach(var key in new[]{"A","B","C"})mgr.Enqueue(key,key,"Codex",key,null);
        clock.Set(Now.AddSeconds(8));mgr.Tick();
        clock.Set(Now.AddSeconds(11));mgr.Tick();
        // Simulated late close of A, 3 seconds after timer advancement.
        mgr.HandleBalloonClosed();
        string active=mgr.Active==null?"none":mgr.Active.TargetId;
        Verify(active=="B","A delayed close 3s: active="+active);
    }
    // Exercise the actual panel timer calculation with its normal polling disabled.
    // Reproduce the state created when C succeeds but the scheduled D scan is degraded.
    static void ScheduleAfterDegradation(){
        Local.Data=Path.Combine(Path.GetTempPath(),"IceTimeQA-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Local.Data);
        var application=new System.Windows.Application{ShutdownMode=System.Windows.ShutdownMode.OnExplicitShutdown};
        MainApp.Tray=new System.Windows.Forms.NotifyIcon{ContextMenuStrip=new System.Windows.Forms.ContextMenuStrip()};
        var panel=new DrivePanel(true,new AppRuntime{Clock=new FixedClock(Now),EnableAutoTimers=false,
            Drives=new MockDriveProvider(),Power=new MockPowerProvider(),ShowDialogs=false});
        var type=panel.GetType();
        var flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
        var latest=(System.Collections.Generic.Dictionary<string,Snapshot>)type.GetField("_latest",flags).GetValue(panel);
        latest["C"]=new Snapshot{Drive=@"C:\",Time=Now,Free=50000L*Local.MB};
        latest["D"]=new Snapshot{Drive=@"D:\",Time=Now.AddHours(-4),Free=20000L*Local.MB};
        panel.Scheduler.RecordAttempt("C",ScanAttemptOutcome.Succeeded,Now,latest["C"]);
        panel.Scheduler.SetValidBaseline("D",Now.AddHours(-4),20000L*Local.MB);
        panel.Scheduler.RecordAttempt("D",ScanAttemptOutcome.Degraded,Now,null);
        type.GetMethod("ComputeNext",flags).Invoke(panel,null);
        var next=(DateTime)type.GetField("_next",flags).GetValue(panel);
        var dueNow=panel.Scheduler.GetDueDrives(new[]{"C","D"},Now,3,1024L*Local.MB,new MockDriveProvider(),false,true);
        var dueAtRetry=panel.Scheduler.GetDueDrives(new[]{"C","D"},next,3,1024L*Local.MB,new MockDriveProvider(),false,true);
        Verify(next>Now && dueNow.Count==0 && dueAtRetry.SequenceEqual(new[]{"D"}),
            "After degraded D: now="+Now.ToString("HH:mm")+", next="+next.ToString("HH:mm")+", retryDrives="+string.Join(",",dueAtRetry));
        MainApp.Quitting=true;panel.Window.Close();MainApp.Tray.Dispose();application.Shutdown();
    }
    [STAThread] static int Main(){
        foreach(int version in new[]{3201,3202,3203})CheckMigration(version);
        DelayedCallback();
        ScheduleAfterDegradation();
        return failures==0 ? 0 : 1;
    }
}
