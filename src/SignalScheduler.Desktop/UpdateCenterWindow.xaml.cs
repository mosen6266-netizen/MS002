using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net;
using SignalScheduler.Shared;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;

namespace SignalScheduler.Desktop;

/// <summary>Verified in-app updates and a fixed public storefront link.</summary>
public partial class UpdateCenterWindow : UserControl
{
    const string Repo="mosen6266-netizen/MS002";
    const string CurrentProductVersion="9.3.0";

    internal const string WebsiteUrl="https://license-store.mosen6266-ms007.workers.dev/";
    static readonly string Api="https://api.github.com/repos/"+Repo;
    readonly HttpClient _http=new(){Timeout=Timeout.InfiniteTimeSpan};
    bool _checking;
    bool _downloading;
    int _currentBuild;
    int _latestBuild;
    string? _expectedSha256;
    DateTimeOffset _nextApiRetryAt;
    string? _downloadUrl;
    string? _releaseName;
    string? _downloaded;

    public UpdateCenterWindow()
    {
        InitializeComponent();
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("MS002-UpdateCenter/9.0");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        LoadInstalledBuild();
        var cached=TryLoadCache();
        if(cached is not null)
        {
            ApplyManifest(cached);
            UpdateStatusText.Text="已显示上次核实的构建缓存，尚未联网检查是否有更新。";
        }
        UpdateButtons();
        Unloaded+=(_,_)=>{ /* Keep downloads explicit, no background polling. */ };
    }

    void LoadInstalledBuild()
    {
        _currentBuild=0;
        try
        {
            var file=Path.Combine(AppContext.BaseDirectory,"build-info.json");
            if(File.Exists(file))
            {
                using var doc=JsonDocument.Parse(File.ReadAllText(file));
                if(doc.RootElement.TryGetProperty("build",out var value) &&
                   value.TryGetInt32(out var n) && n>0)
                    _currentBuild=n;
            }
        }
        catch(JsonException) { }
        catch(IOException) { }
        catch(UnauthorizedAccessException) { }
        CurrentVersionText.Text="V"+CurrentProductVersion+
            (_currentBuild>0?$"  ·  Build #{_currentBuild}":"");
        InstalledBuildText.Text=_currentBuild>0
            ?"安装版本已从本机安装文件确认。"
            :"旧版没有内置构建编号，首次升级后可精确比较新旧构建。";
    }

    static string? Property(JsonElement item,string name)
    {
        if(item.ValueKind!=JsonValueKind.Object ||
           !item.TryGetProperty(name,out var value) ||
           value.ValueKind!=JsonValueKind.String)return null;
        return value.GetString();
    }

    async Task<JsonDocument> ReadJsonAsync(string url,CancellationToken ct)
    {
        using var response=await _http.GetAsync(url,ct);
        response.EnsureSuccessStatusCode();
        await using var stream=await response.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream,cancellationToken:ct);
    }

    void UpdateButtons()
    {
        CheckButton.IsEnabled=!_checking && !_downloading;
        DownloadButton.IsEnabled=!_checking && !_downloading &&
            _latestBuild>0 && (_currentBuild==0 || _latestBuild>_currentBuild);
        OpenFolderButton.IsEnabled=!string.IsNullOrEmpty(_downloaded) &&
            File.Exists(_downloaded);
    }

    static string CachePath=>Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SignalSchedulerData","update-manifest-cache.json");

    static VerifiedUpdateManifest? TryLoadCache()
    {
        try
        {
            var file=CachePath;
            if(!File.Exists(file) ||
               DateTime.UtcNow-File.GetLastWriteTimeUtc(file)>TimeSpan.FromDays(7))
                return null;
            return UpdateManifestCodec.Parse(File.ReadAllText(file));
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    static void SaveCache(VerifiedUpdateManifest manifest)
    {
        try
        {
            var file=CachePath;
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var temporary=file+".new";
            File.WriteAllText(temporary,UpdateManifestCodec.Serialize(manifest));
            File.Move(temporary,file,true);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
        {
            // Unable to cache does not invalidate verified online metadata.
        }
    }

    void ApplyManifest(VerifiedUpdateManifest manifest)
    {
        _latestBuild=manifest.Build;
        _expectedSha256=manifest.InstallerSha256;
        _downloadUrl=null;
        _releaseName=null;
        LatestVersionText.Text=$"V{manifest.Version} · Build #{manifest.Build}";
    }

    Task<VerifiedUpdateManifest> ReadStaticManifestAsync(CancellationToken ct)=>
        UpdateFeedClient.FetchAsync(_http,ct);

    // This HEAD only checks if a published GitHub Release is present. It does
    // not download arbitrary files or consume a GitHub REST API request.
    async Task<bool> ProbeVerifiedReleaseAsync(
        VerifiedUpdateManifest manifest,CancellationToken ct)
    {
        var tag="v"+manifest.Version;
        var filename="SignalScheduler_Setup_V"+manifest.Version+".exe";
        var release=$"https://github.com/{Repo}/releases/download/{tag}/{filename}";
        try
        {
            using var request=new HttpRequestMessage(HttpMethod.Head,release);
            using var response=await _http.SendAsync(request,
                HttpCompletionOption.ResponseHeadersRead,ct);
            if(!response.IsSuccessStatusCode)return false;
            _downloadUrl=release;
            _releaseName=filename;
            return true;
        }
        catch(HttpRequestException){return false;}
        catch(TaskCanceledException){return false;}
    }

    // Legacy fallback: one REST request, never an unbounded loop. A 403 must
    // not invalidate a previously verified static manifest or cache.
    async Task<bool> TryLegacyApiFallbackAsync(CancellationToken ct)
    {
        if(DateTimeOffset.UtcNow<_nextApiRetryAt)return false;
        try
        {
            using var doc=await ReadJsonAsync(
                Api+"/actions/workflows/windows-build.yml/runs?branch=main&status=success&per_page=3",
                ct);
            if(!doc.RootElement.TryGetProperty("workflow_runs",out var runs) ||
               runs.ValueKind!=JsonValueKind.Array)return false;
            foreach(var item in runs.EnumerateArray())
            {
                if(Property(item,"head_branch")!="main" ||
                   Property(item,"conclusion")!="success" ||
                   !item.TryGetProperty("run_number",out var nValue) ||
                   !nValue.TryGetInt32(out var n) || n<=0 ||
                   !item.TryGetProperty("id",out var idValue) ||
                   !idValue.TryGetInt64(out var id) || id<=0)continue;
                _downloadUrl=_releaseName=_expectedSha256=null;
                _latestBuild=n;
                LatestVersionText.Text=$"已验证构建 #{n}（请到官网核对版本号）";
                return true;
            }
        }
        catch(HttpRequestException ex) when(
            ex.StatusCode is HttpStatusCode.Forbidden or
            HttpStatusCode.TooManyRequests)
        {
            _nextApiRetryAt=DateTimeOffset.UtcNow.AddMinutes(15);
        }
        catch(HttpRequestException){}
        catch(TaskCanceledException){}
        return false;
    }

    async void CheckUpdates_Click(object sender,RoutedEventArgs e)
    {
        if(_checking || _downloading)return;
        _checking=true;
        DownloadButton.Content="下载更新";
        UpdateButtons();
        try
        {
            UpdateStatusText.Text="正在检查最新正式版…";
            using var cts=new CancellationTokenSource(TimeSpan.FromSeconds(20));
            VerifiedUpdateManifest? manifest=null;
            string? failure=null;
            try{manifest=await ReadStaticManifestAsync(cts.Token);}
            catch(Exception ex) when(ex is HttpRequestException or
                TaskCanceledException or InvalidDataException)
            {
                failure=ex is TaskCanceledException?"网络等待超时":
                    ex is InvalidDataException?"更新清单暂不可用":"网络连接或更新清单访问失败";
            }

            if(manifest is not null)
            {
                ApplyManifest(manifest);
                SaveCache(manifest);
                if(_currentBuild>0 && _latestBuild<=_currentBuild)
                {
                    UpdateStatusText.Text="最新已验证的版本已安装，无需更新。";
                    return;
                }
                // A failed probe leaves the storefront accessible.
                using var headTimeout=new CancellationTokenSource(TimeSpan.FromSeconds(7));
                if(await ProbeVerifiedReleaseAsync(manifest,headTimeout.Token))
                {
                    DownloadButton.Content="下载并校验安装包";
                    UpdateStatusText.Text="发现最新正式版，下载后将自动校验安装包。";
                }
                else
                {
                    DownloadButton.Content="前往官网下载";
                    UpdateStatusText.Text="已确认最新版本，暂时无法直连安装包。请前往官网查看。";
                }
                return;
            }

            // Even under quota exhaustion, keep the known good answer rather
            // than saying "检查失败" and disabling the download link.
            var cached=TryLoadCache();
            if(cached is not null)
            {
                ApplyManifest(cached);
                DownloadButton.Content="前往官网下载";
                UpdateStatusText.Text="在线检查暂不可用（"+failure+
                    "）。当前显示近 7 天内的缓存记录，请点击「官网检查最新版」核对。";
                return;
            }
            // API fallback only matters when the new raw feed has not been
            // deployed yet; its failure is not fatal to manual updates.
            if(await TryLegacyApiFallbackAsync(cts.Token))
            {
                DownloadButton.Content="前往官网下载";
                UpdateStatusText.Text="更新清单暂不可用，已查到最近的成功构建。请到官网确认最新正式版。";
                return;
            }

            _latestBuild=0;
            LatestVersionText.Text="未能核实最新版本";
            UpdateStatusText.Text="暂时无法读取更新清单，请点击「官网检查最新版」查看。";
        }
        catch(Exception)
        {
            // A UI update check must never crash the WPF event handler.
            LatestVersionText.Text=_latestBuild>0
                ?LatestVersionText.Text:"未能核实最新版本";
            UpdateStatusText.Text="更新检查暂时无法完成。请点击「官网检查最新版」查看。";
        }
        finally
        {
            _checking=false;
            UpdateButtons();
        }
    }

    void OpenWebsite_Click(object sender,RoutedEventArgs e)=>OpenWebsite();

    void OpenWebsite()
    {
        try
        {
            Process.Start(new ProcessStartInfo(WebsiteUrl){UseShellExecute=true});
        }
        catch(Exception ex) when(ex is System.ComponentModel.Win32Exception or InvalidOperationException
            or NotSupportedException or UnauthorizedAccessException)
        {
            NoticeWindow.ShowMessage(Window.GetWindow(this),
                "无法打开默认浏览器，请复制下方网址前往购卡网。\n\n"+WebsiteUrl,
                "官网检查最新版",MessageBoxButton.OK,MessageBoxImage.Warning);
        }
    }

    async void DownloadUpdate_Click(object sender,RoutedEventArgs e)
    {
        if(_checking || _downloading || _latestBuild<=0 ||
           (_currentBuild>0 && _latestBuild<=_currentBuild))return;
        if(_downloadUrl is null || _releaseName is null ||
           string.IsNullOrWhiteSpace(_expectedSha256))
        {
            OpenWebsite();
            return;
        }
        if(!Regex.IsMatch(_releaseName,@"^SignalScheduler_Setup_V9\.\d{1,4}\.\d{1,4}\.exe$",
            RegexOptions.CultureInvariant))return;
        _downloading=true;
        DownloadProgress.Visibility=Visibility.Visible;
        DownloadProgress.Value=0;
        UpdateButtons();
        string? temp=null;
        try
        {
            using var token=new CancellationTokenSource(TimeSpan.FromMinutes(20));
            // Expected hash comes from the CI-verified GitHub update feed;
            // a release download is accepted only if its bytes match.
            var expected=_expectedSha256!;

            var folder=Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Downloads","MS002");
            Directory.CreateDirectory(folder);
            var path=Path.Combine(folder,_releaseName);
            temp=path+".partial";
            using var response=await _http.GetAsync(_downloadUrl,
                HttpCompletionOption.ResponseHeadersRead,token.Token);
            response.EnsureSuccessStatusCode();
            const long maxBytes=700L*1024*1024;
            if(response.Content.Headers.ContentLength is long length &&
               length>maxBytes)throw new InvalidDataException("安装包超过 700 MB 上限。");
            await using(var input=await response.Content.ReadAsStreamAsync(token.Token))
            await using(var output=new FileStream(temp,FileMode.Create,
                FileAccess.Write,FileShare.None,81920,true))
            {
                var bytes=new byte[131072];
                long total=0;
                int read;
                while((read=await input.ReadAsync(bytes,token.Token))>0)
                {
                    total+=read;
                    if(total>maxBytes)
                        throw new InvalidDataException("安装包超过下载大小限制。");
                    await output.WriteAsync(bytes.AsMemory(0,read),token.Token);
                    if(response.Content.Headers.ContentLength is long size && size>0)
                        DownloadProgress.Value=Math.Clamp(total*100d/size,0,100);
                }
            }
            // Windows needs the read handle closed before the verified file is moved.
            string actual;
            await using(var verify=File.OpenRead(temp))
                actual=Convert.ToHexString(await SHA256.HashDataAsync(verify,token.Token));
            if(!string.Equals(actual,expected,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("安装包 SHA256 校验失败，未保留下载文件。");
            File.Move(temp,path,true);
            temp=null;
            _downloaded=path;
            DownloadProgress.Value=100;
            UpdateStatusText.Text="新版安装包已下载并通过 SHA256 校验："+path+
                "。请先停止所有运行任务并关闭 MS002，再执行安装。";
        }
        catch(Exception ex)
        {
            UpdateStatusText.Text="下载失败："+ex.Message+
                "。可稍后重试，或前往官网下载。";
        }
        finally
        {
            try{if(temp is not null && File.Exists(temp))File.Delete(temp);}
            catch(IOException){}
            catch(UnauthorizedAccessException){}
            _downloading=false;
            UpdateButtons();
        }
    }

    void OpenDownloaded_Click(object sender,RoutedEventArgs e)
    {
        if(string.IsNullOrWhiteSpace(_downloaded) || !File.Exists(_downloaded))return;
        Process.Start(new ProcessStartInfo("explorer.exe")
        {
            Arguments="/select,\""+_downloaded+"\"",
            UseShellExecute=true
        });
    }
}
