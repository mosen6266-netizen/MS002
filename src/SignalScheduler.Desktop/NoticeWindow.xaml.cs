using System.Windows;
using System.Windows.Media;

namespace SignalScheduler.Desktop;

public partial class NoticeWindow : Window
{
    readonly bool _question;
    MessageBoxResult _answer;

    internal NoticeWindow(string message,string heading,MessageBoxButton buttons,MessageBoxImage image)
    {
        InitializeComponent();
        _question=buttons==MessageBoxButton.YesNo;
        _answer=_question?MessageBoxResult.No:MessageBoxResult.OK;
        Heading.Text=heading;
        Message.Text=message;
        Width=Math.Min(message.Length>340?650:514,SystemParameters.WorkArea.Width-24);
        Message.MaxHeight=Math.Max(76,Math.Min(420,SystemParameters.WorkArea.Height-240));
        Reject.Visibility=_question?Visibility.Visible:Visibility.Collapsed;
        Accept.Content=_question?"确认":"知道了";
        Accept.IsDefault=!_question;
        Accept.IsCancel=!_question;
        if(image is MessageBoxImage.Warning or MessageBoxImage.Error)
        {
            var danger=image==MessageBoxImage.Error;
            GlyphBack.Background=(Brush)FindResource(danger?"DangerFill":"WarningFill");
            Glyph.Stroke=(Brush)FindResource(danger?"Danger":"Warning");
            Glyph.Data=Geometry.Parse("M12,2 L23,21 L1,21 Z M12,8 L12,14 M12,17 L12,18");
        }
        Loaded+=(_,_)=>{if(_question)Reject.Focus();else Accept.Focus();};
    }

    void Reject_Click(object sender,RoutedEventArgs e)=>Close();
    void Accept_Click(object sender,RoutedEventArgs e)
    {
        _answer=_question?MessageBoxResult.Yes:MessageBoxResult.OK;
        Close();
    }

    public static MessageBoxResult ShowMessage(string message,string title,MessageBoxButton buttons,MessageBoxImage image)=>
        ShowMessage(null,message,title,buttons,image);

    public static MessageBoxResult ShowMessage(Window? owner,string message,string title,MessageBoxButton buttons,MessageBoxImage image)
    {
        var dialog=new NoticeWindow(message,title,buttons,image);
        var active=Application.Current?.Windows.OfType<Window>().FirstOrDefault(w=>w.IsActive&&w.IsVisible);
        if(active is not null && (active==owner || active.Owner==owner))owner=active;
        if(owner?.IsVisible==true)
        {
            dialog.Owner=owner;
            dialog.Topmost=owner.Topmost;
        }
        else dialog.WindowStartupLocation=WindowStartupLocation.CenterScreen;
        dialog.ShowDialog();
        return dialog._answer;
    }
}
