using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SplitWifi {
  internal sealed class RateRoute {
    public string AppKey,LineId;
    public int OutputPort;
    public Limits App,Line;
    public double BytesPerSecond(bool app,bool upload) {
      var limits=app?App:Line;
      return (double)(upload?limits.Upload:limits.Download)*125000;
    }
  }
  internal sealed class RateBudget {
    sealed class Bucket {
      public double Tokens,Speed;
      public long At;
      public void Accrue(long now,double speed) {
        if(At!=0)Tokens=Math.Min(Math.Max(1,speed*.075),Tokens+(now-At)*Speed/Stopwatch.Frequency);
        At=now;Speed=speed;
      }
    }
    readonly Dictionary<string,Bucket> buckets=new Dictionary<string,Bucket>();
    readonly object sync=new object();
    Bucket Get(string key,double speed,long now) {
      if(speed==0)return null;
      Bucket value;
      if(!buckets.TryGetValue(key,out value)){value=new Bucket();buckets[key]=value;}
      value.Accrue(now,speed);return value;
    }
    public async Task<int> Take(RateRoute route,bool upload,int remaining,CancellationToken token) {
      double app=route.BytesPerSecond(true,upload),line=route.BytesPerSecond(false,upload);
      if(app==0&&line==0)return remaining;
      string direction=upload?"/up":"/down";
      while(true) {
        token.ThrowIfCancellationRequested();
        int delay;
        lock(sync) {
          long now=Stopwatch.GetTimestamp();
          Bucket shared=Get("line/"+route.LineId+direction,line,now);
          Bucket privateBudget=Get("app/"+route.AppKey+direction,app,now);
          int send=remaining;
          if(shared!=null)send=(int)Math.Min(send,Math.Floor(shared.Tokens));
          if(privateBudget!=null)send=(int)Math.Min(send,Math.Floor(privateBudget.Tokens));
          double slow=app==0?line:line==0?app:Math.Min(app,line);
          int target=(int)Math.Min(remaining,Math.Max(1,slow/45));
          if(send>=target) {
            if(shared!=null)shared.Tokens-=send;
            if(privateBudget!=null)privateBudget.Tokens-=send;
            return send;
          }
          double wait=0;
          if(shared!=null)wait=Math.Max(wait,(target-shared.Tokens)/line);
          if(privateBudget!=null)wait=Math.Max(wait,(target-privateBudget.Tokens)/app);
          delay=Math.Max(1,(int)Math.Ceiling(wait*1000));
        }
        await Task.Delay(delay,token).ConfigureAwait(false);
      }
    }
  }
  internal sealed class RateGateway:IDisposable {
    readonly TcpListener listener=new TcpListener(IPAddress.Loopback,0);
    readonly CancellationTokenSource exit=new CancellationTokenSource();
    readonly RateBudget budget=new RateBudget();
    readonly ConcurrentDictionary<long,Pipe> pipes=new ConcurrentDictionary<long,Pipe>();
    readonly Task accept;
    long sequence;
    readonly string password;
    volatile Dictionary<string,RateRoute> routes=new Dictionary<string,RateRoute>(StringComparer.Ordinal);
    public readonly int Port;
    internal RateGateway(string password) {
      this.password=password;
      listener.Start(128);
      Port=((IPEndPoint)listener.LocalEndpoint).Port;
      accept=Accept();
    }
    public void SetRoutes(Dictionary<string,RateRoute> routes){this.routes=routes;}
    static readonly byte[] Okay=Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n");
    static readonly byte[] Error=Encoding.ASCII.GetBytes("HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
    sealed class Pipe {
      public readonly TcpClient Client;
      public readonly TcpClient Uplink=new TcpClient(AddressFamily.InterNetwork);
      public Pipe(TcpClient client){Client=client;}
      public void Close(){
        try{Client.Close();}catch(SocketException){}
        try{Uplink.Close();}catch(SocketException){}
      }
    }
    async Task Accept() {
      var token=exit.Token;
      while(!token.IsCancellationRequested) {
        try{
          var client=await listener.AcceptTcpClientAsync().ConfigureAwait(false);
          if(token.IsCancellationRequested||pipes.Count>=1024){client.Close();continue;}
          long id=Interlocked.Increment(ref sequence);
          var pipe=new Pipe(client);pipes[id]=pipe;
          var scheduled=Serve(id,pipe,token);
        }catch(ObjectDisposedException){return;}
        catch(SocketException){if(token.IsCancellationRequested)return;}
        if(!token.IsCancellationRequested&&pipes.Count>=1024)await Task.Delay(40).ConfigureAwait(false);
      }
    }
    async Task Serve(long id,Pipe pipe,CancellationToken token) {
      try{
        pipe.Client.NoDelay=true;
        var input=pipe.Client.GetStream();
        var header=await Timed(Headers(input,token),token).ConfigureAwait(false);
        string[] lines=header.Split(new[]{"\r\n"},StringSplitOptions.None);
        string[] request=lines[0].Split(' ');
        Uri destination;
        if(request.Length!=3||request[0]!="CONNECT"||
          !Uri.TryCreate("http://"+request[1],UriKind.Absolute,out destination)||destination.Port<1||
          destination.UserInfo!=""||destination.AbsolutePath!="/"||destination.Query!=""||destination.Fragment!=""||
          request[1].LastIndexOf(':')<=0) throw new IOException("Expected CONNECT authority.");
        string auth=lines.FirstOrDefault(s=>s.StartsWith("Proxy-Authorization: Basic ",StringComparison.OrdinalIgnoreCase));
        if(auth==null)throw new IOException("Missing proxy authorization.");
        string identity=Encoding.ASCII.GetString(Convert.FromBase64String(auth.Substring("Proxy-Authorization: Basic ".Length)));
        int separator=identity.IndexOf(':');
        RateRoute route;
        if(separator<1||!String.Equals(identity.Substring(separator+1),password,StringComparison.Ordinal)||
          !routes.TryGetValue(identity.Substring(0,separator),out route))throw new IOException("Unknown rate route.");
        await Timed(pipe.Uplink.ConnectAsync(IPAddress.Loopback,route.OutputPort),token).ConfigureAwait(false);
        pipe.Uplink.NoDelay=true;
        var output=pipe.Uplink.GetStream();
        string connect="CONNECT "+request[1]+" HTTP/1.1\r\nHost: "+request[1]+"\r\nProxy-Authorization: Basic "+
          Convert.ToBase64String(Encoding.ASCII.GetBytes("relay:"+password))+"\r\n\r\n";
        var bytes=Encoding.ASCII.GetBytes(connect);
        await Timed(output.WriteAsync(bytes,0,bytes.Length,token),token).ConfigureAwait(false);
        string response=await Timed(Headers(output,token),token).ConfigureAwait(false);
        if(!response.StartsWith("HTTP/1.",StringComparison.Ordinal)||response.Split(' ').ElementAtOrDefault(1)!="200")
          throw new IOException("Local routing endpoint refused request.");
        await Timed(input.WriteAsync(Okay,0,Okay.Length,token),token).ConfigureAwait(false);
        await Task.WhenAll(Transfer(pipe,input,output,pipe.Uplink.Client,route,true,token),
          Transfer(pipe,output,input,pipe.Client.Client,route,false,token)).ConfigureAwait(false);
      }catch(Exception e){HandleFailure(e,pipe);}
      finally{pipe.Close();Pipe unused;pipes.TryRemove(id,out unused);}
    }
    static void HandleFailure(Exception e,Pipe pipe) {
      if(e is IOException || e is InvalidOperationException || e is FormatException || e is SocketException || e is OperationCanceledException || e is TimeoutException){
        try{if(pipe.Client.Connected)pipe.Client.Client.Send(Error,SocketFlags.None);}catch(SocketException){}catch(ObjectDisposedException){}
      }else{System.Diagnostics.Trace.TraceError(e.GetType().Name);}
    }
    async Task Transfer(Pipe pipe,NetworkStream source,NetworkStream target,Socket output,RateRoute route,bool upload,CancellationToken token) {
      try{
        var bytes=new byte[32768];
        int n;
        while((n=await source.ReadAsync(bytes,0,bytes.Length,token).ConfigureAwait(false))>0) {
          int sent=0;
          while(sent<n){
            int quota=await budget.Take(route,upload,n-sent,token).ConfigureAwait(false);
            await target.WriteAsync(bytes,sent,quota,token).ConfigureAwait(false);
            sent+=quota;
          }
        }
        try{output.Shutdown(SocketShutdown.Send);}catch(SocketException){}catch(ObjectDisposedException){}
      }catch(IOException){pipe.Close();}
      catch(SocketException){pipe.Close();}
      catch(OperationCanceledException){pipe.Close();}
      catch(ObjectDisposedException){pipe.Close();}
    }
    static async Task<string> Headers(NetworkStream stream,CancellationToken token) {
      var bytes=new byte[1];var header=new StringBuilder();int state=0;
      while(header.Length<8192&&await stream.ReadAsync(bytes,0,1,token).ConfigureAwait(false)==1){
        char c=(char)bytes[0];header.Append(c);
        state=(c=="\r\n\r\n"[state])?state+1:(c=='\r'?1:0);
        if(state==4)return header.ToString();
      }
      throw new IOException("Proxy header incomplete.");
    }
    static async Task Timed(Task task,CancellationToken token) {
      using(var timer=CancellationTokenSource.CreateLinkedTokenSource(token)){
        if(await Task.WhenAny(task,Task.Delay(9500,timer.Token)).ConfigureAwait(false)!=task){
          var observed=task.ContinueWith(t=>{var ignored=t.Exception;},TaskContinuationOptions.OnlyOnFaulted);
          throw new TimeoutException();
        }
        timer.Cancel();
        await task.ConfigureAwait(false);
      }
    }
    static async Task<T> Timed<T>(Task<T> task,CancellationToken token) {
      await Timed((Task)task,token).ConfigureAwait(false);return await task.ConfigureAwait(false);
    }
    public void Dispose() {
      exit.Cancel();listener.Stop();
      foreach(var pipe in pipes.Values)pipe.Close();
      try{accept.Wait(500);}catch(AggregateException){}
      exit.Dispose();
    }
  }
}
