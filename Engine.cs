using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.NetworkInformation;
using System.Threading;
using System.Text;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.ComponentModel;
using Dict=System.Collections.Generic.Dictionary<string,object>;

namespace SplitWifi {
  internal sealed class OwnedProcess:IDisposable {
    [DllImport("kernel32.dll",SetLastError=true)]static extern IntPtr CreateJobObject(IntPtr attr,string name);
    [DllImport("kernel32.dll",SetLastError=true)]static extern bool SetInformationJobObject(IntPtr j,int type,IntPtr data,int len);
    [DllImport("kernel32.dll",SetLastError=true)]static extern bool AssignProcessToJobObject(IntPtr j,IntPtr p);
    [DllImport("kernel32.dll")]static extern bool CloseHandle(IntPtr obj);
    [DllImport("iphlpapi.dll")]static extern int GetExtendedTcpTable(IntPtr t,ref int n,bool order,int family,int cls,int reserved);
    IntPtr job;
    Process child;
    public int Pid {get{return child.Id;}}
    public bool Alive { get{return child!=null&&!child.HasExited;} }
    public void Begin(ProcessStartInfo si,string config) {
      // x64 JOBOBJECT_EXTENDED_LIMIT_INFORMATION. The job contains only our new child.
      job=CreateJobObject(IntPtr.Zero,null);
      if(job==IntPtr.Zero)throw new Win32Exception();
      int size=144;
      IntPtr opt=Marshal.AllocHGlobal(size);
      try {
        Marshal.Copy(new byte[size],0,opt,size);Marshal.WriteInt32(opt,16,0x2000);
        if(!SetInformationJobObject(job,9,opt,size)) throw new Win32Exception();
      }finally{Marshal.FreeHGlobal(opt);}
      child=Process.Start(si);
      if(!AssignProcessToJobObject(job,child.Handle)){
        child.StandardInput.Close();
        throw new InvalidOperationException("无法为内核建立独立的进程组，请在资源管理器中启动。");
      }
      child.OutputDataReceived+=delegate{};child.ErrorDataReceived+=delegate{};
      child.BeginOutputReadLine();child.BeginErrorReadLine();
      using(var stream=child.StandardInput.BaseStream){byte[] b=Encoding.UTF8.GetBytes(config);stream.Write(b,0,b.Length);}
    }
    public bool OwnsPorts(params int[] ports){
      if(!Alive)return false;
      int len=0; GetExtendedTcpTable(IntPtr.Zero,ref len,false,2,3,0);
      if(len<=0)return false;
      len+=4096;IntPtr ptr=Marshal.AllocHGlobal(len);
      try{
        if(GetExtendedTcpTable(ptr,ref len,false,2,3,0)!=0)return false;
        int cnt=Math.Min(Marshal.ReadInt32(ptr),(len-4)/24);
        var remaining=new HashSet<int>(ports);
        for(int i=0;i<cnt;i++){
          int k=4+i*24;
          if(Marshal.ReadInt32(ptr,k+20)!=child.Id)continue;
          int port=Marshal.ReadByte(ptr,k+8)*256+Marshal.ReadByte(ptr,k+9);
          if(Marshal.ReadInt32(ptr,k+4)!=0x0100007F)continue;
          remaining.Remove(port);
        }
        return remaining.Count==0;
      }finally{Marshal.FreeHGlobal(ptr);}
    }
    public void Dispose(){
      if(job!=IntPtr.Zero){CloseHandle(job);job=IntPtr.Zero;}
      if(child!=null){try{child.WaitForExit(1200);}catch{}child.Dispose();child=null;}
    }
  }
  public sealed class Flow {
    public string Id="",Exe="",Destination="",Chain="",Network="",Rule="",Inbound="",Line="";
    public long Upload,Download;
    public string PathName {get{return Line!=""?Line:Chain=="DIRECT"?"局域网直连":Chain;}}
    internal static string Text(Dict d,string key){object v;return d.TryGetValue(key,out v)?Convert.ToString(v)??"":"";}
    public static List<Flow> Parse(string json){
      var list=new List<Flow>();Dict d=Store.Json.Deserialize<Dict>(json);
      object obj;
      if(!d.TryGetValue("connections",out obj)||obj==null)return list;
      foreach(Dict c in (System.Collections.IEnumerable)obj){
        var m=(Dict)c["metadata"];
        string host=Text(m,"host");if(host.Length==0)host=Text(m,"destinationIP");
        var names=((System.Collections.IEnumerable)c["chains"]).Cast<object>().Select(x=>x.ToString()).ToArray();
        var item=new Flow{Id=Text(c,"id"),Exe=Text(m,"process"),Inbound=Text(m,"inboundName"),Destination=host,Network=Text(m,"network").ToUpperInvariant(),Chain=names.FirstOrDefault()??"",Rule=Text(c,"rule"),Upload=Convert.ToInt64(c["upload"]),Download=Convert.ToInt64(c["download"])};
        list.Add(item);
      }
      return list;
    }
  }
  public sealed class CoreHost:IDisposable {
    const string Digest="513EC525D782E29E00DD92B25F25623B3811A9B2FC5C51D95E1190BCC7FA0D3C";
    public const int LocalPort=17852;
    public const string Target="127.0.0.1:17852";
    readonly OwnedProcess proc=new OwnedProcess();
    readonly Dictionary<string,int> internalPorts=new Dictionary<string,int>();
    RateGateway gateway;
    public int Port{get;private set;}
    int api;
    string secret,relayKey;
    bool tun;
    RoutePlan simple,active;
    public int Pid{get{return proc.Pid;}}
    public bool Healthy{get{return proc.OwnsPorts(Port,api)&&(!tun||HasTun());}}
    static bool HasTun(){return NetworkInterface.GetAllNetworkInterfaces().Any(x=>x.Name=="DualWiFiTun"&&x.OperationalStatus==OperationalStatus.Up);}
    public static int Free(){
      var l=new TcpListener(IPAddress.Loopback,0);l.Start();
      try{return ((IPEndPoint)l.LocalEndpoint).Port;}finally{l.Stop();}
    }
    static void CheckPort(int port){
      if(IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(x=>x.Port==port))
        throw new IOException("本地代理端口 "+port+" 已被占用。请停用其他分流实例。");
    }
    static string Key() {
      byte[] bytes=new byte[32];using(var rng=RandomNumberGenerator.Create())rng.GetBytes(bytes);
      return BitConverter.ToString(bytes).Replace("-","");
    }
    void AllocatePrivatePorts(IEnumerable<Line> lines){
      var reserved=new List<TcpListener>();
      try{
        int count=internalPorts.Count;
        foreach(var item in lines.Where(l=>!internalPorts.ContainsKey(l.Id))){
          int port;
          do{
            var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();
            reserved.Add(listener);port=((IPEndPoint)listener.LocalEndpoint).Port;
          }while(port==Port||port==api||internalPorts.ContainsValue(port));
          internalPorts[item.Id]=port;
        }
      }finally{foreach(var listener in reserved)listener.Stop();}
    }
    public string Request(string path,string verb,string body) {
      if(!proc.Alive)throw new IOException("分流内核已停止。");
      var req=(HttpWebRequest)WebRequest.Create("http://127.0.0.1:"+api+path);
      req.Method=verb;req.Proxy=null;req.AllowAutoRedirect=false;req.KeepAlive=false;
      req.Timeout=3500;req.ReadWriteTimeout=4000;
      req.Headers[HttpRequestHeader.Authorization]="Bearer "+secret;
      if(body!=null){
        var bytes=Encoding.UTF8.GetBytes(body);req.ContentType="application/json";
        req.ContentLength=bytes.Length;req.ServicePoint.Expect100Continue=false;
        using(var s=req.GetRequestStream()) s.Write(bytes,0,bytes.Length);
      }
      using(var response=req.GetResponse())using(var sr=new StreamReader(response.GetResponseStream()))return sr.ReadToEnd();
    }
    IEnumerable<Flow> RawFlows() {
      return Flow.Parse(Request("/connections","GET",null)).Where(f=>!f.Inbound.StartsWith("relay_",StringComparison.Ordinal));
    }
    public List<Flow> Flows(){
      var flows=RawFlows().ToList();
      foreach(var f in flows){Line line;if(active.Targets.TryGetValue(f.Chain,out line))f.Line=line.Label;}
      return flows;
    }
    RoutePlan Plan(Prefs prefs,Links links,bool useTun) {
      AllocatePrivatePorts(prefs.Lines);
      return Config.Generate(prefs,links,Port,api,secret,gateway,internalPorts,relayKey,useTun);
    }
    public void Start(Prefs p,Links links,int port) {
      if(!Environment.Is64BitProcess)throw new NotSupportedException("需要 Windows x64 环境。");
      string exe=Path.Combine(Store.Root,"engine","mihomo.exe");
      if(!File.Exists(exe)||Store.Hash(exe)!=Digest)throw new IOException("未找到匹配的内核。请保留原始 engine 文件夹。");
      Port=port;CheckPort(port);
      do{api=Free();}while(api==port);
      secret=Key();relayKey=Key();gateway=new RateGateway(relayKey);
      while(api==gateway.Port||api==port)api=Free();
      string dir=Store.FileIn("runtime");Directory.CreateDirectory(dir);
      var start=new ProcessStartInfo(exe,"-d \""+dir+"\" -f -"){
        WorkingDirectory=dir, UseShellExecute=false,CreateNoWindow=true,
        RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true
      };
      foreach(string k in start.EnvironmentVariables.Keys.Cast<string>().ToArray()){
        if(k.StartsWith("CLASH_",StringComparison.OrdinalIgnoreCase)||k.EndsWith("_PROXY",StringComparison.OrdinalIgnoreCase)||k=="SAFE_PATHS")start.EnvironmentVariables.Remove(k);
      }
      simple=Plan(p,links,false);
      if(p.Tun&&HasTun())throw new IOException("已有同名虚拟网卡正在运行。");
      gateway.SetRoutes(simple.RateRoutes);
      proc.Begin(start,simple.Text);active=simple;
      for(int n=0;n<80;n++){
        if(!proc.Alive)throw new IOException("分流内核未能启动。");
        if(OwnsActivePorts(active)){
          Request("/version","GET",null);
          if(p.Tun){
            Update(p,links,null);
            for(int k=0;k<30&&!HasTun();k++)Thread.Sleep(100);
            if(!HasTun())throw new IOException("未能建立虚拟网卡。请确认管理员权限，或改用系统代理模式。");
          }
          return;
        }
        Thread.Sleep(80);
      }
      throw new TimeoutException("未能建立分流内核的回环端口。");
    }
    bool OwnsActivePorts(RoutePlan plan){
      return proc.OwnsPorts(new[]{Port,api}.Concat(plan.RateRoutes.Values.Select(x=>x.OutputPort)).Distinct().ToArray());
    }
    public void Update(Prefs prefs,Links next,Links previous) {
      RoutePlan plan=Plan(prefs,next,prefs.Tun);
      var old=active;
      if(plan.Text!=old.Text){
        if(prefs.Tun)tun=true;
        gateway.SetRoutes(plan.RateRoutes);
        try{
          Request("/configs?force=false","PUT",Store.Json.Serialize(new{payload=plan.Text}));
          if(!OwnsActivePorts(plan))throw new IOException("限速代理的回环端口未就绪。");
          active=plan;
        }catch{gateway.SetRoutes(old.RateRoutes);throw;}
        tun=prefs.Tun;
      }
      if(previous!=null)foreach(var f in RawFlows()){
        Line used;
        if(!old.Targets.TryGetValue(f.Chain,out used))continue;
        string want=active.For(f.Exe,f.Network);
        if(want==f.Chain&&next.For(used).Fingerprint==previous.For(used).Fingerprint)continue;
        Guid id;
        if(Guid.TryParse(f.Id,out id)){try{Request("/connections/"+id,"DELETE",null);}catch(WebException){}}
      }
    }
    public void Dispose(){
      try{
        if(tun&&proc.Alive&&simple!=null)Request("/configs?force=false","PUT",Store.Json.Serialize(new{payload=simple.Text}));
      }catch{}
      finally{proc.Dispose();if(gateway!=null){gateway.Dispose();gateway=null;}}
    }
  }
}
