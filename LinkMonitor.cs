using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace SplitWifi {
  public sealed class LinkMonitor {
    sealed class ProbeState {
      public string Identity;
      public DateTime LastChecked, NextCheck;
      public HotspotAddress Verified;
      public int Failures;
      public string Detail="";
    }

    const int HealthySeconds=45;
    const int RetrySeconds=4;
    readonly Func<Prefs,Links> read;
    readonly Func<Line,Nic,HotspotAddress,ProbeResult> verify;
    readonly Func<DateTime> now;
    readonly Action<bool,string,string> log;
    readonly Dictionary<string,ProbeState> cache=new Dictionary<string,ProbeState>();
    readonly Dictionary<string,string> logged=new Dictionary<string,string>();

    public LinkMonitor():this(Net.Read,Net.VerifyHotspot,()=>DateTime.UtcNow,RouterLog.Write) {}
    internal LinkMonitor(Func<Prefs,Links> read,Func<Line,Nic,HotspotAddress,ProbeResult> verify,Func<DateTime> now,
        Action<bool,string,string> log) {
      this.read=read;
      this.verify=verify;
      this.now=now;
      this.log=log;
    }

    static string Identity(Line line,Link link) {
      return link.Nic.Key+"|"+line.Port;
    }

    public Links Check(Prefs prefs,bool force,bool networkChanged=false) {
      var current=read(prefs);
      var due=new List<Line>();
      var hotspots=prefs.Lines.Where(l=>l.Hotspot).ToList();
      var time=now();
      foreach(var line in hotspots){
        var link=current.For(line);
        if(link.Nic.Reason!="" || link.Nic.HotspotAddresses.Count==0){
          cache.Remove(line.Id);
          continue;
        }
        string identity=Identity(line,link);
        ProbeState state;
        if(!cache.TryGetValue(line.Id,out state) || state.Identity!=identity) {
          state=new ProbeState{Identity=identity};
          cache[line.Id]=state;
        }
        if(force || time>=state.NextCheck || (networkChanged && time-state.LastChecked>=TimeSpan.FromSeconds(2)))
          due.Add(line);
      }

      if(due.Count>0) {
        var before=current;
        var states=due.Select(line=>cache[line.Id]).ToArray();
        var results=new ProbeResult[due.Count];
        Parallel.For(0,due.Count,i=>{
          var line=due[i];
          try{results[i]=verify(line,before.For(line).Nic,states[i].Verified);}
          catch(Exception e){results[i]=new ProbeResult(null,"检测中断（"+e.GetType().Name+"）");}
        });
        current=read(prefs);
        for(int i=0;i<due.Count;i++){
          var line=due[i];
          var latest=current.For(line);
          var state=states[i];
          if(latest.Nic.Reason!="" || Identity(line,latest)!=state.Identity){
            cache.Remove(line.Id);
            log(false,"热点",line.Label+" 检测期间网络或地址发生变化，将重新验证。");
            continue;
          }
          var result=results[i];
          state.LastChecked=now();
          state.Detail=result.Detail;
          if(result.Verified!=null){
            state.Verified=result.Verified;
            state.Failures=0;
          }else if(++state.Failures>=2){
            state.Verified=null;
          }
          state.NextCheck=state.LastChecked.AddSeconds(result.Verified==null?RetrySeconds:HealthySeconds);
        }
      }

      foreach(var line in hotspots) {
        var link=current.For(line);
        ProbeState state;
        if(link.Nic.Reason!="" || !cache.TryGetValue(line.Id,out state) || state.Identity!=Identity(line,link))continue;
        link.VerifiedProxy=state.Verified;
        link.Ready=state.Verified!=null;
        link.Detail=state.Detail;
        if(!link.Ready)link.Message="已找到地址，代理未通过";
        else link.Message=state.Failures==0?"代理可用":"代理复检中";
      }

      foreach(var line in prefs.Lines)Report(line,current.For(line));
      var currentIds=new HashSet<string>(prefs.Lines.Select(l=>l.Id));
      foreach(string id in cache.Keys.Where(k=>!hotspots.Any(l=>l.Id==k)).ToArray())cache.Remove(id);
      foreach(string id in logged.Keys.Where(k=>!currentIds.Contains(k)).ToArray())logged.Remove(id);
      return current;
    }

    void Report(Line line,Link link) {
      var nic=link.Nic;
      var proxy=link.DisplayProxy;
      string record=line.Label+" · "+nic.Alias+" · "+link.Message;
      if(nic.Profile!="")record+=" · 网络 "+nic.Profile;
      if(nic.IP!="")record+=" · 本机 "+nic.IP;
      if(proxy!=null)record+=(link.VerifiedProxy!=null?" · 代理 ":" · 候选 ")+proxy.Address+":"+line.Port+"（"+proxy.Source+"）";
      if(link.Detail!="")record+=" · "+link.Detail;
      string previous;
      if(logged.TryGetValue(line.Id,out previous) && previous==record)return;
      logged[line.Id]=record;
      log(link.Detail!=""&&(!link.Ready||link.Message=="代理复检中"),line.Hotspot?"热点":"网卡",record);
    }
  }
}
