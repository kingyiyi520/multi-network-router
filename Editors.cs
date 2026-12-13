using System;
using System.Globalization;
using System.Linq;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SplitWifi {
  internal sealed class Editor {
    readonly Window dialog;
    readonly StackPanel body=new StackPanel{Margin=new Thickness(22,18,22,18)};
    readonly TextBlock error;
    Window owner;
    Editor(Window owner,string title){
      this.owner=owner;
      dialog=new Window{Title=title,Width=510,SizeToContent=SizeToContent.Height,
        ResizeMode=ResizeMode.NoResize,Owner=owner,WindowStartupLocation=WindowStartupLocation.CenterOwner,
        ShowInTaskbar=false,Background=owner.Background,Foreground=owner.Foreground,
        FontFamily=owner.FontFamily,FontSize=14,Resources=owner.Resources};
      Desk.Dark(dialog);
      dialog.Content=body;
      body.Children.Add(new TextBlock{Text=title,Style=(Style)owner.Resources["H2"]});
      error=new TextBlock{Foreground=Brushes.SandyBrown,TextWrapping=TextWrapping.Wrap,
        TextTrimming=TextTrimming.None,Margin=new Thickness(0,12,0,0),Visibility=Visibility.Collapsed};
    }
    void Label(string text,Panel target=null){
      (target??body).Children.Add(new TextBlock{Text=text,Margin=new Thickness(0,13,0,5),Foreground=owner.Foreground});
    }
    TextBox Field(string label,string value,int max,Panel target=null){
      target=target??body;Label(label,target);
      var box=new TextBox{Text=value,MaxLength=max};
      System.Windows.Automation.AutomationProperties.SetName(box,label);
      target.Children.Add(box);return box;
    }
    void Hint(string text) {
      body.Children.Add(new TextBlock{Text=text,Margin=new Thickness(0,8,0,0),TextWrapping=TextWrapping.Wrap,
        TextTrimming=TextTrimming.None,Style=(Style)owner.Resources["Note"]});
    }
    bool Show(Action save,Control focus) {
      body.Children.Add(error);
      var bar=new StackPanel{Margin=new Thickness(0,18,0,0),Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};
      var cancel=new Button{Content="取消",IsCancel=true,MinWidth=82,Margin=new Thickness(0,0,10,0)};
      var confirm=new Button{Content="保存",IsDefault=true,MinWidth=90,Style=(Style)owner.Resources["Action"]};
      bar.Children.Add(cancel);bar.Children.Add(confirm);body.Children.Add(bar);
      confirm.Click+=delegate{try{save();dialog.DialogResult=true;}catch(Exception e){error.Text=e.Message;error.Visibility=Visibility.Visible;}};
      if(focus!=null)dialog.Loaded+=delegate{focus.Focus();};
      return dialog.ShowDialog()==true;
    }
    readonly string Mbps=" Mbps";
    Func<Limits> LimitFields(Limits limits){
      var columns=new Grid();
      columns.ColumnDefinitions.Add(new ColumnDefinition());
      columns.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(14)});
      columns.ColumnDefinitions.Add(new ColumnDefinition());
      var first=new StackPanel();var second=new StackPanel();
      columns.Children.Add(first);Grid.SetColumn(second,2);columns.Children.Add(second);body.Children.Add(columns);
      var download=Field("下载上限"+Mbps,limits.Download.ToString("0.##",CultureInfo.CurrentCulture),12,first);
      var upload=Field("上传上限"+Mbps,limits.Upload.ToString("0.##",CultureInfo.CurrentCulture),12,second);
      return delegate{
        var result=new Limits{Download=Number(download.Text),Upload=Number(upload.Text)};
        result.Validate();return result;
      };
    }
    static decimal Number(string text){
      decimal value;
      if(decimal.TryParse(text,NumberStyles.AllowDecimalPoint|NumberStyles.AllowLeadingWhite|NumberStyles.AllowTrailingWhite,CultureInfo.CurrentCulture,out value)||
        decimal.TryParse(text,NumberStyles.AllowDecimalPoint|NumberStyles.AllowLeadingWhite|NumberStyles.AllowTrailingWhite,CultureInfo.InvariantCulture,out value))return value;
      throw new ArgumentException("网速上限请输入数字，0 表示不限速。");
    }
    public static Limits Limit(Window owner,string title,Limits initial) {
      var edit=new Editor(owner,title);var read=edit.LimitFields(initial);
      edit.Hint("0 表示不限速。数值适用于这个应用的全部受管 TCP 连接。");
      Limits result=null;return edit.Show(()=>result=read(),null)?result:null;
    }
    class AdapterChoice {
      public string Name,Id;
      public override string ToString(){return Name;}
    }
    public static Line LineSettings(Window owner,Prefs prefs,Line existing) {
      var edit=new Editor(owner,existing==null?"添加线路":"编辑线路");
      var choices=Net.Adapters().OrderBy(n=>n.Name).Select(n=>new AdapterChoice{Name=n.Name,Id=n.Id}).ToList();
      var line=existing==null?new Line():existing.Copy();
      var selected=choices.FirstOrDefault(a=>line.AdapterId!=""?String.Equals(a.Id,line.AdapterId,StringComparison.OrdinalIgnoreCase):line.Alias==a.Name);
      if(selected==null&&existing!=null){selected=new AdapterChoice{Name=line.Alias,Id=line.AdapterId};choices.Add(selected);}
      if(selected==null)selected=choices.FirstOrDefault(a=>prefs.Lines.All(l=>l.AdapterId!=a.Id))??choices.FirstOrDefault();
      var label=edit.Field("线路名称",line.Label==""&&selected!=null?selected.Name:line.Label,48);
      edit.Label("网络适配器");
      var picker=new ComboBox{ItemsSource=choices,SelectedItem=selected};
      System.Windows.Automation.AutomationProperties.SetName(picker,"网络适配器");
      edit.body.Children.Add(picker);
      picker.SelectionChanged+=delegate{
        var newChoice=picker.SelectedItem as AdapterChoice;
        if(newChoice!=null&&(label.Text==""||selected!=null&&label.Text==selected.Name))label.Text=newChoice.Name;
        selected=newChoice;
      };
      edit.Label("连接方式");
      var type=new ComboBox{ItemsSource=new[]{"直连","手机热点 HTTP 代理"},SelectedIndex=line.Hotspot?1:0};
      System.Windows.Automation.AutomationProperties.SetName(type,"连接方式");
      edit.body.Children.Add(type);
      var network=edit.Field("Windows 显示的网络名称",line.Profile,64);
      var port=edit.Field("热点代理端口",line.Port.ToString(),5);
      port.IsEnabled=line.Hotspot;
      type.SelectionChanged+=delegate{port.IsEnabled=type.SelectedIndex==1;};
      edit.Hint("热点代理必须填写网络名称，连接后自动读取网关。直连线路可留空。");
      var limit=edit.LimitFields(line.Limit);
      edit.Hint("填 0 表示不限速。线路上所有受管 TCP 连接共用同一上限。");
      return edit.Show(delegate{
        var adapter=picker.SelectedItem as AdapterChoice;
        if(adapter==null)throw new Exception("请连接网卡或在 Windows 中创建宽带拨号连接。");
        line.Label=label.Text;line.Alias=adapter.Name;line.AdapterId=adapter.Id;line.Profile=network.Text;
        line.Hotspot=type.SelectedIndex==1;
        int value;
        if(line.Hotspot&&!int.TryParse(port.Text,out value))throw new Exception("请输入手机代理的数字端口。");
        if(int.TryParse(port.Text,out value))line.Port=value;
        line.Limit=limit();
        var test=prefs.Copy();
        if(existing!=null)test.Lines.RemoveAll(x=>x.Id==existing.Id);
        test.Lines.Add(line.Copy());test.Validate();
      },label)?line:null;
    }
  }
}
