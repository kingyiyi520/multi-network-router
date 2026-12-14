using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;

namespace SplitWifi {
  internal sealed class ProbeResult {
    public readonly HotspotAddress Verified;
    public readonly string Detail;
    public ProbeResult(HotspotAddress verified,string detail) {
      Verified=verified;
      Detail=detail;
    }
  }

  public static partial class Net {
    // Connect on the physical adapter even if another interface has a better default route.
    static TcpClient BoundClient(string local,int index) {
      var client=new TcpClient(new IPEndPoint(IPAddress.Parse(local),0));
      try {
        if(index>0)client.Client.SetSocketOption(SocketOptionLevel.IP,(SocketOptionName)31,IPAddress.HostToNetworkOrder(index));
        client.ReceiveTimeout=4000;
        client.SendTimeout=4000;
        return client;
      } catch { client.Dispose(); throw; }
    }

    static void DialProxy(TcpClient client,string address,int port,int milliseconds) {
      var pending=client.BeginConnect(IPAddress.Parse(address),port,null,null);
      using(var signal=pending.AsyncWaitHandle)
        if(!signal.WaitOne(milliseconds))throw new TimeoutException("连接代理超时");
      client.EndConnect(pending);
    }

    static int ConnectStatus(Stream stream,string host) {
      var request=Encoding.ASCII.GetBytes("CONNECT "+host+":443 HTTP/1.1\r\nHost: "+host+":443\r\n\r\n");
      stream.Write(request,0,request.Length);
      return StatusCode(stream);
    }

    static int StatusCode(Stream stream) {
      var header=new StringBuilder();
      int delimiter=0;
      while(header.Length<16384) {
        int n=stream.ReadByte();
        if(n<0)break;
        char c=(char)n;
        header.Append(c);
        delimiter=c=="\r\n\r\n"[delimiter]?delimiter+1:(c=='\r'?1:0);
        if(delimiter==4){
          string status=header.ToString();
          int code;
          return status.StartsWith("HTTP/1.",StringComparison.Ordinal) &&
            Int32.TryParse(status.Split(' ').ElementAtOrDefault(1),out code)?code:0;
        }
      }
      throw new IOException("响应头不完整");
    }

    public static TcpClient ConnectProxy(string local,string gateway,int port,string domain,int interfaceIndex=0) {
      var client=BoundClient(local,interfaceIndex);
      try {
        DialProxy(client,gateway,port,3200);
        if(ConnectStatus(client.GetStream(),domain)!=200)throw new IOException("代理未接受 HTTPS 连接");
        return client;
      } catch { client.Dispose(); throw; }
    }

    public static bool Probe(string local,string gateway,int port,int interfaceIndex=0) {
      return ReachableSite(local,gateway,port,interfaceIndex)!=null;
    }

    internal static string ReachableSite(string local,string gateway,int port,int interfaceIndex=0) {
      var endpoint=new HotspotAddress(gateway,local,"");
      var primary=ProbeTarget(endpoint,port,interfaceIndex,"www.gstatic.com","/generate_204",204,5500);
      if(primary.Success)return "www.gstatic.com";
      var backup=primary.ProxyAnswered?ProbeTarget(endpoint,port,interfaceIndex,"github.com","/robots.txt",200,3800):null;
      return backup!=null && backup.Success?"github.com":null;
    }

    sealed class Attempt {
      public bool Success, ProxyAnswered;
      public string Reason="";
    }

    static Attempt ProbeTarget(HotspotAddress address,int port,int index,string host,string path,int wanted,int milliseconds) {
      var result=new Attempt();
      string stage="TCP 连接";
      try {
        using(var client=BoundClient(address.LocalAddress,index))
        using(var deadline=new Timer(_=>{
          try{client.Close();}
          catch(SocketException){}
          catch(ObjectDisposedException){}
        },null,milliseconds,Timeout.Infinite)) {
          DialProxy(client,address.Address,port,Math.Min(2100,milliseconds));
          stage="HTTP CONNECT";
          var stream=client.GetStream();
          int status=ConnectStatus(stream,host);
          result.ProxyAnswered=status>=100 && status!=407;
          if(status!=200){
            result.Reason=status==407?"代理需要认证":status==0?"端口没有返回 HTTP 代理响应":"HTTP CONNECT "+status;
            return result;
          }
          stage="TLS 验证";
          using(var tls=new SslStream(stream,false)){
            tls.ReadTimeout=3500;
            tls.WriteTimeout=3500;
            tls.AuthenticateAsClient(host,null,SslProtocols.Tls12,false);
            stage="HTTPS 响应";
            var request=Encoding.ASCII.GetBytes("HEAD "+path+" HTTP/1.1\r\nHost: "+host+"\r\nConnection: close\r\n\r\n");
            tls.Write(request,0,request.Length);
            int code=StatusCode(tls);
            result.Success=code==wanted;
            if(!result.Success)result.Reason="HTTPS 状态 "+code;
          }
        }
      } catch(SocketException e) {
        result.Reason=stage+"失败（"+e.SocketErrorCode+"）";
      } catch(AuthenticationException) {
        result.Reason="TLS 验证失败";
      } catch(TimeoutException) {
        result.Reason=stage+"超时";
      } catch(IOException) {
        result.Reason=stage+"超时或连接中断";
      } catch(ObjectDisposedException) {
        result.Reason=stage+"超时";
      } catch(InvalidOperationException) {
        result.Reason=stage+"已中断";
      }
      return result;
    }

    internal static ProbeResult VerifyHotspot(Line line,Nic nic,HotspotAddress previous) {
      var list=nic.HotspotAddresses.OrderByDescending(a=>previous!=null && previous.Address==a.Address && previous.LocalAddress==a.LocalAddress);
      var reasons=new List<string>();
      var watch=Stopwatch.StartNew();
      const int total=9500;
      foreach(var address in list) {
        int remaining=total-(int)watch.ElapsedMilliseconds;
        if(remaining<500)break;
        var attempt=ProbeTarget(address,line.Port,nic.Index,"www.gstatic.com","/generate_204",204,Math.Min(4800,remaining));
        if(attempt.Success)return new ProbeResult(address,"HTTPS 204");
        string reason=attempt.Reason;
        remaining=total-(int)watch.ElapsedMilliseconds;
        if(attempt.ProxyAnswered && remaining>=500){
          var backup=ProbeTarget(address,line.Port,nic.Index,"github.com","/robots.txt",200,Math.Min(3800,remaining));
          if(backup.Success)return new ProbeResult(address,"备用 HTTPS 检测通过");
          reason+="，备用检测"+backup.Reason;
        }
        reasons.Add(address.Address+":"+line.Port+" "+reason);
      }
      return new ProbeResult(null,reasons.Count==0?"没有候选地址通过验证":String.Join(" / ",reasons));
    }
  }
}
