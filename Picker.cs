using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Interop;
using Microsoft.Win32;
using Drawing=System.Drawing;

namespace SplitWifi {
  static class Icons {
    static Dictionary<string,ImageSource> cache=new Dictionary<string,ImageSource>(StringComparer.OrdinalIgnoreCase);
    public static ImageSource Get(string exe) {
      if(String.IsNullOrEmpty(exe))return null;
      ImageSource found;
      if(cache.TryGetValue(exe,out found))return found;
      try {
        var options=new List<string>();
        foreach(var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)))using(process){
          try{options.Add(process.MainModule.FileName);}catch{}
        }
        foreach(var root in new[]{Registry.CurrentUser,Registry.LocalMachine}){
          using(var key=root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\"+exe)){
            if(key!=null)options.Add(Convert.ToString(key.GetValue("")).Trim('"'));
          }
        }
        if(exe=="steam.exe"||exe=="steamwebhelper.exe"){
          using(var key=Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam")){
            if(key!=null)options.Add(Convert.ToString(key.GetValue("SteamExe")));
          }
        }
        foreach(string path in options.Where(x=>x.Length>3&&x[1]==':'&&File.Exists(x))){
          using(var ico=Drawing.Icon.ExtractAssociatedIcon(path))if(ico!=null){
            found=Imaging.CreateBitmapSourceFromHIcon(ico.Handle,Int32Rect.Empty,BitmapSizeOptions.FromEmptyOptions());found.Freeze();break;
          }
        }
      }catch{}
      cache[exe]=found;return found;
    }
  }
  static class Picker {
    public static string Choose(Window w,Prefs p) {
      var dlg=new Window{Title="添加应用",Width=490,Height=513,ResizeMode=ResizeMode.NoResize,
        Owner=w,WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false,
        Background=w.Background,Foreground=w.Foreground,FontFamily=w.FontFamily,FontSize=14,Resources=w.Resources};
      Desk.Dark(dlg);
      string selected=null;
      var stack=new StackPanel{Margin=new Thickness(22,17,22,12)};dlg.Content=stack;
      stack.Children.Add(new TextBlock{Text="选择应用进程",Style=(Style)w.Resources["H2"]});
      stack.Children.Add(new TextBlock{Text="按文件名匹配同名进程，添加后可更改首选网络。",Margin=new Thickness(0,6,0,14),Style=(Style)w.Resources["Note"]});
      var grid=new DockPanel();stack.Children.Add(grid);
      var browse=new Button{Content="浏览文件",Margin=new Thickness(10,0,0,0)};DockPanel.SetDock(browse,Dock.Right);grid.Children.Add(browse);
      var feed=new TextBox{MaxLength=240,ToolTip="输入进程名或搜索，例如 msedge.exe"};grid.Children.Add(feed);
      var label=new TextBlock{Text="运行中的程序",Margin=new Thickness(0,17,0,8),Style=(Style)w.Resources["Note"]};stack.Children.Add(label);
      var list=new ListBox{Height=201,Background=new SolidColorBrush(Color.FromRgb(34,39,47)),BorderBrush=new SolidColorBrush(Color.FromRgb(57,64,76)),
        Foreground=w.Foreground,Padding=new Thickness(4),FontSize=14};
      var style=new Style(typeof(ListBoxItem));style.Setters.Add(new Setter(Control.PaddingProperty,new Thickness(6,5,6,5)));
      list.ItemContainerStyle=style;
      list.Resources[SystemColors.HighlightBrushKey]=new SolidColorBrush(Color.FromRgb(43,85,125));
      list.Resources[SystemColors.InactiveSelectionHighlightBrushKey]=new SolidColorBrush(Color.FromRgb(53,72,95));
      list.Resources[SystemColors.InactiveSelectionHighlightTextBrushKey]=Brushes.White;
      ScrollViewer.SetHorizontalScrollBarVisibility(list,ScrollBarVisibility.Disabled);
      stack.Children.Add(list);
      var note=new TextBlock{Margin=new Thickness(0,10,0,13),Text="添加后可选择首选线路和断线策略。",Foreground=new SolidColorBrush(Color.FromRgb(175,186,203))};
      stack.Children.Add(note);
      var bar=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};stack.Children.Add(bar);
      var cancel=new Button{Content="取消",IsCancel=true,MinWidth=82,Margin=new Thickness(0,0,10,0)};
      var add=new Button{Content="添加规则",IsDefault=true,Style=(Style)w.Resources["Action"]};
      bar.Children.Add(cancel);bar.Children.Add(add);
      var running=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      foreach(var proc in Process.GetProcesses())using(proc){
        try{if(proc.SessionId!=0 && proc.Id!=Process.GetCurrentProcess().Id && proc.ProcessName!="mihomo"){
          string f=AppRule.Name(proc.ProcessName);
          if(p.Find(f)==p.Other)running.Add(f);
        }}catch{}
      }
      var all=running.OrderBy(n=>n).ToList();
      list.ItemsSource=all;
      feed.TextChanged+=delegate{list.SelectedIndex=-1;list.ItemsSource=all.Where(n=>n.IndexOf(feed.Text.Trim(),StringComparison.OrdinalIgnoreCase)>=0).ToList();
        label.Text=list.Items.Count==0?"没有匹配项，可直接添加输入的文件名":"运行中的程序";};
      browse.Click+=delegate{
        var pick=new OpenFileDialog{Title="选择应用程序",Filter="应用程序 (*.exe)|*.exe",CheckFileExists=true};
        if(pick.ShowDialog(dlg)==true){feed.Text=Path.GetFileName(pick.FileName);feed.Focus();}
      };
      Action accept=delegate{
        try{
          var n=AppRule.Name((list.SelectedItem as string)??feed.Text);
          if(p.Find(n)!=p.Other)throw new Exception(n+" 已有规则，请在主界面更改。");
          selected=n;dlg.DialogResult=true;
        }catch(Exception e){note.Text=e.Message;note.Foreground=Brushes.SandyBrown;}
      };
      add.Click+=delegate{accept();};list.MouseDoubleClick+=delegate{if(list.SelectedIndex>=0)accept();};
      dlg.Loaded+=delegate{feed.Focus();};
      dlg.ShowDialog();return selected;
    }
  }
}
