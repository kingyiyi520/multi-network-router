using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SplitWifi;

static class Regression {
  static void Check(bool valid,string name){
    if(!valid)throw new Exception(name);
    Console.WriteLine("PASS " + name);
  }
  static void Routes() {
    var wired=new Line{Label="Wired",Alias="Ethernet"};
    var office=new Line{Label="Office WiFi",Alias="Wi-Fi",Profile="Office"};
    var guest=new Line{Label="Guest WiFi",Alias="Wi-Fi",Profile="Guest"};
    var hot=new Line{Label="Phone Hotspot",Alias="Wi-Fi 2",Profile="Example Hotspot",Hotspot=true};
    var p=new Prefs{Lines=new List<Line>{wired,office,guest,hot}};
    var rule=new AppRule{Exe="example.exe",Preferred=office.Id,Fallback=true};
    p.Apps.Add(rule);p.Validate();
    var links=new Links();
    foreach(var line in p.Lines)links.All[line.Id]=new Link{Ready=true,Nic=new Nic{Alias=line.Alias,Gateway="192.168.1.1",IP="192.168.1.8"}};
    Check(p.Select(rule,links)==office,"an app's preference overrides the global order");
    links.For(office).Ready=false;links.For(wired).Ready=false;
    Check(p.Select(rule,links)==guest,"fall back through more than two WiFi definitions");
    links.For(wired).Ready=true;
    Check(p.Select(rule,links)==wired,"use wired broadband ahead of a lower-priority line");
    links.For(office).Ready=true;
    Check(p.Select(rule,links)==office,"return to preferred line");
    links.For(office).Ready=false;rule.Fallback=false;
    Check(p.Select(rule,links)==null,"pause instead of falling through");
    p.Lines.Remove(wired);p.Lines.Add(wired);
    Check(p.Select(p.Other,links)==guest,"reorder updates the default outlet");
    var old=Prefs.ImportLegacy("{\"MainNic\":\"Example primary\",\"PhoneNic\":\"Example secondary\",\"Hotspot\":\"Example phone\",\"Port\":8502,\"Apps\":[{\"Exe\":\"example.exe\",\"Phone\":true,\"Fallback\":false}],\"Other\":{\"Phone\":false,\"Fallback\":true}}");
    Check(old.Find("example.exe").Preferred==old.Lines.Last().Id && !old.Find("example.exe").Fallback && old.Lines.Last().Hotspot,
      "preserve preferred outlet and offline choice during migration");
  }

  static IPAddress Ip(string address){return IPAddress.Parse(address);}
  static void HotspotDiscovery() {
    var addresses=new List<LocalIpv4>{new LocalIpv4(Ip("192.168.43.20"),Ip("255.255.255.0"))};
    var routes=new[]{
      new DefaultRoute(Ip("172.20.0.1"),4,0),
      new DefaultRoute(Ip("192.168.43.2"),17,25),
      new DefaultRoute(Ip("192.168.43.1"),17,5)
    };
    var noGatewayProperty=NetworkDiscovery.Candidates(17,addresses,routes,new IPAddress[0],
      new[]{Ip("192.168.43.1"),Ip("192.168.43.20"),Ip("192.168.43.254"),Ip("192.168.44.1"),Ip("8.8.8.8")});
    Check(noGatewayProperty.Select(x=>x.Address).SequenceEqual(new[]{"192.168.43.1","192.168.43.2","192.168.43.254"}),
      "only same-adapter and same-subnet hotspot candidates, in route and DHCP order");
    Check(noGatewayProperty.All(x=>x.LocalAddress=="192.168.43.20"),"each candidate has a deterministic bound source IPv4 address");
    var dhcpOnly=NetworkDiscovery.Candidates(17,addresses,new DefaultRoute[0],new IPAddress[0],new[]{Ip("192.168.43.254")});
    Check(dhcpOnly.Count==1 && dhcpOnly[0].Source=="DHCP 服务器","DHCP candidate available while Windows default routes are missing");
    var wifi=new ActiveWifi("Example hotspot","Example wireless profile");
    Check(wifi.Matches("Example hotspot","Example hotspot 2") && wifi.Matches("Example hotspot 2","Example hotspot 2"),
      "active SSID recognized even when Windows adds a profile suffix");
    Check(!new ActiveWifi("Other WiFi","Other profile").Matches("Example hotspot","Example hotspot"),"active WiFi overrules a stale profile name");
  }

  static Links HotspotSnapshot(Line phone,string address,string gateway) {
    var nic=new Nic{Alias="Wi-Fi 2",Profile="Example hotspot",IP="192.168.43.20",Gateway=gateway,Index=17,Reason=""};
    nic.HotspotAddresses.Add(new HotspotAddress(address,nic.IP,"DHCP 服务器"));
    var links=new Links();
    links.All[phone.Id]=new Link{Nic=nic,Message="等待验证代理"};
    return links;
  }

  static void HotspotReconnect() {
    var phone=new Line{Label="Example phone",Alias="Wi-Fi 2",Hotspot=true,Profile="Example hotspot"};
    var prefs=new Prefs();
    prefs.Lines.Add(phone);
    var events=new List<string>();
    var timestamp=new DateTime(2026,1,1,0,0,0,DateTimeKind.Utc);
    string gateway="192.168.43.1", address="192.168.43.254";
    bool changeDuringProbe=false,fail=false;
    int attempts=0;
    var monitor=new LinkMonitor(_=>HotspotSnapshot(phone,address,gateway),(line,nic,verified)=>{
      attempts++;
      var candidate=nic.HotspotAddresses[0];
      if(changeDuringProbe){
        changeDuringProbe=false;
        gateway="192.168.43.5";
        address="192.168.43.4";
      }
      return fail?new ProbeResult(null,"TCP 连接失败"):new ProbeResult(candidate,"HTTPS 204");
    },()=>timestamp,(warning,category,message)=>events.Add(message));
    var first=monitor.Check(prefs,false);
    Check(first.Ready(phone) && first.For(phone).VerifiedProxy.Address==address, "verify DHCP endpoint independent of the default gateway");
    var config=Config.Generate(prefs,first,56000,56001,"",null,new Dictionary<string,int>(),"",false);
    Check(config.Text.Contains("\"server\":\"192.168.43.254\"")&&!config.Text.Contains("\"server\":\"192.168.43.1\""),
      "Mihomo uses the verified proxy address");
    int logCount=events.Count;
    monitor.Check(prefs,false);
    Check(attempts==1 && events.Count==logCount,"stable network is cached and does not flood the logs");
    timestamp=timestamp.AddSeconds(3);
    Check(monitor.Check(prefs,false,true).Ready(phone) && attempts==2,"network event rechecks a hotspot even with the same address");
    changeDuringProbe=true;
    Check(!monitor.Check(prefs,true).Ready(phone),"reject stale probe when Windows changes the gateway during verification");
    var next=monitor.Check(prefs,false);
    Check(next.Ready(phone) && next.For(phone).VerifiedProxy.Address=="192.168.43.4" && next.Key!=first.Key,
      "retry immediately on a fresh address and update the route fingerprint");
    fail=true;
    Check(monitor.Check(prefs,true).Ready(phone),"one transient error does not drop a verified gateway");
    Check(!monitor.Check(prefs,true).Ready(phone) && events.Any(x=>x.Contains("代理未通过")),
      "repeated proxy failures make the line unavailable and reach diagnostics");
  }

  static readonly byte[] Good=Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n");
  static readonly byte[] Data=new byte[128*1024];
  static void Write(NetworkStream s,byte[] data){s.Write(data,0,data.Length);}
  static string Header(NetworkStream s) {
    var sb=new StringBuilder();int matched=0;
    while(sb.Length<8192){
      int n=s.ReadByte();if(n<0)throw new EndOfStreamException();
      char c=(char)n;sb.Append(c);matched=c=="\r\n\r\n"[matched]?matched+1:c=='\r'?1:0;
      if(matched==4)return sb.ToString();
    }
    throw new IOException("Missing HTTP header");
  }
  static void ReadData(NetworkStream s) {
    var bytes=new byte[16384];int remaining=Data.Length;
    while(remaining>0){int n=s.Read(bytes,0,Math.Min(remaining,bytes.Length));if(n==0)throw new EndOfStreamException();remaining-=n;}
  }
  static TcpClient Proxy(int port,string user) {
    var c=new TcpClient("127.0.0.1",port);
    c.ReceiveTimeout=12000;c.SendTimeout=12000;
    var request="CONNECT example.test:443 HTTP/1.1\r\nHost: example.test:443\r\nProxy-Authorization: Basic "+
      Convert.ToBase64String(Encoding.ASCII.GetBytes(user+":test-pin"))+"\r\n\r\n";
    Write(c.GetStream(),Encoding.ASCII.GetBytes(request));
    if(!Header(c.GetStream()).StartsWith("HTTP/1.1 200")){c.Close();throw new IOException("Tunnel not established");}
    return c;
  }
  static void Budget(bool upload,bool sameApp) {
    var upstream=new TcpListener(IPAddress.Loopback,0);upstream.Start();
    using(var start=new ManualResetEventSlim(false))
    using(var gate=new RateGateway("test-pin")) {
      try{
        int port=((IPEndPoint)upstream.LocalEndpoint).Port;
        var routes=new Dictionary<string,RateRoute>();
        foreach(var user in new[]{"one","two"})routes[user]=new RateRoute{
          AppKey=sameApp?"one-shared-app":user,LineId="one-line",OutputPort=port,
          App=new Limits{Upload=upload?.8m:0},Line=new Limits{Download=upload?0:.8m,Upload=upload?16:0}
        };
        gate.SetRoutes(routes);
        var server=Enumerable.Range(0,2).Select(i=>Task.Run(delegate{
          using(var socket=upstream.AcceptTcpClient()){
            socket.ReceiveTimeout=12000;
            var pipe=socket.GetStream();
            if(!Header(pipe).Contains("Proxy-Authorization: Basic "+Convert.ToBase64String(Encoding.ASCII.GetBytes("relay:test-pin"))))
              throw new Exception("local upstream auth");
            Write(pipe,Good);
            if(!start.Wait(8000))throw new Exception("test did not start");
            if(!upload)Write(pipe,Data);
            else {ReadData(pipe);pipe.WriteByte(42);}
          }
        })).ToArray();
        using(var one=Proxy(gate.Port,"one"))
        using(var two=Proxy(gate.Port,"two")){
          var timer=Stopwatch.StartNew();start.Set();
          var consumers=new[]{one,two}.Select(socket=>Task.Run(delegate{
            var s=socket.GetStream();
            if(!upload)ReadData(s);
            else{Write(s,Data);if(s.ReadByte()!=42)throw new Exception("upload incomplete");}
          })).ToArray();
          Task.WaitAll(consumers.Concat(server).ToArray());
          double seconds=timer.Elapsed.TotalSeconds;
          Check(seconds>=2.35&&seconds<8.0,(upload?"two sockets share app upload cap":"two apps share line download cap")+" ("+seconds.ToString("0.00")+" s for 256 KiB, 0.8 Mbps)");
        }
      }finally{upstream.Stop();}
    }
  }
  static int Main(){
    try{Routes();HotspotDiscovery();HotspotReconnect();Budget(false,false);Budget(true,true);return 0;}
    catch(Exception e){Console.Error.WriteLine(e);return 1;}
  }
}
