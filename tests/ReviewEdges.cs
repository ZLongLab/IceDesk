using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Ice;

class ReviewEdges {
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
            if(s.Time==Now.AddHours(-5))return; // readable header, incomplete directory list
            foreach(var p in s.Sizes){ w.Write(p.Key);w.Write(p.Value); }
            if(version==3202)w.Write(0);
        }
    }
    static void Isolate() {
        Local.Data=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"IceEdge-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Local.Data);
        SnapshotCache.Clear();
    }
    static void CorruptLegacy(int version) {
        Isolate();
        var good=Make(-6,true);
        Legacy(good,version);
        Legacy(Make(-5,true),version);
        var baseline=Snapshot.LatestBaselineSafe("D",2).Value;
        var bad=Make(-3,false);
        bad.Write();
        var panel=SnapshotComparer.EvaluateScanQuality(baseline,bad);
        SnapshotCache.Clear();
        var picked=Snapshot.LatestBaselineSafe("D",2).Value;
        int n=SnapshotComparer.Compare(picked,Make(0,true),1024*Local.MB).TotalIncreasedCount;
        Verify(baseline.Time==good.Time && panel.IsDegraded && bad.IsDegraded && picked.Time==good.Time && n==0,version+" truncated payload: UI degraded="+panel.IsDegraded+", persisted degraded="+bad.IsDegraded+", picked="+picked.Time.ToString("HH:mm")+", recovery alerts="+n);
    }
    static void AfterIdle(bool click) {
        Isolate();
        var clock=new FixedClock(Now);
        var mgr=new NotificationManager(null,clock);
        string jumped="none";
        mgr.FallbackClickAction=()=>jumped="fallback";
        mgr.Enqueue("A","A","Codex","A",()=>jumped="A");
        clock.Set(Now.AddSeconds(8));mgr.Tick();
        clock.Set(Now.AddMilliseconds(8500));
        mgr.Enqueue("B","B","Codex","B",()=>jumped="B");
        mgr.Enqueue("C","C","Codex","C",()=>jumped="C");
        clock.Set(Now.AddSeconds(9));
        // Anonymous OS callback for A delivered after the idle gap.
        if(click) mgr.HandleBalloonClicked(); else mgr.HandleBalloonClosed();
        string active=mgr.Active==null?"none":mgr.Active.TargetId;
        Verify(active=="B" && (!click || jumped=="fallback"),"After idle, late "+(click?"click":"close")+": active="+active+", opened="+jumped);
    }
    static void EarlyAttempt(ScanAttemptOutcome outcome,int mins) {
        Isolate();
        var sched=new ScanScheduler();
        sched.SetValidBaseline("D",Now.AddMinutes(-15),20000*Local.MB);
        sched.RecordAttempt("D",outcome,Now,null);
        var next=sched.GetNextDueForDrive("D",Now,3,false,true);
        var due=sched.GetDueDrives(new[]{"D"},Now.AddMinutes(mins),3,1024*Local.MB,null,false,true);
        Verify(next==Now.AddMinutes(mins) && due.Contains("D"),"Early scan "+outcome+": expected="+Now.AddMinutes(mins).ToString("HH:mm")+", scheduled="+next.ToString("HH:mm")+", due count="+due.Count);
    }
    static void InvalidSchedule() {
        Isolate();
        Local.Save("scan.schedule","D|9223372036854775807|0|3\r\nC|"+Now.Ticks+"|0|1\r\n");
        var sched=new ScanScheduler();
        try{
            sched.HydrateFromDisk(new[]{"C","D"});
            Verify(sched.GetOrCreate("C").LastAttemptTime==Now && sched.GetOrCreate("D").LastAttemptTime==DateTime.MinValue,"Read valid C row despite invalid D time");
        }catch(Exception e) {
            Verify(false,"Loading schedule with invalid D time threw "+e.GetType().Name);
        }
    }
    static int Main(){
        InvalidSchedule();
        foreach(int version in new[]{3201,3202})CorruptLegacy(version);
        AfterIdle(true);AfterIdle(false);
        EarlyAttempt(ScanAttemptOutcome.Failed,15);
        EarlyAttempt(ScanAttemptOutcome.Degraded,30);
        return failures==0 ? 0 : 1;
    }
}
