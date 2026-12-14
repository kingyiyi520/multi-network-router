using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Web.Script.Serialization;
using System.Security.Cryptography;

namespace SplitWifi {
  public static class Store {
    public static readonly string Root=AppDomain.CurrentDomain.BaseDirectory;
    public static readonly string Data=Path.Combine(Root,"data");
    public static string FileIn(string name) {return Path.Combine(Data,name);}
    public static JavaScriptSerializer Json {get{return new JavaScriptSerializer{MaxJsonLength=16777216};}}
    public static void Save(string file,string text) {
      Directory.CreateDirectory(Path.GetDirectoryName(file));
      string tmp=file+"."+Guid.NewGuid().ToString("N")+".tmp";
      try {
        File.WriteAllText(tmp,text,new UTF8Encoding(false));
        if(File.Exists(file)) File.Replace(tmp,file,null); else File.Move(tmp,file);
      } finally { if(File.Exists(tmp)) File.Delete(tmp); }
    }
    public static string Hash(string path) {
      using(var s=File.OpenRead(path)) using(var h=SHA256.Create())
        return BitConverter.ToString(h.ComputeHash(s)).Replace("-","");
    }
  }
  public sealed class Limits {
    public decimal Download {get;set;}
    public decimal Upload {get;set;}
    public bool Any {get{return Download>0 || Upload>0;}}
    public string Text {get{return !Any?"不限速":Format(Download)+" / "+Format(Upload);}}
    static string Format(decimal n) {return n==0?"不限":n.ToString("0.##",CultureInfo.CurrentCulture);}
    public void Validate() {
      foreach(decimal n in new[]{Download,Upload})
        if(n<0 || n>100000 || decimal.Round(n,2)!=n) throw new ArgumentException("网速上限填 0（不限速）或 0.01 至 100000 Mbps，最多两位小数。");
    }
  }
  public sealed class Line {
    public string Id {get;set;}
    public string Label {get;set;}
    public string AdapterId {get;set;}
    public string Alias {get;set;}
    public string Profile {get;set;}
    public bool Hotspot {get;set;}
    public int Port {get;set;}
    public Limits Limit {get;set;}
    public Line() {
      Id=Guid.NewGuid().ToString("N");Label="";Alias="";AdapterId="";Profile="";Port=8502;Limit=new Limits();
    }
    public Line Copy() { return Store.Json.Deserialize<Line>(Store.Json.Serialize(this)); }
  }
  public sealed class AppRule {
    public string Exe {get;set;}
    public string Preferred {get;set;}
    public bool Fallback {get;set;}
    public Limits Limit {get;set;}
    public AppRule(){Exe="";Preferred="";Fallback=true;Limit=new Limits();}
    public string Key {get{return Exe.ToLowerInvariant();}}
    public static string Name(string input) {
      string n=(input??"").Trim();
      if(n.Length==0||n.Length>240 || n.IndexOfAny(Path.GetInvalidFileNameChars())>=0 || n.Contains(",") || n=="." || n==".." || n.Equals(".exe",StringComparison.OrdinalIgnoreCase))
        throw new ArgumentException("请填写单个进程名，例如 chrome.exe，文件名不能包含路径或逗号。");
      if(!n.EndsWith(".exe",StringComparison.OrdinalIgnoreCase)) n+=".exe";
      return n;
    }
  }
  public sealed class Prefs {
    public int Version {get;set;}
    public List<Line> Lines {get;set;}
    public List<AppRule> Apps {get;set;}
    public AppRule Other {get;set;}
    public bool Tun {get;set;}
    public Prefs() { Version=2; Lines=new List<Line>();Apps=new List<AppRule>();Other=new AppRule(); }
    public static Prefs Default() {
      var prefs=new Prefs();
      foreach(var adapter in Net.Adapters().OrderByDescending(n=>n.OperationalStatus==OperationalStatus.Up).ThenBy(n=>n.Name))
        prefs.Lines.Add(FromAdapter(adapter));
      return prefs;
    }
    public static Line FromAdapter(NetworkInterface network) {
      return new Line{Label=network.Name,Alias=network.Name,AdapterId=network.Id};
    }
    public Prefs Copy() {return Store.Json.Deserialize<Prefs>(Store.Json.Serialize(this));}
    public void Validate() {
      if(Version!=2||Apps==null||Lines==null||Other==null||Apps.Count>1000||Lines.Count>32)
        throw new Exception("设置文件不完整，或超出了 32 条线路、1000 条应用规则的上限。");
      var ids=new HashSet<string>(StringComparer.Ordinal);
      var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      var bindings=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      foreach(Line line in Lines) {
        Guid id;
        if(line==null || !Guid.TryParseExact(line.Id,"N",out id) || !ids.Add(line.Id))throw new Exception("线路 ID 无效或重复。");
        line.Label=(line.Label??"").Trim();
        line.Alias=(line.Alias??"").Trim();
        line.Profile=line.Profile??"";
        line.AdapterId=line.AdapterId??"";
        if(line.Label.Length==0||line.Label.Length>48||line.Label.Any(char.IsControl)||!names.Add(line.Label))
          throw new Exception("请填写不同的线路名称，每个名称最多 48 字。");
        if(line.Alias.Length==0||line.Alias.Any(char.IsControl))throw new Exception("请为每条线路选择网卡。");
        if(Encoding.UTF8.GetByteCount(line.Profile)>128 || line.Profile.Any(char.IsControl))
          throw new Exception("请检查 Windows 显示的网络名称。");
        if(line.Hotspot && (String.IsNullOrWhiteSpace(line.Profile)||line.Port<1||line.Port>65535))
          throw new Exception("热点代理需要准确的网络名称及 1 至 65535 范围内的端口。");
        string binding=(line.AdapterId.Length==0?line.Alias:line.AdapterId)+"\n"+line.Profile;
        if(!bindings.Add(binding))throw new Exception("同一网卡上具有相同网络名称的线路只能添加一次。");
        if(line.Limit==null)line.Limit=new Limits();
        line.Limit.Validate();
      }
      var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      foreach(AppRule app in Apps) {
        app.Exe=AppRule.Name(app.Exe);
        if(!seen.Add(app.Exe))throw new Exception(app.Exe+" 已经有分流规则。");
      }
      Other.Exe="";
      foreach(AppRule app in Apps.Concat(new[]{Other})){
        app.Preferred=app.Preferred??"";
        if(app.Preferred!=""&&!ids.Contains(app.Preferred))app.Preferred="";
        if(app.Limit==null)app.Limit=new Limits();
        app.Limit.Validate();
      }
    }
    public static Prefs Load() {
      var file=Store.FileIn("settings.json");
      if(!File.Exists(file))return Default();
      var value=Store.Json.Deserialize<Prefs>(File.ReadAllText(file));
      value.Validate();return value;
    }
    public void Save(){Validate();Store.Save(Store.FileIn("settings.json"),Store.Json.Serialize(this));}
    public AppRule Find(string process){return Apps.FirstOrDefault(a=>String.Equals(a.Exe,process,StringComparison.OrdinalIgnoreCase))??Other;}
    public Line Select(AppRule app,Links links) {
      if(app.Preferred!="") {
        var preferred=Lines.FirstOrDefault(x=>x.Id==app.Preferred);
        if(preferred!=null&&links.Ready(preferred))return preferred;
        if(!app.Fallback)return null;
      }
      return Lines.FirstOrDefault(links.Ready);
    }
    public static Prefs ImportLegacy(string json) {
      var legacy=Store.Json.Deserialize<LegacyPrefs>(json);
      if(legacy==null||String.IsNullOrEmpty(legacy.MainNic)||String.IsNullOrEmpty(legacy.PhoneNic)||String.IsNullOrEmpty(legacy.Hotspot))
        throw new ArgumentException("这不是旧版双网分流的设置文件。");
      var result=new Prefs();
      var adapters=Net.Adapters().ToList();
      var ordinary=adapters.FirstOrDefault(n=>n.Name==legacy.MainNic);
      var phone=adapters.FirstOrDefault(n=>n.Name==legacy.PhoneNic);
      var first=ordinary!=null?FromAdapter(ordinary):new Line{Label=legacy.MainNic,Alias=legacy.MainNic};
      var last=phone!=null?FromAdapter(phone):new Line{Label=legacy.PhoneNic,Alias=legacy.PhoneNic};
      last.Hotspot=true;last.Profile=legacy.Hotspot;last.Port=legacy.Port;last.Label=legacy.PhoneNic+" 手机热点";
      result.Lines.Add(first);
      result.Lines.AddRange(adapters.Where(n=>n.Name!=legacy.MainNic&&n.Name!=legacy.PhoneNic).Select(FromAdapter));
      result.Lines.Add(last);
      result.Tun=legacy.Tun;
      foreach(LegacyRule x in legacy.Apps??new List<LegacyRule>())result.Apps.Add(new AppRule{Exe=x.Exe,Preferred=x.Phone?last.Id:first.Id,Fallback=x.Fallback});
      if(legacy.Other!=null)result.Other=new AppRule{Preferred=legacy.Other.Phone?last.Id:first.Id,Fallback=legacy.Other.Fallback};
      result.Validate();return result;
    }
  }
  public sealed class LegacyPrefs {
    public string MainNic {get;set;}
    public string PhoneNic {get;set;}
    public string Hotspot {get;set;}
    public int Port {get;set;}
    public bool Tun {get;set;}
    public List<LegacyRule> Apps {get;set;}
    public LegacyRule Other {get;set;}
  }
  public sealed class LegacyRule {
    public string Exe {get;set;}
    public bool Phone {get;set;}
    public bool Fallback {get;set;}
  }
  public sealed class Nic {
    public string Alias="", IP="", Gateway="", Profile="", Reason="未连接";
    public int Index;
    public List<HotspotAddress> HotspotAddresses=new List<HotspotAddress>();
    public string Key {
      get {
        return Alias+"|"+Profile+"|"+IP+"|"+Gateway+"|"+Index+"|"+
          String.Join(",",HotspotAddresses.Select(a=>a.LocalAddress+">"+a.Address));
      }
    }
  }
  public sealed class Link {
    public Nic Nic=new Nic();
    public bool Ready;
    public string Message="等待检测";
    public HotspotAddress VerifiedProxy;
    public string Detail="";
    public HotspotAddress DisplayProxy { get { return VerifiedProxy??Nic.HotspotAddresses.FirstOrDefault(); } }
    public string Fingerprint {
      get {
        return Nic.Key+"|"+Ready+"|"+(VerifiedProxy==null?"":VerifiedProxy.LocalAddress+">"+VerifiedProxy.Address);
      }
    }
  }
  public sealed class Links {
    public readonly Dictionary<string,Link> All=new Dictionary<string,Link>(StringComparer.Ordinal);
    public DateTime CheckedAt=DateTime.Now;
    public string Key {get{return String.Join("\n",All.OrderBy(p=>p.Key).Select(p=>p.Key+" "+p.Value.Fingerprint));}}
    public Link For(Line line) {Link link;return All.TryGetValue(line.Id,out link)?link:new Link();}
    public bool Ready(Line line) {return For(line).Ready;}
  }
  public static partial class Net {
    public static IEnumerable<NetworkInterface> Adapters() {
      var all=NetworkInterface.GetAllNetworkInterfaces().Where(IsAccessAdapter).ToArray();
      var physical=new HashSet<Guid>();
      try{
        using(var query=new ManagementObjectSearcher(@"root\StandardCimv2","SELECT InterfaceGuid FROM MSFT_NetAdapter WHERE HardwareInterface=TRUE")){
          query.Options.Timeout=TimeSpan.FromSeconds(3);
          using(var rows=query.Get())foreach(ManagementObject row in rows)using(row){
            Guid id;if(Guid.TryParse(Convert.ToString(row["InterfaceGuid"]),out id))physical.Add(id);
          }
        }
      }catch{}
      if(physical.Count==0)return all.Where(n=>!n.Name.StartsWith("vEthernet",StringComparison.OrdinalIgnoreCase)&&
        n.Description.IndexOf("Virtual",StringComparison.OrdinalIgnoreCase)<0&&n.Description.IndexOf("Bluetooth",StringComparison.OrdinalIgnoreCase)<0);
      return all.Where(n=>{
        Guid id;
        return n.NetworkInterfaceType==NetworkInterfaceType.Ppp || (Guid.TryParse(n.Id,out id)&&physical.Contains(id));
      });
    }
    static bool IsAccessAdapter(NetworkInterface n) {
      var t=n.NetworkInterfaceType;
      return n.Name!="DualWiFiTun" && (t==NetworkInterfaceType.Wireless80211||t==NetworkInterfaceType.Ethernet||
        t==NetworkInterfaceType.GigabitEthernet||t==NetworkInterfaceType.FastEthernetFx||t==NetworkInterfaceType.FastEthernetT||
        t==NetworkInterfaceType.Ppp||t==NetworkInterfaceType.Wwanpp||t==NetworkInterfaceType.Wwanpp2);
    }
    static ActiveWifi Wifi(NetworkInterface adapter,Dictionary<Guid,ActiveWifi> networks) {
      Guid guid;
      ActiveWifi wifi;
      return adapter!=null && Guid.TryParse(adapter.Id,out guid) && networks.TryGetValue(guid,out wifi)?wifi:null;
    }
    static NetworkInterface AdapterFor(Line line,NetworkInterface[] adapters) {
      return line.AdapterId.Length!=0?
        adapters.FirstOrDefault(a=>String.Equals(a.Id,line.AdapterId,StringComparison.OrdinalIgnoreCase)):
        adapters.FirstOrDefault(a=>a.Name==line.Alias);
    }
    static Nic ReadOne(Line line,NetworkInterface n,Dictionary<int,string> profiles,
        Dictionary<Guid,ActiveWifi> activeWifi,List<DefaultRoute> defaults) {
      var info=new Nic{Alias=n==null?line.Alias:n.Name};
      if(n==null){info.Reason="找不到网卡";return info;}
      if(n.OperationalStatus!=OperationalStatus.Up)return info;
      try{
        var p=n.GetIPProperties();
        var v4=p.GetIPv4Properties();
        if(v4==null){info.Reason="无 IPv4";return info;}
        info.Index=v4.Index;
        string windowsName;
        profiles.TryGetValue(v4.Index,out windowsName);
        var wifi=Wifi(n,activeWifi);
        info.Profile=wifi==null?(windowsName??""):wifi.Ssid;
        if(line.Profile!=""&&!(wifi==null?line.Profile==info.Profile:wifi.Matches(line.Profile,windowsName))){
          info.Reason=info.Profile==""?"无法确认网络名称":"网络名称不匹配";return info;
        }
        var gateways=p.GatewayAddresses.Select(v=>v.Address).Where(a=>a.AddressFamily==AddressFamily.InterNetwork&&!a.Equals(IPAddress.Any)).Distinct().ToList();
        var routes=defaults.Where(r=>r.InterfaceIndex==v4.Index).OrderBy(r=>r.Metric).ToList();
        var gateway=routes.Select(r=>r.Gateway).FirstOrDefault(g=>!g.Equals(IPAddress.Any))??gateways.FirstOrDefault();
        info.Gateway=gateway==null?"":gateway.ToString();
        if(!line.Hotspot&&gateway==null&&routes.Count==0&&n.NetworkInterfaceType!=NetworkInterfaceType.Ppp){
          info.Reason="等待 IPv4 网关";return info;
        }
        var local=p.UnicastAddresses.Where(a=>a.Address.AddressFamily==AddressFamily.InterNetwork &&
          !a.Address.Equals(IPAddress.Any) && !IPAddress.IsLoopback(a.Address) &&
          !a.Address.ToString().StartsWith("169.254.") && a.DuplicateAddressDetectionState==DuplicateAddressDetectionState.Preferred)
          .Select(a=>new LocalIpv4(a.Address,a.IPv4Mask)).ToList();
        var address=local.FirstOrDefault(a=>NetworkDiscovery.OnSubnet(a.Address,gateway,a.Mask))??local.FirstOrDefault();
        if(address==null){info.Reason="等待 IPv4 地址";return info;}
        info.IP=address.Address.ToString();
        if(line.Hotspot){
          IEnumerable<IPAddress> dhcpServers=new IPAddress[0];
          try{dhcpServers=p.DhcpServerAddresses.Cast<IPAddress>().ToArray();}
          catch(NetworkInformationException){}
          info.HotspotAddresses=NetworkDiscovery.Candidates(v4.Index,local,routes,gateways,dhcpServers);
          if(info.HotspotAddresses.Count==0){info.Reason="等待同网段的热点地址";return info;}
        }
        info.Reason="";
      }catch{info.Reason="无法读取网卡地址";}
      return info;
    }
    static Dictionary<int,string> Profiles(){
      var result=new Dictionary<int,string>();
      try{
        using(var query=new ManagementObjectSearcher(@"root\StandardCimv2","SELECT InterfaceIndex, Name FROM MSFT_NetConnectionProfile")){
          query.Options.Timeout=TimeSpan.FromSeconds(3);
          using(var rows=query.Get())foreach(ManagementObject row in rows)using(row){
            int index=Convert.ToInt32(row["InterfaceIndex"]);string name=Convert.ToString(row["Name"]);
            string old;
            if(result.TryGetValue(index,out old)&&old!=name)result[index]="";
            else result[index]=name;
          }
        }
      }catch{}
      return result;
    }
    public static Links Read(Prefs prefs){
      var all=NetworkInterface.GetAllNetworkInterfaces().Where(IsAccessAdapter).ToArray();
      var links=new Links();
      var wifi=NetworkDiscovery.ReadActiveWifi();
      var adapters=prefs.Lines.ToDictionary(l=>l.Id,l=>AdapterFor(l,all));
      bool needsProfiles=prefs.Lines.Any(line=>{
        NetworkInterface adapter=adapters[line.Id];
        if(line.Profile==""||adapter==null||adapter.OperationalStatus!=OperationalStatus.Up)return false;
        ActiveWifi active=Wifi(adapter,wifi);
        return active==null || !active.Matches(line.Profile,"");
      });
      var profiles=needsProfiles?Profiles():new Dictionary<int,string>();
      var defaults=NetworkDiscovery.ReadDefaultRoutes();
      foreach(Line line in prefs.Lines){
        var nic=ReadOne(line,adapters[line.Id],profiles,wifi,defaults);
        if(line.Hotspot&&(nic.Reason=="未连接"||nic.Reason=="找不到网卡"||nic.Reason=="网络名称不匹配")){
          var other=all.FirstOrDefault(a=>a.Name!=nic.Alias && a.OperationalStatus==OperationalStatus.Up &&
            Wifi(a,wifi)!=null && Wifi(a,wifi).Matches(line.Profile,""));
          if(other!=null)nic.Reason="热点连在 "+other.Name;
        }
        links.All.Add(line.Id,new Link{Nic=nic,Ready=!line.Hotspot&&nic.Reason=="",Message=nic.Reason==""?(line.Hotspot?"等待验证代理":"已连接"):nic.Reason});
      }
      return links;
    }

  }
}
