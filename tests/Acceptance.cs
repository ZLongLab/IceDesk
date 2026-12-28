using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Web.Script.Serialization;
using System.Windows;
using Ice;
using F = System.Windows.Forms;

// Independent acceptance cases. Synthetic inputs, no OS notifications and no live scanners.
class Acceptance {
    static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    static int failures, checks;
    static void Check(string name, bool passed, string observed) {
        checks++;
        if (!passed) failures++;
        Console.WriteLine((passed ? "PASS " : "FAIL ") + name + " | " + observed);
    }
    static string Event(string type, object payload) {
        return Json.Serialize(new {timestamp=DateTime.UtcNow.ToString("o"), type=type, payload=payload});
    }
    static string Reply(string id) {
        string body=Json.Serialize(new[]{new {
            questionItemId=Json.Serialize(new[]{"request_user_input_async", id, "0"}),answer="ok"
        }});
        return Message("<send_user_message_question_reply>\n"+body+"\n</send_user_message_question_reply>");
    }
    static string Message(string text) {
        return Event("response_item",new {type="message",role="user",content=new[]{new {type="input_text",text=text}}});
    }
    static Tail Start() {
        var tail=new Tail();
        tail.Accept(Event("event_msg",new {type="task_started",turn_id="T"}));
        return tail;
    }
    static void Ask(Tail t,string id) {
        t.Accept(Event("response_item",new {type="function_call",name="request_user_input_async",call_id=id}));
        t.Accept(Event("response_item",new {type="function_call_output",call_id=id,output="{\"accepted\":true}"}));
    }
    static void TraceReplies() {
        var t=Start(); Ask(t,"call_A"); Ask(t,"call_B");
        Check("A1 ack leaves questions pending", t.Item.PendingCount==2, "pending="+t.Item.PendingCount);
        t.Accept(Reply("call_B"));
        Check("A2 out-of-order reply B", t.Item.PendingCount==1, "pending="+t.Item.PendingCount);
        t.Accept(Reply("call_A"));
        Check("A3 both answered", t.Item.PendingCount==0 && t.Item.State=="运行中", "pending="+t.Item.PendingCount);
        var u=Start(); Ask(u,"call_C"); u.Accept(Reply("call_C"));
        Check("A4 single reply",u.Item.PendingCount==0,"pending="+u.Item.PendingCount);
        var v=Start(); Ask(v,"call_D"); v.Accept(Event("response_item",new{type="message",role="user",content="<send_user_message_question_reply_book>example"}));
        Check("A5 invalid envelope ignored",v.Item.PendingCount==1,"pending="+v.Item.PendingCount);
    }
    static Snapshot Make(int offset,int size) {
        var s=new Snapshot{Time=DateTime.Now.AddHours(offset),Drive=@"D:\",Total=100000*Local.MB,Free=20000*Local.MB,Files=60000};
        s.Sizes[@"D:\"]=size*Local.MB;
        for(int i=1;i<=36;i++)s.Sizes[@"D:\Dir"+i]=Local.MB;
        return s;
    }
    static void Disks() {
        var good=Make(-4,10000);var bad=Make(-2,1000);var restored=Make(-1,10000);
        good.Sizes[@"D:\project"]=9000*Local.MB;
        restored.Sizes[@"D:\project"]=9000*Local.MB;
        // This models DrivePanel.StartScan as delivered: persist first, evaluate second.
        good.Write();bad.Write();
        var qa=SnapshotComparer.EvaluateScanQuality(good,bad);
        var latest=Snapshot.LatestSafe("D",2).Value;
        Check("B1 quality detection",qa.IsDegraded,"degraded="+qa.IsDegraded);
        var n=SnapshotComparer.Compare(latest,restored,1024*Local.MB).TotalIncreasedCount;
        Check("B2 recovered scan vs latest baseline",n==0,"alerts="+n);
        var old=Make(-2,1000);old.FormatVersion=3201;old.Skips=9;
        var report=SnapshotComparer.Compare(old,restored,1024*Local.MB);
        Check("B3 legacy unknown coverage excluded from definite alerts",report.TotalIncreasedCount==0,
            "alerts="+report.TotalIncreasedCount+" warning="+report.LegacyBaselineWarning);
    }
    static Turn T(string id,string title,bool wait) {
        return new Turn{Title=title,Id=id,Key="t",Start=DateTime.Now,LastEvent=DateTime.Now,LastProgress=DateTime.Now,
            State=wait?"等待确认":"运行中",PendingCount=wait?1:0};
    }
    static void Notices() {
        var clock=new FixedClock(DateTime.Now);var mgr=new NotificationManager(null,clock);
        foreach(string id in new[]{"A","B","C"})mgr.Enqueue(id,id,"Codex",id,null);
        clock.Set(clock.Now.AddSeconds(8));mgr.Tick();
        string before=mgr.Active==null?"none":mgr.Active.TargetId;
        // The presenter sends a delayed close callback for A after its timer has already fired.
        mgr.HandleBalloonClosed();
        string after=mgr.Active==null?"none":mgr.Active.TargetId;
        Check("C1 late close must not skip B",after=="B","before="+before+" after="+after);
        var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
        MainApp.Tray=new F.NotifyIcon{ContextMenuStrip=new F.ContextMenuStrip()};
        var manager=MainApp.Notifications=new NotificationManager(null);
        var w=new Widget(new AppRuntime{EnableAutoTimers=false,ShowDialogs=false,Notifications=manager});
        w.Window.Hide();
        Action<Turn[]> push=turns=>w.UpdateFromPoll(new SessionPollResult{Turns=turns.ToList(),Accessible=true});
        push(new[]{T("A","demo",true)});manager.HandleBalloonClosed();
        push(new[]{T("A","demo",false)});push(new[]{T("A","demo",true)});
        int count=manager.GetRecentHistory().Count;
        Check("C2 two separate waits in one turn",count==2,"notices="+count);
        manager.HandleBalloonClosed();
        push(new[]{T("B","meeting1",true),T("C","PRIVATE-EXAMPLE",true)});
        foreach(F.ToolStripItem m in MainApp.Tray.ContextMenuStrip.Items)
            if(m.Text!=null && m.Text.Contains("切换答辩隐私模式"))m.PerformClick();
        manager.HandleBalloonClosed();
        Check("C3 privacy suppresses queued notification",Local.Read("widget.privacy")=="1" && manager.Active==null,
            "privacy="+Local.Read("widget.privacy")+" queued title visible="+(manager.Active!=null && manager.Active.Detail.Contains("PRIVATE-EXAMPLE")));
        MainApp.Quitting=true;w.Window.Close();MainApp.Tray.Dispose();app.Shutdown();
    }
    [STAThread] static int Main() {
        Local.Data=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"qa-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Local.Data);
        TraceReplies();Disks();Notices();
        Console.WriteLine("Total "+checks+"; passed "+(checks-failures)+"; failed "+failures);
        return failures==0?0:1;
    }
}
