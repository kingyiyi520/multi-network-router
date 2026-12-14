using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace SplitWifi {
  internal static class RouterLog {
    const int MaxBytes=512*1024;
    const int ArchiveCount=2;
    static readonly object Sync=new object();
    static readonly UTF8Encoding Utf8=new UTF8Encoding(false);
    static int version;
    static string problem="";
    public static string DirectoryPath { get { return Store.FileIn("logs"); } }
    public static int Version { get { lock(Sync)return version; } }
    public static string Problem { get { lock(Sync)return problem; } }

    static string LogFile(int index) {
      return Path.Combine(DirectoryPath,index==0?"router.log":"router."+index+".log");
    }

    static string SingleLine(string value) {
      var text=new StringBuilder();
      foreach(char c in value??""){
        if(text.Length>=800)break;
        text.Append(Char.IsControl(c)?' ':c);
      }
      return text.ToString();
    }

    public static void Write(bool warning,string category,string message) {
      var row=DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz",CultureInfo.InvariantCulture)+
        (warning?"  [警告]  ":"  [信息]  ")+SingleLine(category)+"  "+SingleLine(message)+Environment.NewLine;
      byte[] bytes=Utf8.GetBytes(row);
      lock(Sync) {
        try {
          Directory.CreateDirectory(DirectoryPath);
          string current=LogFile(0);
          if(File.Exists(current) && new FileInfo(current).Length+bytes.Length>MaxBytes) {
            for(int i=ArchiveCount;i>0;i--){
              string previous=LogFile(i-1),next=LogFile(i);
              if(!File.Exists(previous))continue;
              if(File.Exists(next))File.Replace(previous,next,null);
              else File.Move(previous,next);
            }
          }
          using(var stream=new FileStream(current,FileMode.Append,FileAccess.Write,FileShare.Read|FileShare.Delete))
            stream.Write(bytes,0,bytes.Length);
          problem="";
        } catch(IOException) { problem="暂时无法写入日志。"; }
        catch(UnauthorizedAccessException) { problem="无法写入日志，请检查程序文件夹的访问权限。"; }
        version++;
      }
    }

    public static string Recent(int count) {
      lock(Sync) {
        var rows=new Queue<string>(count);
        for(int index=ArchiveCount;index>=0;index--) {
          string path=LogFile(index);
          if(!File.Exists(path))continue;
          try {
            using(var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
            using(var reader=new StreamReader(stream,Utf8)) {
              string row;
              while((row=reader.ReadLine())!=null) {
                if(rows.Count==count)rows.Dequeue();
                rows.Enqueue(row);
              }
            }
          } catch(IOException) { }
          catch(UnauthorizedAccessException) { }
        }
        return String.Join(Environment.NewLine,rows);
      }
    }
  }
}
