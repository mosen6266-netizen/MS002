using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Hosting;
using SignalScheduler.Engine.Persistence;
using SignalScheduler.Shared;

namespace SignalScheduler.Engine.Signal;

public sealed class SignalGuardian : BackgroundService
{
    const string RpcUrl="http://127.0.0.1:7583/api/v1/rpc";
    // argparse4j 0.9.0 no longer falls back to English for zh_CN and
    // other unsupported JVM locales. Only force the bundled signal-cli
    // Java process to English, never the Windows OS or the Chinese WPF UI.
    internal const string JavaLocaleOptions="-Duser.language=en -Duser.country=US";
    static readonly Regex PhoneRegex=new(@"\+\d{7,15}",RegexOptions.Compiled);
    static readonly string[] DiagnosticTokens={
        "INFO","WARN","ERROR","FATAL","Exception","Connection","Socket","SSL","HTTP","failed","unable","timeout","Timeout"
    };

    // The daemon intentionally never enables global read receipts.
    // SignalReadCoordinator is invoked solely for the due speaker/group.

    readonly RuntimePaths _paths;
    readonly StateStore _store;
    readonly HttpClient _http=new(){Timeout=TimeSpan.FromSeconds(6)};
    readonly object _gate=new();
    Process? _owned;
    DateTimeOffset _lastOutput=DateTimeOffset.MinValue;
    DateTimeOffset? _firstFailure;
    int _restartCount;
    int _consecutiveFailures;
    volatile string _lastDaemonErrorCategory="";
    volatile bool _fatalClassPathError;
    volatile string _lastCrashCategory="";
    long _lastDaemonErrorAtMs;
    readonly SignalRestartBudget _crashBudget=new();
    DateTimeOffset _ownedStartedAt=DateTimeOffset.MinValue;
    int _lastUnexpectedExitCode=int.MinValue;
    int _recentCrashCount;
    string _lastExitCategory="";
    SignalGuardianSnapshot _snapshot=new(
        "starting","等待 Signal Guardian 启动","",false,0,DateTimeOffset.UtcNow,Array.Empty<string>());

    public SignalGuardian(RuntimePaths paths,StateStore store)
    {
        _paths=paths;
        _store=store;
    }

    public SignalGuardianSnapshot Snapshot
    {
        get { lock(_gate) return _snapshot; }
    }

    void SetSnapshot(string state,string detail,string version,bool owns,IReadOnlyList<string>? accounts=null)
    {
        lock(_gate)
        {
            _snapshot=new SignalGuardianSnapshot(
                state,detail,version,owns,_restartCount,DateTimeOffset.UtcNow,
                accounts ?? _snapshot.LiveAccounts,
                _lastDaemonErrorCategory,
                Interlocked.Read(ref _lastDaemonErrorAtMs),
                _lastUnexpectedExitCode,
                _recentCrashCount,
                _lastExitCategory);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
        if(!string.IsNullOrWhiteSpace(_paths.RuntimePreparationError))
        {
            SetSnapshot("missing-runtime",_paths.RuntimePreparationError,
                "",false,Array.Empty<string>());
            return;
        }

        // Verify every bundled JAR against the CI-generated hash manifest
        // before even attempting Java. MissingResourceException is frequently
        // caused by a partially quarantined or mixed-version classpath.
        var integrity=RuntimeIntegrityCheck.Verify(_paths.RuntimeRoot);
        if(!integrity.Healthy)
        {
            SetSnapshot("missing-runtime",
                integrity.Detail,"",false,Array.Empty<string>());
            return; // Never repeatedly launch a known-broken runtime.
        }

        var bundleReady=await ProbeJavaResourceBundleAsync(stoppingToken);
        if(!bundleReady)
        {
            SetSnapshot("missing-runtime",
                "内置 Java 实际加载 argparse4j 资源失败（已通过独立资源文件验证仍无法读取）。"+
                "已阻止 Signal 反复启动。请在诊断报告中查看 Java 运行环境并检查安全软件隔离记录。",
                "",false,Array.Empty<string>());
            return;
        }

        var version=await ReadSignalCliVersionAsync(stoppingToken);

        var initial=await ProbeAsync(stoppingToken);
        if(initial.Kind=="valid")
        {
            SetSnapshot("healthy","检测到已运行的 signal-cli，复用现有服务",version,false,initial.Accounts);
        }
        else if(initial.Kind=="foreign")
        {
            SetSnapshot("external-conflict","7583 端口被非 signal-cli 服务占用，未自动结束其他程序",version,false,Array.Empty<string>());
        }
        else
        {
            await StartOwnedAsync(version,stoppingToken);
        }

        while(!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10),stoppingToken);
                var probe=await ProbeAsync(stoppingToken);

                if(probe.Kind=="valid")
                {
                    _consecutiveFailures=0;
                    _firstFailure=null;
                    if(_owned is { HasExited:false } &&
                       DateTimeOffset.UtcNow-_ownedStartedAt>TimeSpan.FromMinutes(2))
                    {
                        _crashBudget.ResetAfterStableRun();
                        _recentCrashCount=0;
                    }
                    SetSnapshot("healthy","Signal JSON-RPC 正常",version,_owned is { HasExited:false },probe.Accounts);
                    continue;
                }

                if(probe.Kind=="foreign")
                {
                    SetSnapshot("external-conflict","7583 端口返回的不是 signal-cli JSON-RPC；Guardian 不会误杀未知进程",version,false,Array.Empty<string>());
                    continue;
                }

                _consecutiveFailures++;
                _firstFailure ??= DateTimeOffset.UtcNow;

                if(_owned is { HasExited:true })
                {
                    // An exited process is not evidence of a particular fault
                    // cause. Wait for its redirected output to drain before
                    // classifying it. Never emit a raw stack trace or account.
                    var dead=_owned;
                    try { await dead.WaitForExitAsync(stoppingToken); }
                    catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested) { break; }
                    var exitCode=SafeExitCode(dead);
                    _lastUnexpectedExitCode=exitCode;
                    _lastExitCategory=SignalCrashPolicy.SafeCode(
                        _lastCrashCategory.Length>0?_lastCrashCategory:
                        SignalCrashPolicy.ClassifyExitCode(exitCode));
                    _lastDaemonErrorCategory="ERROR SignalRuntime."+_lastExitCategory;
                    Interlocked.Exchange(ref _lastDaemonErrorAtMs,
                        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

                    var runtime=RuntimeIntegrityCheck.Verify(_paths.RuntimeRoot);
                    if(!runtime.Healthy)
                    {
                        SetSnapshot("missing-runtime",
                            "Signal 退出后发现运行文件异常："+runtime.Detail,
                            version,true,Array.Empty<string>());
                        return;
                    }
                    if(_fatalClassPathError)
                    {
                        SetSnapshot("missing-runtime",
                            SignalCrashPolicy.ExitDetail(exitCode,"SIGNAL_BUNDLE",true,1),
                            version,true,Array.Empty<string>());
                        return;
                    }

                    var mayRetry=_crashBudget.Register(DateTimeOffset.UtcNow);
                    _recentCrashCount=_crashBudget.Count;
                    var description=SignalCrashPolicy.ExitDetail(
                        exitCode,_lastExitCategory,!mayRetry,_recentCrashCount);
                    if(!mayRetry)
                    {
                        SetSnapshot("fault",description,version,true,Array.Empty<string>());
                        return; // no endless restarts, preserve all task states
                    }
                    SetSnapshot("restarting",description,version,true,Array.Empty<string>());
                    await RestartOwnedAsync(version,stoppingToken);
                    continue;
                }

                var failureAge=DateTimeOffset.UtcNow-_firstFailure.Value;
                var outputAge=DateTimeOffset.UtcNow-_lastOutput;

                if(failureAge<TimeSpan.FromSeconds(45) || outputAge<TimeSpan.FromSeconds(25))
                {
                    SetSnapshot("busy","signal-cli 暂时繁忙或正在同步，暂不重启",version,_owned is { HasExited:false },Snapshot.LiveAccounts);
                    continue;
                }

                if(_owned is { HasExited:false } && _consecutiveFailures>=5)
                {
                    SetSnapshot("fault","signal-cli 长时间无 RPC 且无处理输出，Guardian 准备安全重启",version,true,Snapshot.LiveAccounts);
                    await RestartOwnedAsync(version,stoppingToken);
                }
                else if(_owned is null)
                {
                    // A reused daemon disappeared. Pause task state before
                    // replacing it; this must never resume any task implicitly.
                    if(await _store.TryPrepareGuardianRestartAsync(true,stoppingToken))
                        await StartOwnedAsync(version,stoppingToken);
                }
            }
            catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch(Exception ex)
            {
                SetSnapshot("fault",$"Guardian 异常：{Short(ex.Message)}",version,_owned is { HasExited:false },Snapshot.LiveAccounts);
                try { await Task.Delay(3000,stoppingToken); } catch { }
            }
        }

        }
        finally
        {
            // BackgroundService cancellation can interrupt startup/probing,
            // before the normal loop tail runs. Always reap the Java daemon
            // we launched, even when a task is cancelled or startup throws.
            // The IPC safety gate decides whether shutdown is permitted.
            await StopOwnedAsync();
        }
    }

    async Task StartOwnedAsync(string version,CancellationToken ct)
    {
        if(!await IsPortFreeAsync(ct))
        {
            var probe=await ProbeAsync(ct);
            if(probe.Kind=="valid")
            {
                SetSnapshot("healthy","复用其他实例提供的 signal-cli",version,false,probe.Accounts);
                return;
            }
            SetSnapshot("external-conflict","7583 仍被其他程序占用，Guardian 未启动第二个 daemon",version,false,Array.Empty<string>());
            return;
        }

        _fatalClassPathError=false;
        _lastCrashCategory="";
        var psi=CreateSignalJavaStartInfo("org.asamk.signal.Main",
            "--output=json","daemon","--http=127.0.0.1:7583");

        var p=new Process{StartInfo=psi};
        p.OutputDataReceived+=(_,e)=>OnProcessLine(e.Data);
        p.ErrorDataReceived+=(_,e)=>OnProcessLine(e.Data);
        // Do not subscribe Process.Exited to SetSnapshot("fault"). That
        // callback previously raced intentional shutdowns and a newer daemon,
        // producing repeated false critical popups after recovery.

        if(!p.Start())
            throw new InvalidOperationException("无法启动 signal-cli");

        _owned=p;
        _ownedStartedAt=DateTimeOffset.UtcNow;
        _lastOutput=_ownedStartedAt;
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        SetSnapshot("starting","正在启动内置 signal-cli",version,true,Array.Empty<string>());

        for(var i=0;i<18 && !ct.IsCancellationRequested;i++)
        {
            await Task.Delay(1500,ct);
            var probe=await ProbeAsync(ct);
            if(probe.Kind=="valid")
            {
                _consecutiveFailures=0;
                _firstFailure=null;
                SetSnapshot("healthy","内置 signal-cli 已启动",version,true,probe.Accounts);
                return;
            }
            if(p.HasExited) break;
        }

        if(p.HasExited)
            SetSnapshot("restarting",
                "Signal 进程在启动期间退出；正在记录退出码并进行有限次数安全恢复。",
                version,true,Array.Empty<string>());
        else
            SetSnapshot("busy","signal-cli 启动较慢，Guardian 继续观察",version,true,Array.Empty<string>());
    }

    async Task RestartOwnedAsync(string version,CancellationToken ct)
    {
        // No Java process may be killed while an irreversible send is in flight.
        // If Java already crashed, quarantine ambiguous messages before starting
        // another daemon. The SQLite phase pauses tasks and never auto-resumes.
        var exited=_owned is null || _owned.HasExited;
        if(!await _store.TryPrepareGuardianRestartAsync(exited,ct))
        {
            SetSnapshot("busy",
                "仍有正在发送或结果未知的消息，已暂停任务，暂不重启 Signal。",
                version,_owned is {HasExited:false},Snapshot.LiveAccounts);
            return;
        }

        _restartCount++;
        await StopOwnedAsync();
        await Task.Delay(TimeSpan.FromSeconds(Math.Min(20,5+_restartCount*3)),ct);
        _consecutiveFailures=0;
        _firstFailure=null;
        await StartOwnedAsync(version,ct);
    }

    async Task StopOwnedAsync()
    {
        var p=_owned;
        _owned=null;
        if(p is null)return;
        try
        {
            if(!p.HasExited)
            {
                try{p.Kill(entireProcessTree:true);}
                catch(InvalidOperationException){} // exited during the kill
                // Keep waiting for actual termination rather than releasing
                // the Process object immediately while java.dll is still mapped.
                await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            }
        }
        catch(Exception ex)
        {
            SetSnapshot("fault",
                "后台 Java 进程未确认完全退出："+ex.GetType().Name,
                Snapshot.SignalCliVersion,true,Snapshot.LiveAccounts);
            // The installer independently checks that bundled runtime files
            // are unlocked, and must fail closed if the process survives.
        }
        finally{p.Dispose();}
    }

    // Raw signal-cli stdout includes inbound JSON envelopes containing full
    // message bodies, group IDs and personal identifiers. Never persist a
    // substring of daemon-controlled output, even if it happens to contain
    // "INFO", "ERROR" or a telephone-number regex match.
    public static string? SanitizeDaemonDiagnostic(string? line)
    {
        if(string.IsNullOrWhiteSpace(line)) return null;
        if(line.TrimStart().StartsWith("{",StringComparison.Ordinal) ||
           line.Contains("\"envelope\"",StringComparison.OrdinalIgnoreCase))
            return null;

        if(line.Contains("MissingResourceException",StringComparison.Ordinal) &&
           line.Contains("ArgumentParserImpl",StringComparison.Ordinal))
            return "ERROR SignalRuntime.MissingArgumentParserResource";
        if(line.Contains("ServerSideErrorException",StringComparison.Ordinal))
            return "ERROR SignalSend.ServerSideErrorException";
        if(line.Contains("AccountCheckException",StringComparison.Ordinal))
            return "ERROR SignalAccount.AccountCheckException";
        if(line.Contains("UntrustedIdentity",StringComparison.Ordinal))
            return "ERROR SignalAccount.UntrustedIdentity";
        if(line.Contains("SignalJsonRpcDispatcherHandler",StringComparison.Ordinal) &&
           line.Contains("ERROR",StringComparison.Ordinal))
            return "ERROR SignalSend.RpcDispatcher";
        if(line.Contains("ReceiveHelper",StringComparison.Ordinal) &&
           line.Contains("WARN",StringComparison.Ordinal))
            return "WARN SignalReceive.ConnectionInterrupted";
        if(line.Contains("HttpServerHandler",StringComparison.Ordinal) &&
           line.Contains("no authentication",StringComparison.OrdinalIgnoreCase))
            return "WARN LocalRpc.UnauthenticatedLoopback";
        if(line.Contains("DaemonCommand",StringComparison.Ordinal) &&
           line.Contains("INFO",StringComparison.Ordinal))
            return "INFO SignalDaemon.Started";
        if(line.Contains("SocketTimeoutException",StringComparison.Ordinal) ||
           line.Contains("ConnectException",StringComparison.Ordinal))
            return "ERROR SignalNetwork.Connection";
        if(line.Contains("Exception",StringComparison.Ordinal) &&
           (line.Contains("ERROR",StringComparison.Ordinal) ||
            line.Contains("Caused by:",StringComparison.Ordinal)))
            return "ERROR SignalDaemon.OtherException";
        return null;
    }

    void OnProcessLine(string? line)
    {
        if(string.IsNullOrWhiteSpace(line)) return;
        _lastOutput=DateTimeOffset.UtcNow;
        if(line.Contains("MissingResourceException",StringComparison.Ordinal) &&
           line.Contains("ArgumentParserImpl",StringComparison.Ordinal))
            _fatalClassPathError=true;
        var crashCode=SignalCrashPolicy.Classify(line);
        if(crashCode.Length>0)_lastCrashCategory=crashCode;
        var sanitized=SanitizeDaemonDiagnostic(line);
        if(sanitized is null && crashCode.Length==0)return;
        if(crashCode.Length>0)
            sanitized="ERROR SignalRuntime."+crashCode;
        if(sanitized is null)return;
        if(sanitized.StartsWith("ERROR ",StringComparison.Ordinal))
        {
            _lastDaemonErrorCategory=sanitized;
            Interlocked.Exchange(ref _lastDaemonErrorAtMs,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }

        try
        {
            RotateLogIfNeeded();
            File.AppendAllText(_paths.SignalCliLogPath,
                $"{DateTimeOffset.Now:O} {sanitized}{Environment.NewLine}");
        }
        catch { }
    }

    void RotateLogIfNeeded()
    {
        try
        {
            var f=new FileInfo(_paths.SignalCliLogPath);
            if(!f.Exists || f.Length<4*1024*1024) return;
            var bak=_paths.SignalCliLogPath+".1";
            if(File.Exists(bak)) File.Delete(bak);
            File.Move(_paths.SignalCliLogPath,bak);
        }
        catch { }
    }

    private ProcessStartInfo CreateSignalJavaStartInfo(
        string entryClass,params string[] signalArguments)
    {
        // Use ArgumentList rather than concatenating command-line strings.
        // Windows accounts / install paths can contain non-ASCII characters
        // and spaces. The API escapes each JVM argument unambiguously.
        var psi=new ProcessStartInfo
        {
            FileName=_paths.JavaExe,
            WorkingDirectory=_paths.SignalCliHome,
            UseShellExecute=false,
            CreateNoWindow=true,
            RedirectStandardOutput=true,
            RedirectStandardError=true
        };
        foreach(var option in JavaLocaleOptions.Split(' ',StringSplitOptions.RemoveEmptyEntries))
            psi.ArgumentList.Add(option);
        psi.ArgumentList.Add("-classpath");
        // Put the SHA256-verified upstream English bundles on the classpath
        // as ordinary files before the JAR collection. This makes resource
        // resolution independent of JAR ZIP resource lookup peculiarities.
        psi.ArgumentList.Add(Path.Combine(_paths.SignalCliHome,"resource-overlay")+
            Path.PathSeparator+_paths.SignalCliLibWildcard);
        psi.ArgumentList.Add(entryClass);
        foreach(var arg in signalArguments)
            psi.ArgumentList.Add(arg);
        psi.Environment["JAVA_HOME"]=Path.GetDirectoryName(Path.GetDirectoryName(_paths.JavaExe))!;
        psi.Environment["PATH"]=$"{Path.GetDirectoryName(_paths.JavaExe)};{psi.Environment["PATH"]}";
        // A globally configured JVM agent or system-class-loader override
        // may redirect ResourceBundle lookups even when JAR hashes match.
        // These environment variables are isolated from this one child only.
        psi.Environment.Remove("JAVA_TOOL_OPTIONS");
        psi.Environment.Remove("JDK_JAVA_OPTIONS");
        psi.Environment.Remove("_JAVA_OPTIONS");
        return psi;
    }

    private async Task<bool> ProbeJavaResourceBundleAsync(CancellationToken ct)
    {
        // Test the exact ResourceBundle.getBundle() operation which formerly
        // threw MissingResourceException on some Windows computers. Never
        // accept file presence or JAR hashes alone as a startup guarantee.
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(18));
        using var process=new Process{
            StartInfo=CreateSignalJavaStartInfo("MS002ResourceBundleProbe")
        };
        try
        {
            if(!process.Start())return false;
            var output=process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error=process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var stdout=await output;
            _=await error; // Never log raw Java stderr containing local paths.
            return process.ExitCode==0 &&
                stdout.Contains("MS002_BUNDLE_OK",StringComparison.Ordinal);
        }
        catch(Exception ex) when(ex is IOException or InvalidOperationException
            or OperationCanceledException)
        {
            return false;
        }
        finally
        {
            // Kill only the one probe process created by this Engine.
            try
            {
                if(!process.HasExited)
                {
                    process.Kill(entireProcessTree:true);
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
                }
            }
            catch { }
        }
    }

    async Task<string> ReadSignalCliVersionAsync(CancellationToken ct)
    {
        try
        {
            var psi=CreateSignalJavaStartInfo("org.asamk.signal.Main","--version");
            using var p=Process.Start(psi)!;
            var stdout=await p.StandardOutput.ReadToEndAsync(ct);
            var stderr=await p.StandardError.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);
            var s=string.IsNullOrWhiteSpace(stdout)?stderr:stdout;
            return Short(s.Trim());
        }
        catch(Exception ex) { return $"未知 ({Short(ex.Message)})"; }
    }

    async Task<(string Kind,List<string> Accounts)> ProbeAsync(CancellationToken ct)
    {
        try
        {
            using var req=new HttpRequestMessage(HttpMethod.Post,RpcUrl)
            {
                Content=JsonContent.Create(new{jsonrpc="2.0",method="listAccounts",id=1})
            };
            using var linked=CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(TimeSpan.FromSeconds(5));
            using var resp=await _http.SendAsync(req,linked.Token);

            var text=await resp.Content.ReadAsStringAsync(linked.Token);
            if(!resp.IsSuccessStatusCode)
                return ("foreign",new());

            using var doc=JsonDocument.Parse(text);
            var root=doc.RootElement;
            if(!root.TryGetProperty("jsonrpc",out var jr) || jr.GetString()!="2.0")
                return ("foreign",new());
            if(!root.TryGetProperty("result",out var result) || result.ValueKind!=JsonValueKind.Array)
                return ("foreign",new());

            var accounts=new List<string>();
            foreach(var item in result.EnumerateArray())
            {
                if(item.ValueKind==JsonValueKind.String)
                    accounts.Add(item.GetString()!);
                else if(item.ValueKind==JsonValueKind.Object)
                {
                    if(item.TryGetProperty("number",out var n) && n.ValueKind==JsonValueKind.String)
                        accounts.Add(n.GetString()!);
                    else if(item.TryGetProperty("aci",out var aci) && aci.ValueKind==JsonValueKind.String)
                        accounts.Add(aci.GetString()!);
                    else if(item.TryGetProperty("username",out var u) && u.ValueKind==JsonValueKind.String)
                        accounts.Add(u.GetString()!);
                }
            }
            return ("valid",accounts);
        }
        catch(HttpRequestException) { return ("offline",new()); }
        catch(TaskCanceledException) { return ("offline",new()); }
        catch(JsonException) { return ("foreign",new()); }
        catch { return ("offline",new()); }
    }

    static async Task<bool> IsPortFreeAsync(CancellationToken ct)
    {
        try
        {
            using var tcp=new System.Net.Sockets.TcpClient();
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(350);
            await tcp.ConnectAsync(IPAddress.Loopback,7583,timeout.Token);
            return false;
        }
        catch { return true; }
    }

    static string Short(string s)
    {
        s=s.Replace("\r"," ").Replace("\n"," ").Trim();
        return s.Length<=180?s:s[..180];
    }

    static int SafeExitCode(Process p)
    {
        try { return p.ExitCode; } catch { return -1; }
    }
}
