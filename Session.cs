using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace SplitWifi {
  public sealed class Session:IDisposable {
    public CoreHost Engine;
    public Links Last;
    public bool Running {get{return Engine!=null;}}
    public ProxyLease Lease=ProxyLease.Windows();
    string token=null;
    string defaultLine="";
    int missed;
    public void Enable(Prefs p,Links l){
      if(Running)return;
      if(!p.Lines.Any(l.Ready))throw new Exception("没有可用线路。请先连接有线宽带、WiFi 或手机热点。");
      if(p.Tun&&!Shell.IsAdmin)throw new Exception("增强模式需要管理员权限。请退出后右键程序，选择“以管理员身份运行”。");
      var c=new CoreHost();
      try{
        c.Start(p,l,CoreHost.LocalPort);
        if(!c.Healthy)throw new Exception("内核端口尚未就绪。");
        var now=Net.Read(p);
        if(p.Lines.Any(line=>now.For(line).Nic.Key!=l.For(line).Nic.Key))
          throw new Exception("网络已变化。请等待重新检测后启用。");
        token=Lease.Begin(Shell.StartGuard);
        Engine=c;Last=l;missed=0;
        defaultLine=DefaultLine(p,l);
        RouterLog.Write(false,"分流","已启用"+(p.Tun?"增强模式":"系统代理")+"，默认出口 "+defaultLine+"。");
      }catch{c.Dispose();throw;}
    }
    public void Sync(Prefs p,Links next,bool edits){
      if(!Running)return;
      if(!Lease.Current(token))throw new Exception("系统代理被其他程序改动，已停止接管。");
      if(!Engine.Healthy){if(++missed>1)throw new Exception("内核端口或虚拟网卡不可用。");return;}
      missed=0;
      if(edits || next.Key!=Last.Key){
        Engine.Update(p,next,Last);
        Last=next;
        string outlet=DefaultLine(p,next);
        if(defaultLine!=outlet)RouterLog.Write(false,"分流","默认出口从 "+defaultLine+" 切换到 "+outlet+"。");
        else RouterLog.Write(false,"分流",edits?"已应用更新的规则。":"网络变化，已更新出口配置。");
        defaultLine=outlet;
      }
    }
    static string DefaultLine(Prefs prefs,Links links){
      var line=prefs.Select(prefs.Other,links);
      return line==null?"暂停连接":line.Label;
    }
    public bool Stop(){
      if(!Running)return false;
      try{
        bool restored=Lease.Restore(token);
        RouterLog.Write(false,"分流",restored?"已停用并还原系统代理。":"已停用，保留其他程序配置的代理。");
        return restored;
      }catch(Exception e){
        RouterLog.Write(true,"分流","停用时还原代理失败。"+e.Message);
        throw;
      }
      finally{Engine.Dispose();Engine=null;token=null;Last=null;}
    }
    public void Dispose(){Stop();}
    public static string SelfTest(Prefs prefs,Links links){
      var available=prefs.Lines.FirstOrDefault(x=>x.Hotspot&&links.Ready(x))??prefs.Lines.FirstOrDefault(links.Ready);
      if(available==null)throw new Exception("请先连接一条可用线路。");
      var p=prefs.Copy();p.Tun=false;
      string name=Path.GetFileName(Shell.Exe);
      p.Apps.Clear();
      p.Apps.Add(new AppRule{Exe=name,Preferred=available.Id,Fallback=false,Limit=new Limits{Download=4,Upload=2}});
      p.Other=new AppRule{Preferred=Guid.NewGuid().ToString("N"),Fallback=false};
      using(var core=new CoreHost()){
        core.Start(p,links,CoreHost.Free());
        string host=Net.ReachableSite("127.0.0.1","127.0.0.1",core.Port);
        if(host==null)throw new Exception("该线路的 HTTPS 连通性测试失败。");
        using(var socket=Net.ConnectProxy("127.0.0.1","127.0.0.1",core.Port,host)){
          for(int i=0;i<10;i++){
            Thread.Sleep(170);
            if(core.Flows().Any(f=>String.Equals(f.Exe,name,StringComparison.OrdinalIgnoreCase)&&f.Chain.StartsWith("rate_")&&f.Line==available.Label&&f.Rule=="ProcessName"))
              return "测试通过。 "+available.Label+" 的进程分流、限速和 HTTPS 连接可用。";
          }
        }
        throw new Exception("HTTPS 请求已通过，未能核实应用的限速路径。");
      }
    }
  }
}
