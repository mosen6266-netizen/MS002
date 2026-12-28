using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using QRCoder;
using SignalScheduler.Shared;

namespace SignalScheduler.Desktop;

public partial class LinkAccountWindow : Window
{
    readonly DispatcherTimer _timer=new(){Interval=TimeSpan.FromSeconds(1)};
    bool _starting;
    bool _closed;
    bool _polling;
    int _generation;
    bool _saving;
    bool _linkComplete;
    string _linkedAccount="";
    readonly HashSet<string> _beforeAccounts=new(StringComparer.Ordinal);
    readonly string? _expectedAccount;

    public LinkAccountWindow(string? expectedAccount=null,string? existingRemark=null)
    {
        InitializeComponent();
        _expectedAccount=expectedAccount;
        if(!string.IsNullOrWhiteSpace(expectedAccount))
        {
            ExpectedAccountText.Text=$"正在重新连接：{expectedAccount}。请勿扫描其他手机账号。";
            ExpectedAccountText.Visibility=Visibility.Visible;
            RemarkBox.Text=existingRemark??"";
        }
        Loaded+=async(_,_)=>{
            try
            {
                var raw=await MainWindow.SendAsync(
                    ControlCommands.AccountGroupCatalog,3500);
                foreach(var item in UnwrapCatalog(raw).Accounts)
                    _beforeAccounts.Add(item.Account);
            }
            catch { /* Catalog may not be ready until after link. */ }
            if(_closed)return;
            await StartLinkAsync();
            if(_closed)return;
            _timer.Tick+=async(_,_)=>await PollAsync();
            _timer.Start();
        };
        Closed+=async(_,_)=>{
            _closed=true;
            ++_generation;
            _timer.Stop();
            try { await MainWindow.SendAsync(ControlCommands.CancelLink,700); } catch { }
        };
    }

    async void Regenerate_Click(object sender,RoutedEventArgs e)=>await StartLinkAsync();
    async void Finish_Click(object sender,RoutedEventArgs e)=>await SaveRemarkAndFinishAsync();
    void Close_Click(object sender,RoutedEventArgs e)=>Close();

    async Task StartLinkAsync()
    {
        if(_starting || _saving || _closed)return;
        ++_generation;
        _starting=true;
        _linkComplete=false;
        _linkedAccount="";
        FinishButton.IsEnabled=false;
        try
        {
            StatusText.Text="正在创建二维码…";
            DetailText.Text="";
            QrImage.Source=null;
            try { await MainWindow.SendAsync(ControlCommands.CancelLink,700); } catch { }

            if(_closed)return;
            var raw=await MainWindow.SendAsync(ControlCommands.StartLink,5000);
            if(_closed)return;
            var snap=Parse(raw);
            if(snap is null) throw new IOException("后台没有返回链接状态");
            Render(snap);
        }
        catch(Exception ex)
        {
            StatusText.Text="无法创建二维码";
            DetailText.Text=ex.Message;
        }
        finally{_starting=false;if(!_closed)_timer.Start();}
    }

    async Task PollAsync()
    {
        if(_closed||_starting||_polling)return;
        var generation=_generation;
        _polling=true;
        try
        {
            var raw=await MainWindow.SendAsync(ControlCommands.LinkStatus,1600);
            if(_closed||generation!=_generation)return;
            var snap=Parse(raw);
            if(snap is null) return;
            Render(snap);

            if(snap.State=="complete")
            {
                _timer.Stop();
                _linkedAccount=snap.Account;
                if(!string.IsNullOrWhiteSpace(_expectedAccount) &&
                   !string.Equals(_expectedAccount,_linkedAccount,StringComparison.Ordinal))
                {
                    _linkComplete=false;
                    FinishButton.IsEnabled=false;
                    StatusText.Text="扫码账号与选中账号不一致";
                    DetailText.Text=$"预期账号：{_expectedAccount}；实际扫码账号：{_linkedAccount}。"+
                        "不会把当前备注写到其他账号。请关闭窗口，确认手机后再操作。"+
                        "误扫的账号可能已经作为新设备连接，需在账号管理中自行核查。";
                    return;
                }
                _linkComplete=true;
                FinishButton.IsEnabled=true;
                StatusText.Text="✓ 已扫码连接成功";
                DetailText.Text="请确认上方备注，点击「保存备注并完成」。";
            }
        }
        catch { }
        finally{_polling=false;}
    }

    static AccountGroupOverview UnwrapCatalog(string? raw)
    {
        if(string.IsNullOrWhiteSpace(raw))
            throw new IOException("账户列表暂未就绪。");
        using var doc=JsonDocument.Parse(raw);
        var root=doc.RootElement;
        if(!root.GetProperty("Ok").GetBoolean())
            throw new IOException("后台尚未同步新账号。");
        return root.GetProperty("Data").Deserialize<AccountGroupOverview>()
            ??throw new IOException("账号列表数据不完整。");
    }

    async Task SaveRemarkAndFinishAsync()
    {
        if(!_linkComplete || _saving ||
           (!string.IsNullOrWhiteSpace(_expectedAccount) &&
            !string.Equals(_expectedAccount,_linkedAccount,StringComparison.Ordinal)))return;
        _saving=true;
        FinishButton.IsEnabled=false;
        try
        {
            var note=RemarkBox.Text.Trim();
            if(note.Length>0)
            {
                ManagedAccount? account=null;
                // Guardian will publish the new account, then catalog sync
                // persists it. Give sync a bounded window to finish.
                for(var i=0;i<25;i++)
                {
                    var raw=await MainWindow.SendAsync(
                        ControlCommands.AccountGroupCatalog,4500);
                    var overview=UnwrapCatalog(raw);
                    account=overview.Accounts.FirstOrDefault(x=>
                        x.Account==_linkedAccount && !string.IsNullOrWhiteSpace(_linkedAccount));
                    account??=overview.Accounts.FirstOrDefault(x=>
                        !_beforeAccounts.Contains(x.Account) && x.Online);
                    if(account is not null)break;
                    StatusText.Text="连接成功，正在同步新账号并保存备注…";
                    await Task.Delay(800);
                }
                if(account is null)
                    throw new IOException(
                        "Signal 已连接，但新账号尚未进入列表。请稍后点击保存，或在账号管理中设置备注。");
                var response=await MainWindow.SendAsync(
                    ControlCommands.UpdateAccount,11000,
                    new UpdateManagedAccount(account.Account,note,
                        account.Enabled,account.Revision));
                using var doc=JsonDocument.Parse(response
                    ??throw new IOException("后台尚未响应"));
                if(!doc.RootElement.GetProperty("Ok").GetBoolean())
                    throw new IOException(
                        doc.RootElement.TryGetProperty("Error",out var err)
                        ?err.GetString():"备注未能保存。");
            }
            DialogResult=true;
            Close();
        }
        catch(Exception ex)
        {
            StatusText.Text="账号连接成功，但备注还没有保存";
            DetailText.Text=ex.Message;
            FinishButton.IsEnabled=true;
        }
        finally{_saving=false;}
    }

    void Render(SignalLinkSnapshot snap)
    {
        StatusText.Text=snap.State switch
        {
            "starting"=>"正在创建二维码…",
            "waiting"=>"请使用手机 Signal 扫描二维码",
            "complete"=>"连接成功",
            "failed"=>"连接失败",
            "expired"=>"二维码已过期",
            "cancelled"=>"已取消",
            _=>snap.State
        };
        DetailText.Text=snap.Detail;

        if(!string.IsNullOrWhiteSpace(snap.DeviceLinkUri) && QrImage.Source is null)
            QrImage.Source=CreateQr(snap.DeviceLinkUri);
    }

    static SignalLinkSnapshot? Parse(string? raw)
    {
        if(string.IsNullOrWhiteSpace(raw)) return null;
        using var doc=JsonDocument.Parse(raw);
        var root=doc.RootElement;
        if(!root.TryGetProperty("Ok",out var ok) || !ok.GetBoolean())
            throw new IOException(root.TryGetProperty("Error",out var e)?e.GetString():"后台链接失败");
        return root.GetProperty("Data").Deserialize<SignalLinkSnapshot>();
    }

    static BitmapImage CreateQr(string text)
    {
        using var generator=new QRCodeGenerator();
        using var data=generator.CreateQrCode(text,QRCodeGenerator.ECCLevel.Q);
        var png=new PngByteQRCode(data).GetGraphic(8);
        var image=new BitmapImage();
        using var ms=new MemoryStream(png);
        image.BeginInit();
        image.CacheOption=BitmapCacheOption.OnLoad;
        image.StreamSource=ms;
        image.EndInit();
        image.Freeze();
        return image;
    }
}
