using System;
using System.Collections.Generic;
using System.Diagnostics;
using Microsoft.Win32;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Forms=System.Windows.Forms;
using IO=System.IO;
using Drawing=System.Drawing;

namespace SplitWifi {
  static class Program {
    [STAThread] public static int Main(string[] args){
      if(args.Length>0&&args[0]=="--guard"){Shell.Guard(args);return 0;}
      bool preview=args.Contains("--preview");
      if(args.Contains("--test")||args.Contains("--import-legacy")) {
        try{
          if(args[0]=="--import-legacy") {
            if(args.Length!=2 || IO.File.Exists(Store.FileIn("settings.json")))return 2;
            Prefs.ImportLegacy(IO.File.ReadAllText(args[1])).Save();
          }else{
            var p=Prefs.Load();var links=new LinkMonitor().Check(p,true);
            Store.Save(Store.FileIn("test-result.txt"),Session.SelfTest(p,links));
          }
          return 0;
        }catch(Exception ex){
          Store.Save(Store.FileIn("test-result.txt"),ex.Message);
          return 1;
        }
      }
      bool first;
      using(var mutex=new Mutex(true,@"Local\MultiNetworkRouter_62A911"+(preview?"_preview":""),out first)){
        if(!first){
          try{using(var e=EventWaitHandle.OpenExisting(@"Local\MultiNetworkRouter_Show_62A911"))e.Set();}catch{}
          return 0;
        }
        var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
        try{
          var desk=new Desk(preview);
          if(preview){desk.Captures();return 0;}
          desk.Start(args.Contains("--tray"));
          return app.Run();
        }catch(Exception e){
          if(preview)IO.File.WriteAllText(IO.Path.Combine(Store.Root,"preview-error.txt"),e.ToString());
          else MessageBox.Show(e.Message,"多线路分流",MessageBoxButton.OK,MessageBoxImage.Error);
          return 1;
        }
      }
    }
  }

  class Desk {
    [DllImport("dwmapi.dll")]static extern int DwmSetWindowAttribute(IntPtr h,int attr,ref int val,int len);
    public Window w;
    Prefs p;
    Links links;
    LinkMonitor monitor=new LinkMonitor();
    Session session=new Session();
    Forms.NotifyIcon tray;
    DispatcherTimer timer=new DispatcherTimer();
    EventWaitHandle show;
    bool closeNow,doing,reading,stopping,suppress,enabled,initial=true;
    int edits,applied,addressChanged;
    int displayedLogVersion=-1;
    bool preview;
    DateTime noticeUntil=DateTime.MinValue;
    string startupError="";
    public T E<T>(string name) where T:class {return (T)w.FindName(name);}
    TextBlock T(string name){return E<TextBlock>(name);}
    Button B(string name){return E<Button>(name);}
    ComboBox C(string name){return E<ComboBox>(name);}
    TextBox X(string name){return E<TextBox>(name);}
    static Brush Ink(string hex){var b=(SolidColorBrush)new BrushConverter().ConvertFromString(hex); b.Freeze();return b;}
    static readonly Brush Muted=Ink("#AFBACB"),White=Ink("#F5F7FA"),Mint=Ink("#6ADCC3"),Sky=Ink("#8BCAFF"),Amber=Ink("#F7BF81"),Dim=Ink("#778394"),RuleLine=Ink("#2A303A");
    public static void Dark(Window win){
      win.SourceInitialized+=delegate{int v=1;try{DwmSetWindowAttribute(new WindowInteropHelper(win).Handle,20,ref v,4);}catch{}};
    }
    public Desk(bool isPreview){
      preview=isPreview;
      try{p=Prefs.Load();}catch(Exception e){p=Prefs.Default();startupError="读取设置失败，已显示默认规则。"+e.Message;}
      using(var st=Assembly.GetExecutingAssembly().GetManifestResourceStream("Main.xaml"))w=(Window)XamlReader.Load(st);
      Dark(w);
      w.Height=Math.Min(w.Height,SystemParameters.WorkArea.Height-8);w.Width=Math.Min(w.Width,SystemParameters.WorkArea.Width-8);
      var icon=Drawing.Icon.ExtractAssociatedIcon(Shell.Exe);
      if(icon!=null)using(icon){w.Icon=Imaging.CreateBitmapSourceFromHIcon(icon.Handle,Int32Rect.Empty,BitmapSizeOptions.FromEmptyOptions());E<Image>("Logo").Source=w.Icon;}
      foreach(string tab in new[]{"Rules","Lines","Live","Logs","Settings"}){
        string current=tab;
        E<RadioButton>(tab+"Tab").Checked+=delegate{Page(current);};
      }
      B("Power").Click+=delegate{Switch();};
      B("Quit").Click+=delegate{Quit();};
      B("Rescan").Click+=delegate{Refresh(true);};
      B("CheckCore").Click+=delegate{Test();};
      B("SaveSettings").Click+=delegate{SaveSettings();};
      B("Restore").Click+=delegate{Recover();};
      B("Add").Click+=delegate{AddApp();};
      B("AddLine").Click+=delegate{EditLine(null);};
      B("ImportOld").Click+=delegate{Import();};
      B("RefreshLogs").Click+=delegate{ReloadLogs(true);};
      B("CopyLogs").Click+=delegate{CopyLogs();};
      B("OpenLogs").Click+=delegate{OpenLogs();};
      X("Find").TextChanged+=delegate{Filter();};
      C("Mode").ItemsSource=new[]{"系统代理","增强模式 · TUN"};
      C("Mode").SelectionChanged+=delegate{T("ModeHint").Text=C("Mode").SelectedIndex==1?
        "需管理员权限，会创建临时虚拟网卡并改变路由。适用于忽略系统代理的应用，可能与其他 VPN 冲突。":
        "无需管理员权限。适用于使用 Windows 系统代理的应用，独立联网的软件可能不遵循规则。";};
      w.PreviewKeyDown+=delegate(object sender,KeyEventArgs e){
        if(Keyboard.Modifiers==ModifierKeys.Control&&e.Key==Key.F){E<RadioButton>("RulesTab").IsChecked=true;X("Find").Focus();X("Find").SelectAll();e.Handled=true;}
        if(e.Key==Key.Escape&&X("Find").IsKeyboardFocusWithin){X("Find").Clear();e.Handled=true;}
      };
      LoadSettings();
      SetHeader(E<Grid>("LiveHead"),new[]{"进程","目标地址","协议","实际出口","已下载"},new[]{1.35,2.05,.58,1.05,.65});
      BuildRules();BuildLines();
      SyncColumns("RuleScroll","Head","DefaultRow");SyncColumns("LineScroll","LineHead");SyncColumns("LiveScroll","LiveHead");
      Status();initial=false;
    }
    void AlignColumns(string name,params string[] targets){
      var sc=E<ScrollViewer>(name);
      if(sc.ViewportWidth<=0)return;
      double side=Math.Max(0,sc.ActualWidth-sc.ViewportWidth);
      foreach(string key in targets) {
        var grid=E<Grid>(key);if(Math.Abs(grid.Margin.Right-side)>0.75)grid.Margin=new Thickness(0,0,side,0);
      }
    }
    void SyncColumns(string name,params string[] targets){
      var sc=E<ScrollViewer>(name);
      sc.ScrollChanged+=delegate{AlignColumns(name,targets);};
      sc.SizeChanged+=delegate{AlignColumns(name,targets);};
      sc.LayoutUpdated+=delegate{if(sc.IsVisible)AlignColumns(name,targets);};
    }
    public void Start(bool hidden){
      RouterLog.Write(false,"程序","多线路分流 v"+Assembly.GetExecutingAssembly().GetName().Version.ToString(3)+" 已启动。");
      if(startupError!="")RouterLog.Write(true,"设置",startupError);
      show=new EventWaitHandle(false,EventResetMode.AutoReset,@"Local\MultiNetworkRouter_Show_62A911");
      tray=new Forms.NotifyIcon{Text="多线路分流 · 未启用",Icon=Drawing.Icon.ExtractAssociatedIcon(Shell.Exe),Visible=true};
      tray.DoubleClick+=delegate{Reveal();};
      var menu=new Forms.ContextMenuStrip();
      menu.Items.Add("打开多线路分流",null,delegate{Reveal();});
      var sw=menu.Items.Add("启用分流",null,delegate{Switch();});
      menu.Items.Add("检测网络",null,delegate{Refresh(true);});
      menu.Items.Add(new Forms.ToolStripSeparator());menu.Items.Add("退出并还原代理",null,delegate{Quit();});
      menu.Opening+=delegate{sw.Text=enabled?"停用分流并还原":"启用分流";sw.Enabled=!doing;};
      tray.ContextMenuStrip=menu;
      w.Closing+=delegate(object sender,System.ComponentModel.CancelEventArgs e){
        if(closeNow)return;
        e.Cancel=true;
        w.Hide();
        if(!hintShown){hintShown=true;tray.ShowBalloonTip(2400,"多线路分流","已最小化到托盘。双击可以打开，右键可退出并还原。",Forms.ToolTipIcon.Info);}
      };
      Application.Current.SessionEnding+=delegate{closeNow=true;try{session.Stop();}catch{}if(tray!=null)tray.Dispose();};
      NetworkChange.NetworkAddressChanged+=AddressChanged;
      NetworkChange.NetworkAvailabilityChanged+=AddressChanged;
      Application.Current.Exit+=delegate{
        NetworkChange.NetworkAddressChanged-=AddressChanged;
        NetworkChange.NetworkAvailabilityChanged-=AddressChanged;
        try{session.Stop();}catch{}if(tray!=null)tray.Dispose();
        RouterLog.Write(false,"程序","已退出。");
      };
      timer.Interval=TimeSpan.FromSeconds(2);
      timer.Tick+=delegate{
        if(show.WaitOne(0))Reveal();
        Refresh(false);
        if(w.IsVisible && E<RadioButton>("LogsTab").IsChecked==true)ReloadLogs(false);
      };
      if(!hidden)w.Show();
      if(startupError!="")MessageBox.Show(w,startupError,"多线路分流");
      initial=false;
      timer.Start();w.Dispatcher.BeginInvoke(new Action(()=>Refresh(false)));
    }
    void AddressChanged(object sender,EventArgs args){ Interlocked.Exchange(ref addressChanged,1); }
    bool hintShown=false;
    void Reveal(){w.Show();if(w.WindowState==WindowState.Minimized)w.WindowState=WindowState.Normal;w.Activate();}
    void Page(string name){
      foreach(var s in new[]{"Rules","Lines","Live","Logs","Settings"})E<FrameworkElement>(s+"Page").Visibility=s==name?Visibility.Visible:Visibility.Collapsed;
      if(name=="Live"&&!preview)Refresh(false);
      if(name=="Logs")ReloadLogs(true);
      if(name=="Settings"&&!doing)LoadSettings();
    }

    void LoadSettings(){
      C("Mode").SelectedIndex=p.Tun?1:0;E<CheckBox>("StartLogin").IsChecked=Shell.Startup;
    }
    void SaveSettings(){
      try{
        var next=p.Copy();
        if(!enabled)next.Tun=C("Mode").SelectedIndex==1;
        next.Save();p=next;edits++;
        bool login=E<CheckBox>("StartLogin").IsChecked==true;
        if(login!=Shell.Startup) Shell.Startup=login;
        Notice("设置已保存。",false);
      }catch(Exception e){Error(e.Message);}
    }
    void Status(){
      T("PowerText").Text=doing?"处理中…":enabled?"停用分流":"启用分流";
      B("Power").Background=enabled?Ink("#304053"):Sky;B("Power").Foreground=enabled?White:Ink("#07213B");
      T("PowerState").Text=enabled?"已启用":"未启用";
      E<Ellipse>("PowerDot").Fill=enabled?Mint:Muted;
      B("Power").IsEnabled=!doing;B("Rescan").IsEnabled=!doing&&!reading;B("CheckCore").IsEnabled=!doing&&!enabled;
      B("Restore").IsEnabled=!doing&&!enabled&&session.Lease.Pending;
      B("ImportOld").IsEnabled=!doing&&!enabled;
      C("Mode").IsEnabled=!enabled&&!doing;
      B("SaveSettings").IsEnabled=!doing;
      E<Grid>("RulesPage").IsEnabled=!doing;E<Grid>("LinesPage").IsEnabled=!doing;
      if(tray!=null)tray.Text="多线路分流 · "+(enabled?"已启用":"未启用");
      T("BottomRight").Text=(p.Tun?"增强模式":"系统代理")+(links!=null?" · "+links.CheckedAt.ToString("HH:mm:ss"):"");
      if(DateTime.Now<noticeUntil)return;
      string info;
      if(doing)info="正在处理，请稍候…";
      else if(!enabled&&session.Lease.Pending)info="上次会话有还原记录，可在设置中核对。";
      else if(p.Lines.Count==0)info="在「线路」中添加要使用的网卡。";
      else if(links==null)info="正在检测已设置的线路…";
      else if(!p.Lines.Any(links.Ready))info="暂无可用线路，请检查网卡连接和手机代理。";
      else {
        var chosen=p.Select(p.Other,links);
        info=chosen!=null&&chosen.Hotspot?
          "其他应用"+(enabled?"当前可使用":"启用后可能使用")+"手机流量。可在应用规则中调整。":
          enabled?(p.Tun?"分流已启用。可在实时连接中核对出口。":"分流已启用，适用于使用 Windows 系统代理的应用。"):
          "规则已自动保存。点击「启用分流」后开始接管。";
      }
      T("Info").Foreground=Muted;T("Info").Text=info;T("Info").ToolTip=info;
    }
    void Notice(string text,bool warn){
      T("Info").Text=text;T("Info").ToolTip=text;T("Info").Foreground=warn?Amber:Mint;noticeUntil=DateTime.Now.AddSeconds(warn?18:6);
    }
    void Error(string msg){RouterLog.Write(true,"程序",msg);Notice(msg,true);if(w.IsVisible)MessageBox.Show(w,msg,"多线路分流",MessageBoxButton.OK,MessageBoxImage.Warning);
      else if(tray!=null)tray.ShowBalloonTip(3000,"多线路分流",msg,Forms.ToolTipIcon.Warning);}
    void Paint(Links snapshot) {
      links=snapshot;
      int online=p.Lines.Count(snapshot.Ready);
      T("ConnectedCount").Text=online+" / "+p.Lines.Count+" 条线路可用";
      E<Ellipse>("LineDot").Fill=online>0?Mint:Dim;
      var choice=p.Select(p.Other,snapshot);
      var route=T("RouteNow");route.Text=choice==null?"暂停连接":choice.Label;
      route.Foreground=choice==null?Amber:choice.Hotspot?Mint:Sky;route.ToolTip=route.Text;
      FillLineStates();ShowPlans();Status();
    }
    async void Refresh(bool force){
      if(doing||reading||initial||stopping||closeNow)return;
      reading=true;Status();
      int version=edits;
      try{
        if(force)RouterLog.Write(false,"检测","已手动请求检测网卡和热点代理。");
        bool changed=Interlocked.Exchange(ref addressChanged,0)!=0;
        var prefs=p.Copy();var snapshot=await Task.Run(()=>monitor.Check(prefs,force,changed));
        if(version!=edits||stopping)return;
        bool changes=version!=applied;
        if(enabled){
          await Task.Run(()=>session.Sync(prefs,snapshot,changes));
          applied=version;
        }
        if(version!=edits||stopping)return;
        if(links!=null&&enabled&&tray!=null){
          var from=prefs.Select(prefs.Other,links);var to=prefs.Select(prefs.Other,snapshot);
          if((from==null?"":from.Id)!=(to==null?"":to.Id))tray.ShowBalloonTip(2300,"默认出口已变化",
            to==null?"暂无可用线路。":"其他应用使用 "+to.Label+(to.Hotspot?"，可能消耗手机流量。":"。"),Forms.ToolTipIcon.Info);
        }
        Paint(snapshot);
        if(enabled&&E<RadioButton>("LiveTab").IsChecked==true&&w.IsVisible){
          try{var flows=await Task.Run(()=>session.Engine.Flows());PaintLive(flows);}catch{Notice("暂时读不到实时连接，正在重试。",true);}
        }
        if(!enabled)PaintLive(new List<Flow>());
        if(force){
          int count=prefs.Lines.Count(snapshot.Ready);
          Notice("已检测 "+prefs.Lines.Count+" 条线路，"+count+" 条可用。",count==0);
        }
      }catch(Exception e){
        string msg=e.Message;
        RouterLog.Write(true,"检测",msg);
        if(enabled){
          try{bool reset=session.Stop();if(reset)msg+=" 已还原原代理。";}catch(Exception er){msg+=" "+er.Message;}
          enabled=false;ShowPlans();PaintLive(new List<Flow>());
          if(tray!=null)tray.ShowBalloonTip(3000,"分流已停止",msg,Forms.ToolTipIcon.Warning);
        }
        Notice(msg,true);
      }finally{reading=false;Status();}
    }
    async Task Lock(){
      doing=true;noticeUntil=DateTime.MinValue;Status();while(reading)await Task.Delay(50);
    }
    async void Switch(){
      if(doing||stopping)return;
      if(!enabled&&p.Tun){
        if(!Shell.IsAdmin){Error("增强模式需要管理员权限。请退出后右键以管理员身份运行，或在设置中改用系统代理。");return;}
        if(MessageBox.Show(w,"增强模式会启用虚拟网卡、调整系统路由并设置本地代理，也会影响未遵循系统代理的程序。是否继续？","启用增强模式",MessageBoxButton.OKCancel,MessageBoxImage.Warning)!=MessageBoxResult.OK)return;
      }
      bool was=enabled;
      await Lock();
      try{
        if(was&&!enabled)return;
        if(enabled){
          bool reset=await Task.Run(()=>session.Stop());
          enabled=false;Notice(reset?"已停用，Windows 代理已还原。":"已停用，保留其他程序设置的代理。",false);
          PaintLive(new List<Flow>());
        }else{
          var prefs=p.Copy();var l=await Task.Run(()=>monitor.Check(prefs,true));Paint(l);
          await Task.Run(()=>session.Enable(prefs,l));
          enabled=true;applied=edits;Notice("分流已启用。已建立的旧连接可能需要重新连接。",false);
        }
      }catch(Exception ex){enabled=session.Running;Error(ex.Message);}
      finally{doing=false;ShowPlans();Status();}
    }
    async void Test(){
      if(enabled||doing)return;
      await Lock();
      try{
        var prefs=p.Copy();var l=await Task.Run(()=>monitor.Check(prefs,true));Paint(l);
        Notice("正在用临时端口测试进程分流，不更改系统设置…",false);
        var text=await Task.Run(()=>Session.SelfTest(prefs,l));Notice(text,false);
      }catch(Exception ex){Error(ex.Message);}
      finally{doing=false;Status();}
    }
    void Recover(){
      if(enabled||doing)return;
      try{var lease=session.Lease;if(!lease.Pending)return;
        if(MessageBox.Show(w,"仅当系统代理仍指向上次分流时，恢复启用前的设置。继续吗？","还原代理",MessageBoxButton.OKCancel)!=MessageBoxResult.OK)return;
        Notice(lease.Restore(null)?"已还原上次代理。":"代理由其他程序更改，已保留现有设置。",false);
      }catch(Exception e){Error(e.Message);}Status();
    }
    async void Quit(){
      if(stopping)return;stopping=true;
      timer.Stop();while(doing||reading)await Task.Delay(70);
      doing=true;Status();
      try{await Task.Run(()=>session.Stop());}
      catch(Exception e){Error("退出时未能确认还原。"+e.Message);}
      closeNow=true;
      if(tray!=null){tray.Visible=false;tray.Dispose();tray=null;}
      if(show!=null)show.Dispose();
      w.Close();Application.Current.Shutdown();
    }
    static Grid Columns(Grid g,double[] widths){
      g.Children.Clear();g.ColumnDefinitions.Clear();
      foreach(double size in widths)g.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(Math.Abs(size),size>0?GridUnitType.Star:GridUnitType.Pixel)});
      return g;
    }
    static void At(Grid g,int col,FrameworkElement el){Grid.SetColumn(el,col);g.Children.Add(el);}
    TextBlock Cell(string text,Brush color,double font=14){
      return new TextBlock{Text=text,Foreground=color,FontSize=font,VerticalAlignment=VerticalAlignment.Center,
        TextTrimming=TextTrimming.CharacterEllipsis,Margin=new Thickness(12,0,6,0),ToolTip=text};
    }
    void SetHeader(Grid head,string[] labels,double[] widths){
      Columns(head,widths);
      for(int i=0;i<labels.Length;i++)At(head,i,Cell(labels[i],Muted,13));
    }
    readonly double[] appWidths={1.5,1.2,1.04,1.04,.92,-40};
    readonly double[] lineWidths={-38,1.45,1.30,1.37,1.03,-146};
    Dictionary<string,TextBlock> appPlans=new Dictionary<string,TextBlock>();
    Dictionary<string,Border> appRows=new Dictionary<string,Border>();
    Dictionary<string,TextBlock> lineStates=new Dictionary<string,TextBlock>();
    Dictionary<string,TextBlock> lineNames=new Dictionary<string,TextBlock>();
    Dictionary<string,TextBlock> lineAddresses=new Dictionary<string,TextBlock>();
    TextBlock noResult;
    Button Compact(string content,string tooltip,double width,bool glyph){
      var btn=new Button{Content=content,ToolTip=tooltip,Width=width,Padding=new Thickness(0),Height=30,Style=(Style)w.FindResource("Quiet"),Foreground=Muted};
      if(glyph)btn.FontFamily=new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
      System.Windows.Automation.AutomationProperties.SetName(btn,tooltip);
      return btn;
    }
    Border Bordered(Grid row) {
      var edge=new Border{BorderThickness=new Thickness(0,0,0,1),BorderBrush=RuleLine,Child=row,Background=Brushes.Transparent};
      edge.MouseEnter+=delegate{edge.Background=Ink("#20242C");};edge.MouseLeave+=delegate{edge.Background=Brushes.Transparent;};
      return edge;
    }
    void BuildRules(){
      suppress=true;
      SetHeader(E<Grid>("Head"),new[]{"应用 / 进程","首选线路","断线时","预计出口","限速 Mbps"},appWidths);
      var rows=E<StackPanel>("Rows");rows.Children.Clear();appPlans.Clear();appRows.Clear();
      foreach(var app in p.Apps){
        var row=new Grid{Height=44};RuleRow(row,app);
        var edge=Bordered(row);appRows[app.Key]=edge;rows.Children.Add(edge);
      }
      noResult=Cell(p.Apps.Count==0?"添加应用后，可为它选择线路和限速。":"没有匹配的应用。",Muted);
      noResult.Height=64;noResult.Margin=new Thickness(0,12,0,0);noResult.HorizontalAlignment=HorizontalAlignment.Center;rows.Children.Add(noResult);
      RuleRow(E<Grid>("DefaultRow"),p.Other);
      suppress=false;
      Filter();ShowPlans();
    }
    void RuleRow(Grid grid,AppRule app){
      bool other=app.Key=="";
      Columns(grid,appWidths);
      var main=new Grid{Margin=new Thickness(12,0,2,0)};
      main.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(28)});
      main.ColumnDefinitions.Add(new ColumnDefinition());
      var ico=Icons.Get(app.Exe);
      if(!other&&ico!=null)
        At(main,0,new Image{Width=21,Height=21,Source=ico,HorizontalAlignment=HorizontalAlignment.Left});
      else{
        var sym=Cell(other?"\uE8B7":"\uECAA",Muted,17);sym.FontFamily=new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
        sym.Margin=new Thickness();sym.ToolTip=null;At(main,0,sym);
      }
      var title=Cell(other?"其他应用":app.Exe,White);title.Margin=new Thickness(4,0,6,0);
      if(other)title.FontWeight=FontWeights.SemiBold;
      At(main,1,title);At(grid,0,main);
      var choices=new List<string>{"按线路顺序"};
      choices.AddRange(p.Lines.Select(line=>line.Label));
      var ids=new List<string>{""};ids.AddRange(p.Lines.Select(line=>line.Id));
      var preferred=new ComboBox{ItemsSource=choices,SelectedIndex=Math.Max(0,ids.IndexOf(app.Preferred)),Margin=new Thickness(9,0,10,0)};
      var backup=new ComboBox{ItemsSource=new[]{"暂停连接","按线路顺序"},SelectedIndex=app.Fallback?1:0,Margin=new Thickness(9,0,10,0)};
      backup.IsEnabled=preferred.SelectedIndex!=0;
      System.Windows.Automation.AutomationProperties.SetName(preferred,title.Text+" 首选线路");
      System.Windows.Automation.AutomationProperties.SetName(backup,title.Text+" 断线时");
      backup.ToolTip="首选线路不可用时，按「线路」页从上到下选择可用线路。";
      At(grid,1,preferred);At(grid,2,backup);
      SelectionChangedEventHandler changed=delegate{
        if(suppress||doing||preferred.SelectedIndex<0||backup.SelectedIndex<0)return;
        var rule=p.Find(app.Exe);string before=rule.Preferred;bool fallback=rule.Fallback;
        rule.Preferred=ids[preferred.SelectedIndex];rule.Fallback=backup.SelectedIndex==1;
        backup.IsEnabled=preferred.SelectedIndex!=0;
        if(!SaveInPlace("规则已保存。")){rule.Preferred=before;rule.Fallback=fallback;BuildRules();}
      };
      preferred.SelectionChanged+=changed;backup.SelectionChanged+=changed;
      var result=Cell("检测中",Muted,13);appPlans[app.Key]=result;At(grid,3,result);
      var limited=new Button{Content=app.Limit.Text,Height=30,Padding=new Thickness(5,0,5,0),Margin=new Thickness(7,0,8,0),FontSize=13,
         ToolTip="编辑 "+title.Text+" 的下载、上传上限"};
      System.Windows.Automation.AutomationProperties.SetName(limited,title.Text+" 限速");
      limited.Click+=delegate{
        var saved=Editor.Limit(w,title.Text+" · 限速",p.Find(app.Exe).Limit);
        if(saved==null)return;
        var rule=p.Find(app.Exe);var before=rule.Limit;rule.Limit=saved;
        if(SaveInPlace("限速已保存。"))limited.Content=saved.Text;else rule.Limit=before;
      };
      At(grid,4,limited);
      if(other)return;
      var remove=Compact("\uE74D","移除 "+app.Exe,29,true);
      remove.Click+=delegate{
        var next=p.Copy();next.Apps.RemoveAll(a=>a.Key==app.Key);
        Save(next,"应用规则已移除。");
      };
      At(grid,5,remove);
    }
    void ShowPlans(){
      foreach(var item in appPlans){
        var status=item.Value;
        if(links==null){status.Text="检测中";status.Foreground=Muted;continue;}
        var rule=p.Find(item.Key);var line=p.Select(rule,links);
        bool alt=line!=null && rule.Preferred!="" && line.Id!=rule.Preferred;
        status.Text=line==null?"暂停连接":(alt?"备用 · ":"")+line.Label;
        status.Foreground=line==null?Amber:line.Hotspot?Mint:Sky;
        status.ToolTip=(line==null?"暂无符合规则的出口":status.Text)+(enabled?" · 活动流量见实时连接":" · 分流未启用");
      }
      if(links!=null){
        var selected=p.Select(p.Other,links);
        var route=T("RouteNow");route.Text=selected==null?"暂停连接":selected.Label;
        route.Foreground=selected==null?Amber:selected.Hotspot?Mint:Sky;route.ToolTip=route.Text;
      }
    }
    bool SaveInPlace(string note){
      try{
        p.Save();edits++;ShowPlans();Notice(note+(enabled?" 新连接将按规则分流。":""),false);
        if(enabled)Refresh(false);
        return true;
      }catch(Exception ex){Error(ex.Message);return false;}
    }
    void Save(Prefs next,string note){
      try{
        next.Save();p=next;edits++;BuildRules();BuildLines();
        Notice(note+(enabled?" 正在应用到线路。":""),false);
        Refresh(false);
      }catch(Exception ex){Error(ex.Message);}
    }
    void Filter(){
      string key=X("Find").Text.Trim();
      T("Placeholder").Visibility=X("Find").Text==""?Visibility.Visible:Visibility.Collapsed;
      int count=0;
      foreach(var row in appRows){
        bool match=row.Key.IndexOf(key,StringComparison.OrdinalIgnoreCase)>=0;
        row.Value.Visibility=match?Visibility.Visible:Visibility.Collapsed;
        if(match)count++;
      }
      T("Count").Text=key==""?count+" 条":count+" / "+p.Apps.Count+" 条";
      if(noResult!=null)noResult.Visibility=count>0?Visibility.Collapsed:Visibility.Visible;
    }
    void AddApp(){
      string app=Picker.Choose(w,p);
      if(String.IsNullOrEmpty(app))return;
      var next=p.Copy();next.Apps.Insert(0,new AppRule{Exe=app});
      X("Find").Clear();Save(next,"应用规则已添加。");E<ScrollViewer>("RuleScroll").ScrollToTop();
    }
    void BuildLines(){
      SetHeader(E<Grid>("LineHead"),new[]{"序","线路","网卡 / 网络","状态","下载 / 上传 Mbps"},lineWidths);
      var rows=E<StackPanel>("LineRows");rows.Children.Clear();
      lineStates.Clear();lineNames.Clear();lineAddresses.Clear();
      T("NoLines").Visibility=p.Lines.Count==0?Visibility.Visible:Visibility.Collapsed;
      for(int i=0;i<p.Lines.Count;i++){
        var line=p.Lines[i];int index=i;
        var row=Columns(new Grid{Height=56},lineWidths);
        At(row,0,Cell((i+1).ToString(),Muted,13));
        var name=new StackPanel{VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(12,0,5,0)};
        name.Children.Add(new TextBlock{Text=line.Label,FontWeight=FontWeights.SemiBold,ToolTip=line.Label});
        name.Children.Add(new TextBlock{Text=line.Hotspot?"热点 HTTP 代理":"直连",FontSize=12,Foreground=Muted,Margin=new Thickness(0,3,0,0)});
        At(row,1,name);
        var adapter=Cell(line.Alias,Muted,13);lineNames[line.Id]=adapter;At(row,2,adapter);
        var statusPanel=new StackPanel{VerticalAlignment=VerticalAlignment.Center};
        var state=Cell("检测中",Muted,13);lineStates[line.Id]=state;statusPanel.Children.Add(state);
        if(line.Hotspot){
          var address=Cell("",Muted,12);
          address.Margin=new Thickness(12,3,6,0);
          address.Visibility=Visibility.Collapsed;
          statusPanel.Children.Add(address);
          lineAddresses[line.Id]=address;
        }
        At(row,3,statusPanel);
        var rate=Cell(line.Limit.Text,White,13);
        rate.ToolTip="下载 / 上传（Mbps）。点击编辑修改。";At(row,4,rate);
        var actions=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Center};
        var up=Compact("\uE74A","提高 "+line.Label+" 的优先级",29,true);
        var down=Compact("\uE74B","降低 "+line.Label+" 的优先级",29,true);
        var edit=Compact("编辑","编辑 "+line.Label,41,false);
        var remove=Compact("\uE74D","移除线路 "+line.Label,30,true);
        up.IsEnabled=index>0;down.IsEnabled=index<p.Lines.Count-1;
        up.Click+=delegate{Move(line,index-1);};down.Click+=delegate{Move(line,index+1);};
        edit.Click+=delegate{EditLine(line);};
        remove.Click+=delegate{
          var affected=p.Apps.Count(x=>x.Preferred==line.Id)+(p.Other.Preferred==line.Id?1:0);
          if(affected>0 && MessageBox.Show(w,"有 "+affected+" 条应用规则首选这条线路。移除后，这些规则将按线路顺序选择。确定移除？",
            "移除线路",MessageBoxButton.OKCancel,MessageBoxImage.Warning)!=MessageBoxResult.OK)return;
          var next=p.Copy();next.Lines.RemoveAll(l=>l.Id==line.Id);Save(next,"已移除线路。");
        };
        foreach(var button in new[]{up,down,edit,remove})actions.Children.Add(button);
        At(row,5,actions);rows.Children.Add(Bordered(row));
      }
      FillLineStates();
    }
    void FillLineStates(){
      if(links==null)return;
      foreach(var l in p.Lines){
        Link state=links.For(l);
        var status=lineStates[l.Id];status.Text=state.Message;status.Foreground=state.Ready?Mint:Muted;
        status.ToolTip=state.Message+(state.Nic.IP==""?"":" · 本机 "+state.Nic.IP)+
          (state.Nic.Gateway==""?"":" · 网关 "+state.Nic.Gateway)+(state.Detail==""?"":" · "+state.Detail);
        if(l.Hotspot){
          var address=lineAddresses[l.Id];
          var proxy=state.DisplayProxy;
          address.Visibility=proxy==null?Visibility.Collapsed:Visibility.Visible;
          address.Text=proxy==null?"":proxy.Address+":"+l.Port;
          address.ToolTip=proxy==null?null:address.Text+" · "+proxy.Source+" · "+state.Message;
        }
        var adapter=lineNames[l.Id];
        string alias=state.Nic.Alias==""?l.Alias:state.Nic.Alias;
        string profile=state.Nic.Profile==""?l.Profile:state.Nic.Profile;
        adapter.Text=alias+(profile==""?"":" · "+profile);adapter.ToolTip=adapter.Text;
      }
    }
    void Move(Line line,int newIndex){
      var next=p.Copy();
      var moving=next.Lines.First(x=>x.Id==line.Id);
      next.Lines.Remove(moving);next.Lines.Insert(newIndex,moving);
      Save(next,"备用顺序已保存。");
    }
    void EditLine(Line existing){
      if(existing==null&&p.Lines.Count>=32){Error("最多可配置 32 条线路。");return;}
      var edit=Editor.LineSettings(w,p,existing);
      if(edit==null)return;
      var next=p.Copy();
      if(existing==null)next.Lines.Add(edit);
      else next.Lines[next.Lines.FindIndex(x=>x.Id==existing.Id)]=edit;
      Save(next,"线路已保存。");
    }
    void Import(){
      if(enabled||doing)return;
      var file=new OpenFileDialog{Title="选择旧版的 data\\settings.json",Filter="JSON 设置 (*.json)|*.json",CheckFileExists=true};
      if(file.ShowDialog(w)!=true)return;
      try{
        var old=Prefs.ImportLegacy(IO.File.ReadAllText(file.FileName));
        if(IO.File.Exists(Store.FileIn("settings.json"))){
          if(MessageBox.Show(w,"导入会替换当前规则。现有文件将备份在 data 文件夹。是否继续？","导入旧版设置",
            MessageBoxButton.OKCancel,MessageBoxImage.Question)!=MessageBoxResult.OK)return;
          Store.Save(Store.FileIn("pre-import-"+DateTime.Now.ToString("yyyyMMddHHmmss")+".json"),
             IO.File.ReadAllText(Store.FileIn("settings.json")));
        }
        Save(old,"已导入旧版规则。");LoadSettings();
      }catch(Exception ex){Error(ex.Message);}
    }
    static string Size(long n) {
      if(n<1024)return n+" B";if(n<1048576)return (n/1024.0).ToString("0.#")+" KB";
      if(n<1073741824)return (n/1048576.0).ToString("0.#")+" MB";return (n/1073741824.0).ToString("0.##")+" GB";
    }
    readonly double[] liveWidths={1.35,2.05,.58,1.05,.65};
    void PaintLive(List<Flow> flows){
      var panel=E<StackPanel>("LiveRows");panel.Children.Clear();
      T("Empty").Visibility=flows.Count==0?Visibility.Visible:Visibility.Collapsed;
      T("Empty").Text=!enabled?"启用分流后，访问一个网站即可在这里查看应用和实际出口。":"等待新连接。已建立的旧连接可能需要重新打开应用。";
      T("LiveCount").Text=enabled?flows.Count+" 条"+(flows.Count>300?"，显示下载量最高的 300 条":""):"";
      foreach(var f in flows.OrderByDescending(x=>x.Download).Take(300)){
        var row=Columns(new Grid{Height=38},liveWidths);
        At(row,0,Cell(String.IsNullOrEmpty(f.Exe)?"未识别进程":f.Exe,White,13));
        At(row,1,Cell(f.Destination,Muted,13));At(row,2,Cell(f.Network,Muted,13));
        var path=Cell(f.PathName,f.Chain.StartsWith("rate_")?Mint:Sky,13);
        path.ToolTip=f.PathName+(f.Chain.StartsWith("rate_")?" · 受限速规则管理":"")+" · "+f.Rule;At(row,3,path);At(row,4,Cell(Size(f.Download),White,13));
        panel.Children.Add(new Border{Child=row,BorderBrush=RuleLine,BorderThickness=new Thickness(0,0,0,1)});
      }
    }
    void ReloadLogs(bool force){
      var box=X("LogText");
      int version=RouterLog.Version;
      if(!force && (version==displayedLogVersion || box.SelectionLength>0))return;
      bool follow=force || box.VerticalOffset>=box.ExtentHeight-box.ViewportHeight-12;
      double offset=box.VerticalOffset;
      string text=RouterLog.Recent(300);
      box.Text=text;
      if(follow)box.ScrollToEnd();else box.ScrollToVerticalOffset(offset);
      var empty=T("NoLogs");
      empty.Visibility=text.Length==0?Visibility.Visible:Visibility.Collapsed;
      empty.Text=RouterLog.Problem!=""?RouterLog.Problem:"暂无记录。连接热点或点击「检测线路」后，可在这里查看结果。";
      B("CopyLogs").IsEnabled=text.Length>0;
      displayedLogVersion=version;
    }
    void CopyLogs(){
      try{
        var text=X("LogText").Text;
        if(text.Length==0)return;
        Clipboard.SetText(text);
        Notice("已复制最近的诊断日志。",false);
      }catch(Exception e){Error("无法复制日志。"+e.Message);}
    }
    void OpenLogs(){
      try{
        IO.Directory.CreateDirectory(RouterLog.DirectoryPath);
        using(Process.Start(new ProcessStartInfo(RouterLog.DirectoryPath){UseShellExecute=true})){}
      }catch(Exception e){Error("无法打开日志文件夹。"+e.Message);}
    }
    public void Captures(){
      var snapshot=monitor.Check(p,true);Paint(snapshot);noticeUntil=DateTime.MinValue;Status();
      var canvas=E<Grid>("Canvas");
      Action<string,int,int> snap=delegate(string file,int width,int height){
        canvas.Background=w.Background;canvas.Width=width;canvas.Height=height;
        canvas.Measure(new System.Windows.Size(width,height));canvas.Arrange(new Rect(0,0,width,height));canvas.UpdateLayout();
        AlignColumns("RuleScroll","Head","DefaultRow");AlignColumns("LineScroll","LineHead");AlignColumns("LiveScroll","LiveHead");
        canvas.Measure(new System.Windows.Size(width,height));canvas.Arrange(new Rect(0,0,width,height));canvas.UpdateLayout();
        var image=new RenderTargetBitmap(width,height,96,96,PixelFormats.Pbgra32);image.Render(canvas);
        var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(image));
        using(var f=IO.File.Create(IO.Path.Combine(Store.Root,file+".png")))png.Save(f);
      };
      snap("rules",1084,731);
      E<RadioButton>("LinesTab").IsChecked=true;snap("lines",1084,731);snap("compact",849,520);
      E<RadioButton>("LogsTab").IsChecked=true;snap("logs",1084,731);
      E<RadioButton>("SettingsTab").IsChecked=true;snap("settings",1084,731);
    }
  }
}
