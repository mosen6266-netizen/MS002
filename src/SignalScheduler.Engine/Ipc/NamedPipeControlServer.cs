using Microsoft.Extensions.Hosting;
using System.IO.Pipes;
using System.Text.Json;
using SignalScheduler.Engine.Persistence;
using SignalScheduler.Engine.Licensing;
using SignalScheduler.Engine.Engine;
using SignalScheduler.Engine.Signal;
using SignalScheduler.Shared;

namespace SignalScheduler.Engine.Ipc;

public sealed class NamedPipeControlServer : BackgroundService
{
    const string PipeName="SignalScheduler.V8.Control";
    readonly StateStore _store;
    readonly SignalGuardian _guardian;
    readonly SignalReadCoordinator _read;
    readonly SignalLinkManager _link;
    readonly LicenseManager _license;
    readonly LiveProbeCoordinator _liveProbe;
    readonly LiveBatchQueueTelemetry _queueTelemetry;
    readonly IHostApplicationLifetime _lifetime;

    public NamedPipeControlServer(
        StateStore store,
        SignalGuardian guardian,
        SignalReadCoordinator read,
        SignalLinkManager link,
        LicenseManager license,
        LiveProbeCoordinator liveProbe,
        LiveBatchQueueTelemetry queueTelemetry,
        IHostApplicationLifetime lifetime)
    {
        _store=store;
        _guardian=guardian;
        _read=read;
        _link=link;
        _license=license;
        _liveProbe=liveProbe;
        _queueTelemetry=queueTelemetry;
        _lifetime=lifetime;
    }

    static T ParsePayload<T>(JsonElement? payload)
    {
        if(payload is not { } data || data.ValueKind!=JsonValueKind.Object)
            throw new ArgumentException("请求缺少有效参数。");
        try
        {
            return data.Deserialize<T>()
                ??throw new ArgumentException("参数内容为空。");
        }
        catch(JsonException)
        {
            throw new ArgumentException("参数格式错误。");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while(!ct.IsCancellationRequested)
        {
            await using var pipe=new NamedPipeServerStream(PipeName,PipeDirection.InOut,4,PipeTransmissionMode.Byte,PipeOptions.Asynchronous);
            try
            {
                await pipe.WaitForConnectionAsync(ct);
                using var reader=new StreamReader(pipe,leaveOpen:true);
                using var writer=new StreamWriter(pipe,leaveOpen:true){AutoFlush=true};
                // An idle or stalled UI connection must not monopolize the control pipe.
                string? line;
                using(var inputTimeout=CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    inputTimeout.CancelAfter(TimeSpan.FromSeconds(15));
                    line=await reader.ReadLineAsync(inputTimeout.Token);
                }
                if(string.IsNullOrWhiteSpace(line)) continue;

                var request=JsonSerializer.Deserialize<ControlRequest>(line);
                ControlResponse response;
                switch(request?.Command)
                {
                    case ControlCommands.Ping:
                        response=new ControlResponse(true,Data:new{pong=true});
                        break;
                    case ControlCommands.Status:
                        var s=_guardian.Snapshot;
                        response=new ControlResponse(true,Data:new{
                            version="9.3.0",
                            engine="running",
                            signal=s.State,
                            signalDetail=s.Detail,
                            signalCli=s.SignalCliVersion,
                            liveAccounts=s.LiveAccounts.Count,
                            process=Environment.ProcessId
                        });
                        break;
                    case ControlCommands.SignalStatus:
                        response=new ControlResponse(true,Data:_guardian.Snapshot);
                        break;
                    case ControlCommands.DashboardPulse:
                        response=new ControlResponse(true,Data:_store.GetDashboardPulse(_guardian.Snapshot,ct));
                        break;
                    case ControlCommands.Dashboard:
                        response=new ControlResponse(true,Data:await _store.GetDashboardAsync(_guardian.Snapshot,ct));
                        break;
                    case ControlCommands.StartLink:
                        response=new ControlResponse(true,Data:await _link.StartAsync("Signal Scheduler V8",ct));
                        break;
                    case ControlCommands.LinkStatus:
                        response=new ControlResponse(true,Data:_link.Snapshot);
                        break;
                    case ControlCommands.CancelLink:
                        _link.Cancel();
                        response=new ControlResponse(true,Data:_link.Snapshot);
                        break;
                    case ControlCommands.UpdateStatus:
                        response=new ControlResponse(true,Data:await _store.GetUpdateReadinessAsync(ct));
                        break;
                    case ControlCommands.ReadHealth:
                        response=new ControlResponse(true,Data:await _read.GetHealthAsync(ct));
                        break;
                    case ControlCommands.ResumePreview:
                    case ControlCommands.ResumeApply:
                        try
                        {
                            response=new ControlResponse(true,Data:request.Command==ControlCommands.ResumePreview
                                ?_store.PreviewResume(ParsePayload<ResumePreviewRequest>(request.Payload),ct)
                                :_store.ApplyResume(ParsePayload<ResumeChoice>(request.Payload),ct));
                        }
                        catch(Exception ex) when(ex is InvalidOperationException or ArgumentException or InvalidDataException)
                        {
                            response=new ControlResponse(false,Error:ex.Message);
                        }
                        catch(Exception ex) when(ex is JsonException or Microsoft.Data.Sqlite.SqliteException)
                        {
                            response=new ControlResponse(false,Error:"未能读取或保存任务进度，请刷新检查，避免重复操作。");
                        }
                        break;
                    case ControlCommands.BatchMonitor:
                    case ControlCommands.BatchAlerts:
                    case ControlCommands.LiveBatchList:
                        // Overlay ephemeral account-lock telemetry on the
                        // persisted snapshot. Only the UI receives this flag;
                        // durable dispatch decisions still use SQLite state.
                        var liveJobs=request.Command==ControlCommands.LiveBatchList
                            ?await _store.ListLiveBatchAsync(ct)
                            :await _store.MonitorBatchesAsync(request.Command==ControlCommands.BatchAlerts,ct);
                        response=new ControlResponse(true,Data:liveJobs.Select(job=>
                            job.State=="Running" &&
                            _queueTelemetry.IsWaitingForAccount(job.JobId)
                                ?job with {RuntimePhase="WaitingAccount"}
                                :job).ToArray());
                        break;
                    case ControlCommands.LiveBatchHistoryPage:
                        try
                        {
                            var input=ParsePayload<LiveBatchHistoryPageRequest>(request.Payload);
                            response=new ControlResponse(true,
                                Data:await _store.ListLiveBatchHistoryPageAsync(input,ct));
                        }
                        catch(Exception ex) when(ex is ArgumentException or InvalidOperationException)
                        {
                            response=new ControlResponse(false,Error:ex.Message);
                        }
                        break;
                    case ControlCommands.LiveBatchHistoryDetail:
                        try
                        {
                            var input=ParsePayload<LiveBatchHistoryDetailRequest>(request.Payload);
                            response=new ControlResponse(true,
                                Data:await _store.GetLiveBatchHistoryDetailAsync(input.JobId,ct));
                        }
                        catch(Exception ex) when(ex is ArgumentException or InvalidOperationException or IOException)
                        {
                            response=new ControlResponse(false,Error:ex.Message);
                        }
                        break;
                    case ControlCommands.LiveBatchInspect:
                        try
                        {
                            var media=ParsePayload<LiveBatchMediaInspectionRequest>(request.Payload);
                            response=new ControlResponse(true,
                                Data:await _store.InspectLiveBatchMediaAsync(media,ct));
                        }
                        catch(Exception ex) when(ex is ArgumentException or
                            InvalidOperationException or IOException or UnauthorizedAccessException)
                        {
                            response=new ControlResponse(false,Error:ex.Message);
                        }
                        break;
                    case ControlCommands.LiveBatchPreflight:
                        try
                        {
                            var input=ParsePayload<LiveBatchPreflightRequest>(request.Payload);
                            var checkedResult=await _store.PreflightLiveBatchAsync(input,ct);
                            var findings=checkedResult.Issues.ToList();
                            var permit=await _license.CheckAsync(ct);
                            if(permit.State!="active" || !permit.ServerReachable ||
                               permit.LeaseUntil<=DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                                findings.Add(new LiveBatchPreflightIssue("错误",
                                    "当前授权尚未通过在线校验，请先检查授权状态。"));
                            if(!string.Equals(_guardian.Snapshot.State,"healthy",
                                StringComparison.OrdinalIgnoreCase))
                                findings.Add(new LiveBatchPreflightIssue("错误",
                                    "Signal 后台服务未就绪，无法启动真实任务。"));
                            response=new ControlResponse(true,Data:checkedResult with {
                                Issues=findings,CanStart=!findings.Any(x=>x.Level=="错误")
                            });
                        }
                        catch(Exception ex) when(ex is ArgumentException or InvalidOperationException or
                            KeyNotFoundException or IOException or UnauthorizedAccessException)
                        {
                            response=new ControlResponse(false,Error:ex.Message);
                        }
                        break;
                    case ControlCommands.LiveBatchStart:
                        try
                        {
                            var requestData=ParsePayload<LiveBatchStartRequest>(request.Payload);
                            var license=await _license.CheckAsync(ct);
                            if(license.State!="active" || !license.ServerReachable ||
                                license.LeaseUntil<=_license.LicenseNowUnixSeconds())
                                throw new InvalidOperationException("没有有效的在线卡密，请先联网校验。");
                            if(!string.Equals(_guardian.Snapshot.State,"healthy",
                                StringComparison.OrdinalIgnoreCase))
                                throw new InvalidOperationException("Signal 服务未就绪，无法启动。");
                            response=new ControlResponse(true,
                                Data:await _store.StartLiveBatchAsync(requestData,ct));
                        }
                        catch(Exception ex) when(ex is ArgumentException or InvalidOperationException
                            or IOException or KeyNotFoundException or UnauthorizedAccessException)
                        {
                            response=new ControlResponse(false,Error:ex.Message);
                        }
                        break;
                    case ControlCommands.LiveBatchControl:
                        try
                        {
                            var control=ParsePayload<LiveBatchControlRequest>(request.Payload);
                            if(control.Action=="resume")
                                throw new InvalidOperationException("请从运行任务读取最新进度并核对后继续。");
                            response=new ControlResponse(true,
                                Data:await _store.ControlLiveBatchAsync(control,ct));
                        }
                        catch(Exception ex) when(ex is ArgumentException or InvalidOperationException
                            or KeyNotFoundException)
                        {
                            response=new ControlResponse(false,Error:ex.Message);
                        }
                        break;
                    case ControlCommands.LivePilotList:
                        response=new ControlResponse(true,
                            Data:await _store.ListLivePilotsAsync(ct));
                        break;
                    case ControlCommands.LivePilotPlan:
                        try
                        {
                            var plan=ParsePayload<LivePilotPlanRequest>(request.Payload);
                            if(plan is null || !plan.ConfirmRealSend)
                                throw new ArgumentException("没有确认真实自动测试。");
                            var permit=await _license.CheckAsync(ct);
                            if(permit.State!="active" || !permit.ServerReachable ||
                               permit.LeaseUntil<=DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                                throw new InvalidOperationException("没有有效在线授权，请先完成卡密检查。");
                            if(_guardian.Snapshot.State!="healthy")
                                throw new InvalidOperationException("Signal 服务暂不可用，未启动自动实发。");
                            response=new ControlResponse(true,
                                Data:await _store.PlanLivePilotAsync(plan,ct));
                        }
                        catch(Exception ex) when(ex is ArgumentException or InvalidOperationException
                            or KeyNotFoundException or IOException)
                        {
                            response=new ControlResponse(false,Error:ex.Message);
                        }
                        break;
                    case ControlCommands.LivePilotControl:
                        try
                        {
                            var action=ParsePayload<LivePilotControlRequest>(request.Payload);
                            response=new ControlResponse(true,
                                Data:await _store.ControlLivePilotAsync(action,ct));
                        }
                        catch(Exception ex) when(ex is ArgumentException or InvalidOperationException
                            or KeyNotFoundException)
                        {
                            response=new ControlResponse(false,Error:ex.Message);
                        }
                        break;
                    case ControlCommands.LiveProbeSend:
                        try
                        {
                            var confirm=ParsePayload<LiveProbeRequest>(request.Payload);
                            response=new ControlResponse(true,
                                Data:await _liveProbe.SendOnceAsync(confirm,ct));
                        }
                        catch(Exception ex) when(ex is ArgumentException or InvalidOperationException
                            or IOException or KeyNotFoundException or HttpRequestException)
                        {
                            response=new ControlResponse(false,
                                Error:"实发诊断未成功完成："+ex.Message+
                                "。请先在恢复中心核对，不能盲目重试。");
                        }
                        break;
                    case ControlCommands.LicenseStatus:
                        response=new ControlResponse(true,Data:_license.Status);
                        break;
                    case ControlCommands.LicenseActivate:
                        try
                        {
                            var activation=ParsePayload<LicenseActivationRequest>(request.Payload);
                            response=new ControlResponse(true,
                                Data:await _license.ActivateAsync(activation,ct));
                        }
                        catch(Exception ex) when(ex is ArgumentException or HttpRequestException
                            or InvalidOperationException or IOException
                            or System.Security.Cryptography.CryptographicException
                            or JsonException or FormatException)
                        {
                            response=new ControlResponse(false,Error:ex.Message);
                        }
                        break;
                    case ControlCommands.LicenseCheck:
                        response=new ControlResponse(true,
                            Data:await _license.CheckAsync(ct));
                        break;
                    case ControlCommands.ImageImport:
                        try
                        {
                            var image=ParsePayload<ImageImportRequest>(request.Payload);
                            response=new ControlResponse(true,
                                Data:await _store.ImportImageAsync(image,ct));
                        }
                        catch(Exception ex) when(ex is ArgumentException or IOException
                            or UnauthorizedAccessException)
                        {
                            response=new ControlResponse(false,Error:ex.Message);
                        }
                        break;
                    case ControlCommands.ImageCheck:
                        try
                        {
                            var input=ParsePayload<ImageCheckRequest>(request.Payload);
                            response=new ControlResponse(true,
                                Data:await _store.CheckImagesAsync(input,ct));
                        }
                        catch(ArgumentException ex)
                        {
                            response=new ControlResponse(false,Error:ex.Message);
                        }
                        break;
                    case ControlCommands.ImageLookup:
                        try
                        {
                            var image=ParsePayload<ImageLookupRequest>(request.Payload);
                            response=new ControlResponse(true,
                                Data:await _store.LookupImageAsync(image,ct));
                        }
                        catch(Exception ex) when(ex is ArgumentException or IOException
                            or UnauthorizedAccessException)
                        {
                            response=new ControlResponse(false,Error:ex.Message);
                        }
                        break;
                    case ControlCommands.PreviewList:
                        response=new ControlResponse(true,Data:await _store.ListPreviewTasksAsync(ct));
                        break;
                    case ControlCommands.PreviewPlan:
                        try
                        {
                            var plan=ParsePayload<PreviewTaskPlanRequest>(request.Payload);
                            response=new ControlResponse(true,
                                Data:await _store.PlanPreviewTasksAsync(plan,ct));
                        }
                        catch(Exception ex) when(ex is ArgumentException or InvalidOperationException
                            or KeyNotFoundException)
                        {
                            response=new ControlResponse(false,Error:ex.Message);
                        }
                        break;
                    case ControlCommands.PreviewControl:
                        try
                        {
                            var action=ParsePayload<PreviewTaskControlRequest>(request.Payload);
                            response=new ControlResponse(true,
                                Data:await _store.ControlPreviewTaskAsync(action,ct));
                        }
                        catch(Exception ex) when(ex is ArgumentException or InvalidOperationException
                            or KeyNotFoundException)
                        {
                            response=new ControlResponse(false,Error:ex.Message);
                        }
                        break;
                    case ControlCommands.ManualDispatchReview:
                        try
                        {
                            var requestReview=ParsePayload<ManualDispatchReviewRequest>(
                                request.Payload);
                            response=new ControlResponse(true,
                                Data:await _store.ReviewAmbiguousDispatchAsync(requestReview,ct));
                        }
                        catch(Exception ex) when(ex is ArgumentException or KeyNotFoundException
                            or InvalidOperationException)
                        {
                            response=new ControlResponse(false,Error:ex.Message);
                        }
                        break;
                    case ControlCommands.RecoveryOverview:
                        response=new ControlResponse(true,Data:await _store.GetRecoveryOverviewAsync(ct));
                        break;
                    case ControlCommands.AccountGroupCatalog:
                        response=new ControlResponse(true,
                            Data:await _store.GetAccountGroupOverviewAsync(ct));
                        break;
                    case ControlCommands.UpdateAccount:
                        try
                        {
                            var account=ParsePayload<UpdateManagedAccount>(request.Payload);
                            response=new ControlResponse(true,
                                Data:await _store.UpdateManagedAccountAsync(account,ct));
                        }
                        catch(Exception ex) when(ex is ArgumentException or KeyNotFoundException or InvalidOperationException)
                        {
                            response=new ControlResponse(false,Error:ex.Message);
                        }
                        break;
                    case ControlCommands.RemoveLocalAccount:
                        try
                        {
                            var removal=ParsePayload<RemoveManagedAccountRequest>(request.Payload);
                            await _store.EnsureCanRemoveManagedAccountAsync(removal,ct);
                            // Run the only irreversible operation first: delete
                            // this linked device's local Signal data, not its
                            // server registration or the user's task history.
                            await _link.RemoveLocalAccountAsync(removal.Account,ct);
                            response=new ControlResponse(true,
                                Data:await _store.FinishRemoveManagedAccountAsync(removal,ct));
                        }
                        catch(Exception ex) when(ex is ArgumentException or KeyNotFoundException
                            or InvalidOperationException or HttpRequestException or TaskCanceledException)
                        {
                            response=new ControlResponse(false,Error:ex.Message);
                        }
                        break;
                    case ControlCommands.SetGroupArchive:
                        try
                        {
                            var archive=ParsePayload<GroupArchiveRequest>(request.Payload);
                            response=new ControlResponse(true,Data:await _store.SetGroupArchiveAsync(archive,ct));
                        }
                        catch(Exception ex) when(ex is ArgumentException or InvalidOperationException)
                        { response=new ControlResponse(false,Error:ex.Message); }
                        catch(Microsoft.Data.Sqlite.SqliteException)
                        { response=new ControlResponse(false,Error:"本机归档未能保存，请刷新群组后重试。"); }
                        break;
                    case ControlCommands.SetSelectedGroups:
                        try
                        {
                            var selection=ParsePayload<UpdateGroupSelection>(request.Payload);
                            response=new ControlResponse(true,
                                Data:await _store.SetSelectedGroupsAsync(selection,ct));
                        }
                        catch(ArgumentException ex)
                        {
                            response=new ControlResponse(false,Error:ex.Message);
                        }
                        break;
                    case ControlCommands.ScriptList:
                        response=new ControlResponse(true,Data:await _store.ListEditorScriptsAsync(ct));
                        break;
                    case ControlCommands.ScriptReorder:
                        try
                        {
                            var reorder=ParsePayload<ScriptReorderRequest>(request.Payload);
                            response=new ControlResponse(true,
                                Data:await _store.ReorderEditorScriptsAsync(reorder,ct));
                        }
                        catch(Exception ex) when(ex is ArgumentException or InvalidOperationException)
                        {
                            response=new ControlResponse(false,Error:ex.Message);
                        }
                        break;
                    case ControlCommands.ScriptVersions:
                        try
                        {
                            var input=ParsePayload<ScriptReadRequest>(request.Payload);
                            response=new ControlResponse(true,
                                Data:await _store.ListScriptVersionsAsync(input.ScriptId,ct));
                        }
                        catch(Exception ex) when(ex is ArgumentException or KeyNotFoundException)
                        {
                            response=new ControlResponse(false,Error:ex.Message);
                        }
                        break;
                    case ControlCommands.ScriptVersionRead:
                        try
                        {
                            var input=ParsePayload<ScriptVersionRequest>(request.Payload);
                            response=new ControlResponse(true,
                                Data:await _store.ReadScriptVersionAsync(input,ct));
                        }
                        catch(Exception ex) when(ex is ArgumentException or KeyNotFoundException or InvalidDataException)
                        {
                            response=new ControlResponse(false,Error:ex.Message);
                        }
                        break;
                    case ControlCommands.ScriptRead:
                        try
                        {
                            var read=ParsePayload<ScriptReadRequest>(request.Payload);
                            response=new ControlResponse(true,
                                Data:await _store.ReadEditorScriptAsync(read.ScriptId,ct));
                        }
                        catch(Exception ex) when(ex is ArgumentException or KeyNotFoundException)
                        {
                            response=new ControlResponse(false,Error:ex.Message);
                        }
                        break;
                    case ControlCommands.ScriptDelete:
                        try
                        {
                            var deletion=ParsePayload<ScriptDeleteRequest>(request.Payload);
                            response=new ControlResponse(true,
                                Data:await _store.DeleteEditorScriptAsync(deletion,ct));
                        }
                        catch(Exception ex) when(ex is ArgumentException or
                            InvalidOperationException or KeyNotFoundException)
                        {
                            response=new ControlResponse(false,Error:ex.Message);
                        }
                        break;
                    case ControlCommands.ScriptSave:
                        try
                        {
                            var save=ParsePayload<ScriptSaveRequest>(request.Payload);
                            response=new ControlResponse(true,
                                Data:await _store.SaveEditorScriptAsync(save,ct));
                        }
                        catch(Exception ex) when(ex is ArgumentException or InvalidOperationException)
                        {
                            response=new ControlResponse(false,Error:ex.Message);
                        }
                        break;
                    case ControlCommands.PauseJob:
                        if(request.Payload is not { } pausePayload ||
                            pausePayload.ValueKind!=JsonValueKind.Object)
                        {
                            response=new ControlResponse(false,Error:"缺少任务编号。");
                            break;
                        }
                        try
                        {
                            var pauseRequest=JsonSerializer.Deserialize<PauseJobRequest>(
                                pausePayload.GetRawText());
                            if(pauseRequest is null)
                                throw new ArgumentException("任务编号无效。");
                            response=new ControlResponse(true,
                                Data:await _store.PauseJobAsync(pauseRequest.JobId,ct));
                        }
                        catch(Exception ex) when(ex is ArgumentException or KeyNotFoundException)
                        {
                            response=new ControlResponse(false,Error:ex.Message);
                        }
                        break;
                    case ControlCommands.PrepareUpdate:
                        var readiness=await _store.GetUpdateReadinessAsync(ct);
                        if(readiness.CanUpdate)
                        {
                            _link.Cancel();
                            response=new ControlResponse(true,Data:readiness);
                            _=Task.Run(async()=>{
                                try
                                {
                                    await Task.Delay(350);
                                    _lifetime.StopApplication();
                                }
                                catch { }
                            });
                        }
                        else
                        {
                            response=new ControlResponse(true,Data:readiness);
                        }
                        break;
                    default:
                        response=new ControlResponse(false,Error:"unknown_command");
                        break;
                }

                using var outputTimeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
                outputTimeout.CancelAfter(TimeSpan.FromSeconds(15));
                await writer.WriteLineAsync(JsonSerializer.Serialize(response).AsMemory(),outputTimeout.Token);
            }
            catch(OperationCanceledException) when(ct.IsCancellationRequested){break;}
            catch{await Task.Delay(300,ct);}
        }
    }
}
