using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Web.Script.Serialization;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Dict = System.Collections.Generic.Dictionary<string,object>;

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
    public bool MultipleGateways;
    public string Key {get{return Alias+"|"+Profile+"|"+IP+"|"+Gateway+"|"+Index;}}
  }
  public sealed class Link {
    public Nic Nic=new Nic();
    public bool Ready;
    public string Message="等待检测";
    public string Fingerprint {get{return Nic.Key+"|"+Ready;}}
  }
  public sealed class Links {
    public readonly Dictionary<string,Link> All=new Dictionary<string,Link>(StringComparer.Ordinal);
    public DateTime CheckedAt=DateTime.Now;
    public string Key {get{return String.Join("\n",All.OrderBy(p=>p.Key).Select(p=>p.Key+" "+p.Value.Fingerprint));}}
    public Link For(Line line) {Link link;return All.TryGetValue(line.Id,out link)?link:new Link();}
    public bool Ready(Line line) {return For(line).Ready;}
  }
  public static class Net {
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
    [DllImport("iphlpapi.dll")]static extern int GetIpForwardTable(IntPtr table,ref int size,bool order);
    static HashSet<int> DefaultRoutes(){
      var result=new HashSet<int>();int size=0;
      GetIpForwardTable(IntPtr.Zero,ref size,false);
      if(size<4)return result;
      IntPtr data=Marshal.AllocHGlobal(size);
      try{
        if(GetIpForwardTable(data,ref size,false)!=0)return result;
        int rows=Math.Min(Marshal.ReadInt32(data),(size-4)/56);
        for(int i=0;i<rows;i++){
          IntPtr row=IntPtr.Add(data,4+56*i);
          if(Marshal.ReadInt32(row,0)==0&&Marshal.ReadInt32(row,4)==0)
            result.Add(Marshal.ReadInt32(row,16));
        }
      }finally{Marshal.FreeHGlobal(data);}
      return result;
    }
    static Nic ReadOne(Line line,NetworkInterface[] all,Dictionary<int,string> profiles,HashSet<int> defaults) {
      var n=line.AdapterId.Length!=0?all.FirstOrDefault(a=>String.Equals(a.Id,line.AdapterId,StringComparison.OrdinalIgnoreCase)):all.FirstOrDefault(a=>a.Name==line.Alias);
      var info=new Nic{Alias=n==null?line.Alias:n.Name};
      if(n==null){info.Reason="找不到网卡";return info;}
      if(n.OperationalStatus!=OperationalStatus.Up)return info;
      try{
        var p=n.GetIPProperties();
        var v4=p.GetIPv4Properties();
        if(v4==null){info.Reason="无 IPv4";return info;}
        info.Index=v4.Index;
        string profile;
        if(profiles.TryGetValue(v4.Index,out profile))info.Profile=profile;
        if(line.Profile!=""&&!String.Equals(line.Profile,info.Profile,StringComparison.Ordinal)){
          info.Reason=info.Profile==""?"无法确认网络名称":"网络名称不匹配";return info;
        }
        var gateways=p.GatewayAddresses.Select(v=>v.Address).Where(a=>a.AddressFamily==AddressFamily.InterNetwork&&!a.Equals(IPAddress.Any)).Distinct().ToList();
        info.MultipleGateways=gateways.Count>1;
        var gateway=gateways.FirstOrDefault();
        info.Gateway=gateway==null?"":gateway.ToString();
        if(line.Hotspot&&(gateway==null||info.MultipleGateways)){
          info.Reason=info.MultipleGateways?"有多个 IPv4 网关":"等待 IPv4 网关";return info;
        }
        if(gateway==null&&!defaults.Contains(v4.Index)&&n.NetworkInterfaceType!=NetworkInterfaceType.Ppp){
          info.Reason="等待 IPv4 网关";return info;
        }
        var candidates=p.UnicastAddresses.Where(a=>a.Address.AddressFamily==AddressFamily.InterNetwork &&
          !a.Address.ToString().StartsWith("169.254.") && a.DuplicateAddressDetectionState==DuplicateAddressDetectionState.Preferred).ToList();
        var address=candidates.FirstOrDefault(a=>gateway!=null&&SameNetwork(a.Address,gateway,a.IPv4Mask))??candidates.FirstOrDefault();
        if(address==null){info.Reason="等待 IPv4 地址";return info;}
        info.IP=address.Address.ToString();
        if(line.Hotspot&&!IsPrivate(gateway)){info.Reason="热点网关非内网地址";return info;}
        info.Reason="";
      }catch{info.Reason="无法读取网卡地址";}
      return info;
    }
    static bool IsPrivate(IPAddress address){
      if(address==null)return false;
      var ip=address.GetAddressBytes();
      return ip[0]==10 || (ip[0]==172&&ip[1]>=16&&ip[1]<=31)||(ip[0]==192&&ip[1]==168);
    }
    static bool SameNetwork(IPAddress a,IPAddress b,IPAddress mask){
      if(mask==null)return false;
      byte[] x=a.GetAddressBytes(),y=b.GetAddressBytes(),m=mask.GetAddressBytes();
      for(int i=0;i<4;i++) if((x[i]&m[i])!=(y[i]&m[i])) return false;
      return true;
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
      var profiles=Profiles();
      var defaults=DefaultRoutes();
      foreach(Line line in prefs.Lines){
        var nic=ReadOne(line,all,profiles,defaults);
        links.All.Add(line.Id,new Link{Nic=nic,Ready=!line.Hotspot&&nic.Reason=="",Message=nic.Reason==""?(line.Hotspot?"等待验证代理":"已连接"):nic.Reason});
      }
      return links;
    }
    // Use the hotspot's own source address. No proxy settings, credentials or certificate exceptions are inherited.
    public static TcpClient ConnectProxy(string local,string gateway,int port,string domain,int interfaceIndex=0) {
      TcpClient c=new TcpClient(new IPEndPoint(IPAddress.Parse(local),0));
      try {
        if(interfaceIndex>0)c.Client.SetSocketOption(SocketOptionLevel.IP,(SocketOptionName)31,IPAddress.HostToNetworkOrder(interfaceIndex));
        c.ReceiveTimeout=4000;c.SendTimeout=4000;
        var wait=c.BeginConnect(IPAddress.Parse(gateway),port,null,null);
        using(var signal=wait.AsyncWaitHandle){if(!signal.WaitOne(3200))throw new TimeoutException("连接代理超时");}
        c.EndConnect(wait);
        Stream st=c.GetStream();
        byte[] q=Encoding.ASCII.GetBytes("CONNECT "+domain+":443 HTTP/1.1\r\nHost: "+domain+":443\r\n\r\n");
        st.Write(q,0,q.Length);
        string h=Headers(st);
        if(!h.StartsWith("HTTP/1.")||h.Split(' ').ElementAtOrDefault(1)!="200")throw new IOException("代理未接受 HTTPS 连接");
        return c;
      } catch {c.Close();throw;}
    }
    static string Headers(Stream st) {
      int state=0;var b=new StringBuilder();var sw=Stopwatch.StartNew();
      while(b.Length<16384&&sw.ElapsedMilliseconds<5500) {
        int v=st.ReadByte();if(v<0)break;b.Append((char)v);
        state=(v=="\r\n\r\n"[state])?state+1:(v==13?1:0);
        if(state==4)return b.ToString();
      }
      throw new IOException("响应不完整");
    }
    public static bool Probe(string local,string gateway,int port,int interfaceIndex=0) {
      const string host="www.gstatic.com";
      using(var c=ConnectProxy(local,gateway,port,host,interfaceIndex))using(var ssl=new SslStream(c.GetStream(),false)){
        ssl.ReadTimeout=4000;ssl.WriteTimeout=4000;
        ssl.AuthenticateAsClient(host,null,SslProtocols.Tls12,false);
        byte[] req=Encoding.ASCII.GetBytes("HEAD /generate_204 HTTP/1.1\r\nHost: "+host+"\r\nConnection: close\r\n\r\n");
        ssl.Write(req,0,req.Length);
        return Headers(ssl).Split(' ').ElementAtOrDefault(1)=="204";
      }
    }
  }
  public sealed class LinkMonitor {
    sealed class ProbeState {
      public string Key="";
      public DateTime Next;
      public bool OK;
      public int Failures;
    }
    readonly Dictionary<string,ProbeState> cache=new Dictionary<string,ProbeState>();
    public Links Check(Prefs prefs,bool force) {
      var before=Net.Read(prefs);
      var due=new List<Line>();
      var hot=prefs.Lines.Where(l=>l.Hotspot).ToList();
      foreach(var line in hot){
        Link link=before.For(line);
        if(link.Nic.Reason!=""){cache.Remove(line.Id);continue;}
        ProbeState state;
        string key=link.Nic.Key+"|"+line.Port;
        if(!cache.TryGetValue(line.Id,out state)||state.Key!=key){
          state=new ProbeState{Key=key};cache[line.Id]=state;
        }
        if(force||DateTime.UtcNow>=state.Next)due.Add(line);
      }
      Links current=before;
      if(due.Count!=0){
        var results=new bool[due.Count];
        Parallel.For(0,due.Count,i=>{
          var line=due[i];var nic=before.For(line).Nic;
          try{results[i]=Net.Probe(nic.IP,nic.Gateway,line.Port,nic.Index);}catch{}
        });
        current=Net.Read(prefs);
        for(int i=0;i<due.Count;i++){
          var line=due[i];var now=current.For(line);var state=cache[line.Id];
          if(now.Nic.Key+"|"+line.Port!=state.Key||now.Nic.Reason!=""){
            cache.Remove(line.Id);continue;
          }
          if(results[i]){state.OK=true;state.Failures=0;}
          else if(++state.Failures>=2||force)state.OK=false;
          state.Next=DateTime.UtcNow.AddSeconds(results[i]?90:6);
        }
      }
      foreach(var line in hot){
        var link=current.For(line);ProbeState state;
        if(link.Nic.Reason!=""||!cache.TryGetValue(line.Id,out state)||state.Key!=link.Nic.Key+"|"+line.Port)continue;
        link.Ready=state.OK;
        link.Message=state.OK?(state.Failures==0?"代理可用":"代理复检中"):"代理未通过检测";
      }
      foreach(var id in cache.Keys.Where(k=>hot.All(l=>l.Id!=k)).ToArray())cache.Remove(id);
      return current;
    }
  }
}
