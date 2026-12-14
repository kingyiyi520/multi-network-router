using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Dictionary=System.Collections.Generic.Dictionary<string,object>;

namespace SplitWifi {
  internal sealed class RoutePlan {
    public string Text;
    public readonly Dictionary<string,Line> Targets=new Dictionary<string,Line>(StringComparer.Ordinal);
    public readonly Dictionary<string,RateRoute> RateRoutes=new Dictionary<string,RateRoute>(StringComparer.Ordinal);
    public readonly Dictionary<string,string> PerApp=new Dictionary<string,string>(StringComparer.Ordinal);
    public string For(string exe,string protocol) {
      string target;
      string suffix=protocol=="UDP"?"/UDP":"";
      if(PerApp.TryGetValue(exe.ToLowerInvariant()+suffix,out target))return target;
      return PerApp[suffix];
    }
  }
  internal static class Config {
    static readonly string[] LocalRanges={"127.0.0.0/8","10.0.0.0/8","172.16.0.0/12","192.168.0.0/16","169.254.0.0/16","::1/128","fc00::/7","fe80::/10"};
    static string Name(Line line){return "net_"+line.Id;}
    static string Hash(string text) {
      using(var sha=SHA256.Create())return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).Replace("-","").Substring(0,32).ToLowerInvariant();
    }
    static string RateId(AppRule app,Line line){
      return "rate_"+Hash(app.Key+"\n"+line.Id+"\n"+String.Join("|",new[]{app.Limit.Download,app.Limit.Upload,line.Limit.Download,line.Limit.Upload}.Select(x=>x.ToString(CultureInfo.InvariantCulture))));
    }
    public static RoutePlan Generate(Prefs prefs,Links links,int main,int api,string apiKey,RateGateway gateway,Dictionary<string,int> internalPorts,string relayKey,bool tun) {
      var answer=new RoutePlan();
      var root=new Dictionary{
        {"port",main},{"mode","rule"},{"ipv6",true},{"allow-lan",false},{"bind-address","127.0.0.1"},
        {"external-controller","127.0.0.1:"+api},{"secret",apiKey},{"log-level","warning"},{"find-process-mode","always"},
        {"profile",new Dictionary{{"store-selected",false},{"store-fake-ip",false}}},{"dns",new Dictionary{{"enable",false}}}
      };
      root["tun"]=tun?(object)new Dictionary{
        {"enable",true},{"device","DualWiFiTun"},{"stack","mixed"},{"auto-route",true},{"auto-detect-interface",true},
        {"strict-route",false},{"dns-mode","disabled"},{"dns-hijack",new string[0]},
        {"route-exclude-address",LocalRanges.Concat(new[]{"224.0.0.0/4","ff00::/8"}).ToArray()}
      }:new Dictionary{{"enable",false}};
      var nodes=new List<Dictionary>();root["proxies"]=nodes;
      var inbound=new List<Dictionary>();root["listeners"]=inbound;
      var rules=new List<string>();root["rules"]=rules;
      foreach(string ip in LocalRanges)rules.Add("IP-CIDR,"+ip+",DIRECT,no-resolve");

      foreach(var line in prefs.Lines.Where(links.Ready)){
        string name=Name(line);var link=links.For(line);var nic=link.Nic;
        var node=new Dictionary{{"name",name},{"type",line.Hotspot?"http":"direct"},{"interface-name",nic.Alias}};
        if(line.Hotspot){node["server"]=link.VerifiedProxy.Address;node["port"]=line.Port;}else node["udp"]=true;
        nodes.Add(node);answer.Targets[name]=line;
      }
      var cappedLines=new HashSet<string>(StringComparer.Ordinal);
      foreach(var app in prefs.Apps.Concat(new[]{prefs.Other})){
        bool fallbackEntry=app.Key=="";
        var selected=prefs.Select(app,links);
        string tcp="REJECT",udp="REJECT";
        if(selected!=null){
          string raw=Name(selected);
          tcp=raw;
          if(!selected.Hotspot)udp=raw;
          if(app.Limit.Any||selected.Limit.Any) {
            tcp=RateId(app,selected);answer.Targets[tcp]=selected;
            int port=internalPorts[selected.Id];
            if(cappedLines.Add(selected.Id))
              inbound.Add(new Dictionary{{"name","relay_"+selected.Id},{"type","http"},{"listen","127.0.0.1"},{"port",port},
                {"proxy",raw},{"users",new[]{new Dictionary{{"username","relay"},{"password",relayKey}}}}});
            answer.RateRoutes[tcp]=new RateRoute{AppKey=app.Key,LineId=selected.Id,OutputPort=port,App=app.Limit,Line=selected.Limit};
            nodes.Add(new Dictionary{{"name",tcp},{"type","http"},{"server","127.0.0.1"},{"port",gateway.Port},{"username",tcp},{"password",relayKey}});
          }
        }
        answer.PerApp[app.Key]=tcp;answer.PerApp[app.Key+"/UDP"]=udp;
        if(fallbackEntry){
          rules.Add("NETWORK,UDP,"+udp);rules.Add("MATCH,"+tcp);
        }else{
          string process="PROCESS-NAME,"+app.Exe;
          if(udp!=tcp)rules.Add("AND,((NETWORK,UDP),("+process+")),"+udp);
          rules.Add(process+","+tcp);
        }
      }
      answer.Text=Store.Json.Serialize(root);
      return answer;
    }
  }
}
