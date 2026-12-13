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
    try{Routes();Budget(false,false);Budget(true,true);return 0;}
    catch(Exception e){Console.Error.WriteLine(e);return 1;}
  }
}
