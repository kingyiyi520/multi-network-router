using System;
using System.Runtime.InteropServices;
using System.ComponentModel;
using System.Net;
using System.IO;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace SplitWifi {
  public class ProxyState {
    public int Flags {get;set;}
    public string Server {get;set;}
    public string Except {get;set;}
    public string Pac {get;set;}
    public bool Same(ProxyState other){
      return other!=null && Flags==other.Flags && (Server??"")== (other.Server??"") && (Except??"")== (other.Except??"") && (Pac??"")== (other.Pac??"");
    }
    public bool Local {get{return (Flags&2)!=0 && Server==CoreHost.Target;}}
    public static ProxyState Desired(ProxyState old){
      return new ProxyState{Server=CoreHost.Target,Flags=3,Except="localhost;127.*;[::1];<local>",Pac=old.Pac};
    }
  }

  public interface IProxyOps {ProxyState Read();void Write(ProxyState state);}
  public class WinProxy:IProxyOps {
    // INTERNET_PER_CONN_OPTION uses a union containing both a DWORD and an LPWSTR.
    [StructLayout(LayoutKind.Sequential)]struct Option { public int Type;public IntPtr Value; }
    [StructLayout(LayoutKind.Sequential)]struct Options {public int Size;public IntPtr Conn;public int Count,Error;public IntPtr Items;}
    [DllImport("wininet.dll",EntryPoint="InternetQueryOptionW",SetLastError=true)]static extern bool Query(IntPtr h,int key,ref Options data,ref int sz);
    [DllImport("wininet.dll",EntryPoint="InternetSetOptionW",SetLastError=true)]static extern bool Set(IntPtr h,int key,ref Options data,int sz);
    [DllImport("wininet.dll",EntryPoint="InternetSetOptionW",SetLastError=true)]static extern bool Refresh(IntPtr h,int key,IntPtr empty,int z);
    [DllImport("kernel32.dll")]static extern IntPtr GlobalFree(IntPtr addr);
    static int Width=Marshal.SizeOf(typeof(Option));
    static Options NewList(){
      var o=new Options{Size=Marshal.SizeOf(typeof(Options)),Count=4,Items=Marshal.AllocHGlobal(4*Width)};
      Marshal.Copy(new byte[4*Width],0,o.Items,4*Width);return o;
    }
    static void Put(Options o,int i,int type,IntPtr value){Marshal.StructureToPtr(new Option{Type=type,Value=value},IntPtr.Add(o.Items,i*Width),false);}
    static IntPtr Value(Options o,int i){return ((Option)Marshal.PtrToStructure(IntPtr.Add(o.Items,i*Width),typeof(Option))).Value;}
    static string Str(Options o,int i){return Marshal.PtrToStringUni(Value(o,i))??"";}
    public ProxyState Read(){
      Options o=NewList();
      try{
        for(int i=0;i<4;i++)Put(o,i,i==0?10:i+1,IntPtr.Zero);
        int len=o.Size;
        if(!Query(IntPtr.Zero,75,ref o,ref len))throw new Win32Exception(Marshal.GetLastWin32Error(),"无法读取 Windows 用户代理。");
        return new ProxyState{Flags=unchecked((int)Value(o,0).ToInt64()),Server=Str(o,1),Except=Str(o,2),Pac=Str(o,3)};
      }finally{
        for(int i=1;i<4;i++){var ptr=Value(o,i);if(ptr!=IntPtr.Zero)GlobalFree(ptr);}
        Marshal.FreeHGlobal(o.Items);
      }
    }
    public void Write(ProxyState state){
      Options o=NewList();
      try{
        Put(o,0,1,new IntPtr(state.Flags));
        var arr=new[]{state.Server,state.Except,state.Pac};
        for(int i=0;i<3;i++)Put(o,i+1,i+2,String.IsNullOrEmpty(arr[i])?IntPtr.Zero:Marshal.StringToHGlobalUni(arr[i]));
        if(!Set(IntPtr.Zero,75,ref o,o.Size))throw new Win32Exception(Marshal.GetLastWin32Error(),"Windows 未允许更改当前用户代理。");
        foreach(int f in new[]{39,37,95})Refresh(IntPtr.Zero,f,IntPtr.Zero,0);
      }finally{
        for(int i=1;i<4;i++){var ptr=Value(o,i);if(ptr!=IntPtr.Zero)Marshal.FreeHGlobal(ptr);}
        Marshal.FreeHGlobal(o.Items);
      }
    }
  }
  public class LeaseRecord {
    public string Token {get;set;}
    public ProxyState Before {get;set;}
    public ProxyState Applied {get;set;}
  }
  public class ProxyLease {
    public readonly string PathName;
    readonly IProxyOps ops;
    public ProxyLease(IProxyOps sys,string file){ops=sys;PathName=file;}
    public static ProxyLease Windows(){return new ProxyLease(new WinProxy(),Store.FileIn("restore.dat"));}
    public bool Pending{get{return File.Exists(PathName);}}
    public LeaseRecord Backup(){
      var raw=ProtectedData.Unprotect(Convert.FromBase64String(File.ReadAllText(PathName)),null,DataProtectionScope.CurrentUser);
      var b=Store.Json.Deserialize<LeaseRecord>(Encoding.UTF8.GetString(raw));
      if(b==null||b.Before==null||!ProxyState.Desired(b.Before).Same(b.Applied))throw new Exception("还原记录无效。请检查 Windows 代理设置。");
      return b;
    }
    public string Begin(Action<string> guard){
      if(Pending){
        if(ops.Read().Local)throw new Exception("有上次运行留下的本地代理，请先点还原。");
        File.Delete(PathName);
      }
      var before=ops.Read();
      if(before.Local)throw new Exception("Windows 已指向相同端口，但没有本次还原记录。请先核对系统代理。");
      var b=new LeaseRecord{Token=Guid.NewGuid().ToString("N"),Before=before,Applied=ProxyState.Desired(before)};
      var bytes=ProtectedData.Protect(Encoding.UTF8.GetBytes(Store.Json.Serialize(b)),null,DataProtectionScope.CurrentUser);
      Store.Save(PathName,Convert.ToBase64String(bytes));
      try{
        if(guard!=null)guard(b.Token);
        if(!ops.Read().Same(before))throw new Exception("系统代理发生变化，已取消启用。");
        ops.Write(b.Applied);
        if(!ops.Read().Same(b.Applied))throw new Exception("接管后的代理校验未通过。");
        return b.Token;
      }catch{Restore(b.Token);throw;}
    }
    public bool Current(string token){
      if(!Pending)return false;
      var b=Backup();return b.Token==token && ops.Read().Same(b.Applied);
    }
    public bool Restore(string token){
      if(!Pending)return false;
      var b=Backup();
      if(token!=null&&b.Token!=token)return false;
      var current=ops.Read();
      bool own=current.Same(b.Applied);
      if(own){
        ops.Write(b.Before);
        if(!ops.Read().Same(b.Before))throw new Exception("Windows 代理还原校验失败，请在网络设置中核对。");
      }else if(current.Local)throw new Exception("本地代理的其他选项已更改，请核对 Windows 代理设置。");
      if(File.Exists(PathName)&&Backup().Token==b.Token)File.Delete(PathName);
      return own;
    }
  }

  public static class Shell {
    public static bool IsAdmin{get{return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);}}
    public static string Exe{get{return Process.GetCurrentProcess().MainModule.FileName;}}
    const string StartupKey=@"Software\Microsoft\Windows\CurrentVersion\Run";
    const string ValueName="MultiNetworkRouter";
    public static bool Startup{
      get{using(var k=Registry.CurrentUser.OpenSubKey(StartupKey))return k!=null && (k.GetValue(ValueName) as string)=="\""+Exe+"\" --tray";}
      set{
        using(var k=Registry.CurrentUser.CreateSubKey(StartupKey)){
          if(value)k.SetValue(ValueName,"\""+Exe+"\" --tray",RegistryValueKind.String);
          else if(Startup)k.DeleteValue(ValueName,false);
        }
      }
    }
    public static void StartGuard(string token) {
      using(var ready=new EventWaitHandle(false,EventResetMode.ManualReset,@"Local\DualWifiReady_"+token)){
        var si=new ProcessStartInfo(Exe,"--guard "+Process.GetCurrentProcess().Id+" "+token);
        si.UseShellExecute=false;si.CreateNoWindow=true;
        using(var watcher=Process.Start(si)){
          if(!ready.WaitOne(5500))throw new IOException("还原保护未就绪，已取消启用。");
        }
      }
    }
    public static void Guard(string[] args){
      int pid;Guid id;
      if(args.Length!=3 || !int.TryParse(args[1],out pid) || !Guid.TryParseExact(args[2],"N",out id))return;
      var lease=ProxyLease.Windows();
      try{
        using(var parent=Process.GetProcessById(pid)){
          if(!String.Equals(parent.MainModule.FileName,Exe,StringComparison.OrdinalIgnoreCase))return;
          using(var ready=EventWaitHandle.OpenExisting(@"Local\DualWifiReady_"+args[2]))ready.Set();
          while(!parent.WaitForExit(1300))if(!lease.Pending || lease.Backup().Token!=args[2])return;
        }
        if(lease.Pending)lease.Restore(args[2]);
      }catch{}
    }
  }
}
