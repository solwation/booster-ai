namespace BoosterAI;

public sealed record VoiceChoice(string Id, string Name);

/// <summary>One selectable local Swedish KB-Whisper model option in Settings → Voice (#605).</summary>
public sealed class VoiceSpeechModelOption : Observable
{
    private readonly Action<string> _select;
    private bool _isSelected, _canSelect, _isLocallyAvailable;
    private string _title = "", _description = "", _availabilityText = "", _sizeDetail = "";

    internal VoiceSpeechModelOption(string id, Action<string> select)
    {
        Id = id;
        _select = select;
    }

    public string Id { get; }
    public string Title => _title;
    public string Description => _description;
    public string AvailabilityText => _availabilityText;
    public string SizeDetail => _sizeDetail;
    public bool IsLocallyAvailable => _isLocallyAvailable;
    public bool CanSelect => _canSelect;
    public string AccessibleName => $"{Title} {AvailabilityText}";
    public bool IsSelected
    {
        get => _isSelected;
        set { if (value) _select(Id); }
    }

    internal void Update(bool selected, bool canSelect, VoiceModelStatus status)
    {
        var spec = VoiceSpeechModels.Find(Id);
        var title = Loc.Get($"voice.model.choice.{Id}.title");
        var description = Loc.Get($"voice.model.choice.{Id}.desc");
        var remaining = VoiceSpeechModels.FormatApproxSize(status.RemainingModelBytes);
        string availability;
        string sizeDetail;
        if (status.IsPrepared)
        {
            availability = Loc.Get("voice.model.status.local");
            sizeDetail = Loc.Format("voice.model.size.local", spec.ApproxDownloadMb);
        }
        else if (status.NeedsModelDownload)
        {
            availability = Loc.Format("voice.model.status.download", remaining);
            sizeDetail = Loc.Format(status.DependenciesReady ? "voice.model.size.download" : "voice.model.size.downloadDeps",
                spec.ApproxDownloadMb, remaining);
        }
        else
        {
            availability = Loc.Get("voice.model.status.verify");
            sizeDetail = Loc.Format("voice.model.size.verify", spec.ApproxDownloadMb);
        }

        var changed = false;
        if (Set(ref _isSelected, selected, nameof(IsSelected))) changed = true;
        if (Set(ref _canSelect, canSelect, nameof(CanSelect))) changed = true;
        if (Set(ref _isLocallyAvailable, status.IsPrepared, nameof(IsLocallyAvailable))) changed = true;
        if (Set(ref _title, title, nameof(Title))) changed = true;
        if (Set(ref _description, description, nameof(Description))) changed = true;
        if (Set(ref _availabilityText, availability, nameof(AvailabilityText))) changed = true;
        if (Set(ref _sizeDetail, sizeDetail, nameof(SizeDetail))) changed = true;
        if (changed) Raise(nameof(AccessibleName));
    }
}

public sealed partial class MainViewModel
{
    public string VoicePushToTalkKey { get => _cfg.VoicePushToTalkKey; set { if (!VoiceKeys.Contains(value)) return; _cfg.VoicePushToTalkKey = value; Raise(); } }
    public IReadOnlyList<string> VoiceKeys { get; } = ["F8", "F9", "F10", "F12"];
    public string VoiceSpeechModel
    {
        get => VoiceSpeechModels.Resolve(_cfg.VoiceSpeechModel, _cfg.VoiceSpeechModelChosen, id => GetVoiceModelStatus(id).IsPrepared);
        set
        {
            var next = VoiceSpeechModels.NormalizeChoice(value);
            // An explicit choice is stored even when it equals the resolved model, so later installs never change it (#611).
            if (next.Length == 0 || VoicePreparing || (_cfg.VoiceSpeechModelChosen && _cfg.VoiceSpeechModel == next)) return;
            _cfg.VoiceSpeechModel = next;
            _cfg.VoiceSpeechModelChosen = true;
            Raise();
            Raise(nameof(VoiceOffersSmall));
            RefreshVoiceModelStatuses(updateStatusText: true);
        }
    }
    /// <summary>An existing Base-only install without a choice keeps Base; Settings → Voice then mentions Small as an option (#611).</summary>
    public bool VoiceOffersSmall => !_cfg.VoiceSpeechModelChosen && VoiceSpeechModel == VoiceSpeechModels.BaseId;
    private IReadOnlyList<VoiceSpeechModelOption>? _voiceSpeechModelOptions;
    public IReadOnlyList<VoiceSpeechModelOption> VoiceSpeechModelOptions
    {
        get
        {
            if (_voiceSpeechModelOptions is null)
            {
                _voiceSpeechModelOptions = VoiceSpeechModels.All
                    .Select(spec => new VoiceSpeechModelOption(spec.Id, id => VoiceSpeechModel = id))
                    .ToList();
                RefreshVoiceModelStatuses(updateStatusText: false);
            }
            return _voiceSpeechModelOptions;
        }
    }
    public string VoicePrepareButtonText
    {
        get
        {
            var spec = VoiceSpeechModels.Find(VoiceSpeechModel);
            var status = GetVoiceModelStatus(spec.Id);
            return status.IsPrepared || !status.NeedsModelDownload
                ? Loc.Format("voice.prepare.verify", spec.ShortName)
                : Loc.Format("voice.prepare.download", spec.ShortName, VoiceSpeechModels.FormatApproxSize(status.RemainingModelBytes));
        }
    }
    public bool VoiceSelectedModelNeedsDownload => !GetVoiceModelStatus(VoiceSpeechModel).IsPrepared;
    public bool CanUseInstalledBase => !VoicePreparing && !_voicePreparationStopped
        && VoiceSpeechModel != VoiceSpeechModels.BaseId
        && GetVoiceModelStatus(VoiceSpeechModels.BaseId).IsPrepared;

    public void UseInstalledBaseVoiceModel()
    {
        if (CanUseInstalledBase) VoiceSpeechModel = VoiceSpeechModels.BaseId;
    }

    private static VoiceModelStatus GetVoiceModelStatus(string modelId)
    {
        var spec = VoiceSpeechModels.Find(modelId);
        return VoiceServices.Runtime?.GetModelStatus(spec.Id)
            ?? new VoiceModelStatus(spec.Id, false, false, spec.TotalBytes, spec.TotalBytes);
    }

    internal void RefreshVoiceModelStatuses(bool updateStatusText = false)
    {
        var selected = VoiceSpeechModel;
        var canSelect = !VoicePreparing && !_voicePreparationStopped;
        var baseStatus = GetVoiceModelStatus(VoiceSpeechModels.BaseId);
        VoiceModelStatus? selectedStatus = null;
        if (_voiceSpeechModelOptions is { } options)
        {
            foreach (var option in options)
            {
                var status = option.Id == VoiceSpeechModels.BaseId ? baseStatus : GetVoiceModelStatus(option.Id);
                if (option.Id == selected) selectedStatus = status;
                option.Update(option.Id == selected, canSelect, status);
            }
        }
        selectedStatus ??= selected == VoiceSpeechModels.BaseId ? baseStatus : GetVoiceModelStatus(selected);
        Raise(nameof(VoicePrepareButtonText));
        Raise(nameof(VoiceSelectedModelNeedsDownload));
        Raise(nameof(CanUseInstalledBase));
        Raise(nameof(VoiceOffersSmall));
        if (updateStatusText && !VoicePreparing)
        {
            var spec = VoiceSpeechModels.Find(selected);
            if (selectedStatus.IsPrepared)
                VoicePreparation = Loc.Format("voice.model.status.ready", spec.DisplayName);
            else if (selectedStatus.NeedsModelDownload)
            {
                var remaining = VoiceSpeechModels.FormatApproxSize(selectedStatus.RemainingModelBytes);
                VoicePreparation = spec.Id != VoiceSpeechModels.BaseId && baseStatus.IsPrepared
                    ? Loc.Format("voice.model.status.needsDownloadWithBase", spec.DisplayName, remaining)
                    : Loc.Format("voice.model.status.needsDownload", spec.DisplayName, remaining);
            }
            else
                VoicePreparation = Loc.Format("voice.model.status.needsVerify", spec.DisplayName);
        }
    }

    public bool VoiceKeepModelWarm
    {
        get => _cfg.VoiceKeepModelWarm;
        set { if (_cfg.VoiceKeepModelWarm == value) return; _cfg.VoiceKeepModelWarm = value; Raise(); }
    }
    private IVoiceRuntime? _voiceWarmupRuntime;
    private Task? _voiceWarmupCleanup;
    internal Task StartVoiceWarmupAsync()
    {
        if (_voicePreparationStopped || !PlatformSupport.Voice) return Task.CompletedTask;
        if (_voiceWarmupRuntime is null)
        {
            _voiceWarmupRuntime = VoiceServices.Runtime;
            PropertyChanged += VoiceWarmupPropertyChanged;
        }
        return RefreshVoiceWarmupAsync();
    }
    private void VoiceWarmupPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(WslDistro) or nameof(VoiceKeepModelWarm) or nameof(VoiceSpeechModel)) _ = RefreshVoiceWarmupAsync();
    }
    private async Task RefreshVoiceWarmupAsync()
    {
        if (_voicePreparationStopped || _voiceWarmupRuntime is not { } runtime) return;
        try { await runtime.ConfigureWarmupAsync(WslDistro, VoiceKeepModelWarm, VoiceSpeechModel); }
        catch { /* Optional early warmup is retried by the next recording, using its normal error UI. */ }
    }
    public bool VoiceAutoRewrite { get => _cfg.VoiceAutoRewrite; set { _cfg.VoiceAutoRewrite = value; Raise(); } }
    public bool VoiceRewriteContext { get => _cfg.VoiceRewriteContext; set { _cfg.VoiceRewriteContext = value; Raise(); } }
    public bool VoiceRewriteQuestions { get => _cfg.VoiceRewriteQuestions; set { _cfg.VoiceRewriteQuestions = value; Raise(); } }
    public bool VoiceAutoSubmit { get => _cfg.VoiceAutoSubmit; set { _cfg.VoiceAutoSubmit = value; Raise(); } }
    public int VoiceAutoSubmitSeconds { get => _cfg.VoiceAutoSubmitSeconds; set { _cfg.VoiceAutoSubmitSeconds = value; Raise(); } }
    public IReadOnlyList<string> VoiceAgents { get; } = ["claude", "codex"];
    public string VoiceRewriteAgent
    {
        get => _cfg.VoiceRewriteAgent;
        set { if (!VoiceAgents.Contains(value) || _cfg.VoiceRewriteAgent == value) return; _cfg.VoiceRewriteAgent = value; _cfg.VoiceRewriteAccount = ""; _cfg.VoiceRewriteModel = Catalog.StandardModel; Raise(); Raise(nameof(VoiceModels)); Raise(nameof(VoiceRewriteModel)); Raise(nameof(VoiceAccounts)); Raise(nameof(VoiceAccount)); }
    }
    public IReadOnlyList<string> VoiceModels => Catalog.ModelsFor(VoiceRewriteAgent);
    public string VoiceRewriteModel { get => _cfg.VoiceRewriteModel; set { if (string.IsNullOrEmpty(value)) return; _cfg.VoiceRewriteModel = value; Raise(); } }
    public IReadOnlyList<VoiceChoice> VoiceAccounts
    {
        get
        {
            var choices = new[] { new VoiceChoice("", DefaultAccountName(VoiceRewriteAgent)) }.Concat(AccountsFor(VoiceRewriteAgent).Select(a => new VoiceChoice(a.Id, a.Name))).ToList();
            if (!choices.Any(a => a.Id == _cfg.VoiceRewriteAccount)) choices.Add(new(_cfg.VoiceRewriteAccount, Loc.Get("voice.account.missing")));
            return choices;
        }
    }
    public VoiceChoice? VoiceAccount { get => VoiceAccounts.FirstOrDefault(a => a.Id == _cfg.VoiceRewriteAccount); set { if (value is null) return; _cfg.VoiceRewriteAccount = value.Id; Raise(); } }
    private IReadOnlyList<VoiceChoice> _voiceDevices = [];
    public IReadOnlyList<VoiceChoice> VoiceDevices => _voiceDevices;
    public VoiceChoice? VoiceDevice { get => _voiceDevices.FirstOrDefault(d => d.Id == _cfg.VoiceInputDevice); set { if (value is null) return; _cfg.VoiceInputDevice = value.Id; Raise(); Raise(nameof(VoiceDeviceError)); } }
    public string VoiceDeviceError => _cfg.VoiceInputDevice.Length > 0 && !_voiceDevices.Any(d => d.Id == _cfg.VoiceInputDevice && d.Id != MissingDeviceId)
        ? Loc.Get("voice.error.deviceMissing") : "";
    private string? MissingDeviceId;
    private bool _voicePreparing;
    public bool VoicePreparing { get => _voicePreparing; private set { Set(ref _voicePreparing, value); Raise(nameof(CanPrepareVoice)); Raise(nameof(CanCancelVoicePreparation)); Raise(nameof(VoicePreparationIndeterminate)); RefreshVoiceModelStatuses(updateStatusText: false); } }
    public bool CanPrepareVoice => !VoicePreparing && !_voicePreparationStopped;
    private string _voicePreparation = "";
    public string VoicePreparation { get => _voicePreparation; private set => Set(ref _voicePreparation, value); }
    private VoicePreparationProgress? _voiceProgress;
    private CancellationTokenSource? _voicePreparationCancel;
    private Task _voicePreparationTask = Task.CompletedTask;
    private bool _voicePreparationStopped;
    private int _voicePreparationGeneration;
    public double VoicePreparationPercent => _voiceProgress?.Percent ?? 0;
    // #625: indeterminate only while the bar shows; Avalonia keeps animating a hidden indeterminate bar and redraws the window.
    public bool VoicePreparationIndeterminate => VoicePreparing && (_voiceProgress?.IsIndeterminate ?? true);
    public string VoicePreparationDetail => _voiceProgress?.DetailText ?? "";
    public bool HasVoicePreparationDetail => VoicePreparationDetail.Length > 0;
    public bool CanCancelVoicePreparation => VoicePreparing && _voicePreparationCancel?.IsCancellationRequested == false;
    internal Task VoicePreparationTask => _voicePreparationTask;
    private int _voiceDeviceRequest;
    public async Task RefreshVoiceDevicesAsync(CancellationToken cancellation = default)
    {
        var request = ++_voiceDeviceRequest;
        try
        {
            var runtime = VoiceServices.Runtime;
            var devices = await Task.Run(() => runtime?.GetInputDevices().Select(d => new VoiceChoice(d.Id, d.Name)).ToList() ?? [], cancellation);
            if (cancellation.IsCancellationRequested || request != _voiceDeviceRequest) return;
            _voiceDevices = devices;
            MissingDeviceId = null;
            if (_cfg.VoiceInputDevice.Length > 0 && !_voiceDevices.Any(d => d.Id == _cfg.VoiceInputDevice))
            {
                MissingDeviceId = _cfg.VoiceInputDevice;
                _voiceDevices = _voiceDevices.Append(new VoiceChoice(MissingDeviceId, Loc.Get("voice.device.missing"))).ToList();
            }
            // No implicit OS-default mapping: recording requires an explicitly selected stable device ID.
            _voiceDevices = new[] { new VoiceChoice("", Loc.Get("voice.device.default")) }.Concat(_voiceDevices).ToList();
            RefreshVoiceModelStatuses(updateStatusText: !VoicePreparing && string.IsNullOrEmpty(VoicePreparation));
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return; }
        catch { if (cancellation.IsCancellationRequested || request != _voiceDeviceRequest) return; if (!VoicePreparing && string.IsNullOrEmpty(VoicePreparation)) VoicePreparation = Loc.Get("voice.error.capture"); }
        Raise(nameof(VoiceDevices)); Raise(nameof(VoiceDevice)); Raise(nameof(VoiceDeviceError));
    }
    public Task PrepareVoiceAsync(CancellationToken cancellation = default)
    {
        if (VoicePreparing || _voicePreparationStopped) return _voicePreparationTask;
        if (VoiceServices.Runtime is not { } runtime) { VoicePreparation = Loc.Get("voice.error.prepare"); return Task.CompletedTask; }
        _voicePreparationCancel = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        // Approving a download is an explicit choice of that model (#611).
        if (!_cfg.VoiceSpeechModelChosen) { _cfg.VoiceSpeechModel = VoiceSpeechModel; _cfg.VoiceSpeechModelChosen = true; }
        var generation = ++_voicePreparationGeneration;
        VoicePreparing = true;
        ApplyVoicePreparationProgress(new(VoicePreparationStage.Checking));
        return _voicePreparationTask = RunVoicePreparationAsync(runtime, WslDistro, VoiceSpeechModel, _voicePreparationCancel, generation);
    }
    private async Task RunVoicePreparationAsync(IVoiceRuntime runtime, string distro, string modelId, CancellationTokenSource cancel, int generation)
    {
        try
        {
            var progress = new Progress<VoicePreparationProgress>(value =>
            {
                if (generation == _voicePreparationGeneration && VoicePreparing && !cancel.IsCancellationRequested)
                    ApplyVoicePreparationProgress(value);
            });
            await runtime.PrepareDetailedAsync(distro, modelId, progress, cancel.Token);
            cancel.Token.ThrowIfCancellationRequested();
            ApplyVoicePreparationProgress(new(VoicePreparationStage.Ready));
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            _voiceProgress = null; VoicePreparation = Loc.Get("voice.prepare.cancelled");
        }
        catch (Exception ex) { _voiceProgress = null; VoicePreparation = ex.Message; }
        finally
        {
            _voicePreparationCancel = null;
            VoicePreparing = false;
            Raise(nameof(VoicePreparationPercent)); Raise(nameof(VoicePreparationIndeterminate)); Raise(nameof(VoicePreparationDetail)); Raise(nameof(HasVoicePreparationDetail));
            cancel.Dispose();
        }
    }
    internal void ApplyVoicePreparationProgress(VoicePreparationProgress value)
    {
        _voiceProgress = value; VoicePreparation = value.StatusText;
        Raise(nameof(VoicePreparationPercent)); Raise(nameof(VoicePreparationIndeterminate)); Raise(nameof(VoicePreparationDetail)); Raise(nameof(HasVoicePreparationDetail));
    }
    public void CancelVoicePreparation()
    {
        if (!CanCancelVoicePreparation) return;
        VoicePreparation = Loc.Get("voice.prepare.cancelling");
        _voicePreparationCancel!.Cancel();
        Raise(nameof(CanCancelVoicePreparation));
    }
    private void CancelVoicePreparationForDisposal()
    {
        _voicePreparationStopped = true;
        PropertyChanged -= VoiceWarmupPropertyChanged;
        CancelVoicePreparation();
        _voiceWarmupCleanup ??= _voiceWarmupRuntime?.StopWarmupAsync() ?? Task.CompletedTask;
    }
    internal async Task StopVoicePreparationAsync()
    {
        CancelVoicePreparationForDisposal();
        await _voicePreparationTask;
        await _voiceWarmupCleanup!;
        Raise(nameof(CanPrepareVoice));
    }
    internal VoicePromptOptions VoiceOptions => new(_cfg.VoiceInputDevice, WslDistro, VoiceAutoRewrite, VoiceAutoSubmit,
        VoiceRewriteAgent, VoiceRewriteModel, AccountDirectory(VoiceRewriteAgent, _cfg.VoiceRewriteAccount) ?? "",
        string.IsNullOrEmpty(_cfg.VoiceRewriteAccount) || !string.IsNullOrWhiteSpace(AccountDirectory(VoiceRewriteAgent, _cfg.VoiceRewriteAccount)), VoiceAutoSubmitSeconds,
        VoiceRewriteContext, VoiceRewriteQuestions, VoiceKeys.Contains(VoicePushToTalkKey) ? VoicePushToTalkKey : VoiceKeys[0], VoiceSpeechModel);
}

public sealed partial class MainViewModel
{
    internal VoiceRecipient? VoiceRecipientFor(TabViewModel row)
    {
        if (row.Llm == Catalog.ShellOnly || StartCommands.RunsOnce(row.LaunchedAs) || !row.IsRunning || row.IsClosing || row.Restarting || row.Session is not { } session || row.TrackId is not { } id) return null;
        var cliStart = row.CliStartAt;
        var logPath = Path.Combine(session.Directory, id + ".log");
        var screenPath = Path.Combine(session.Directory, TabMirror.ScreenFile(id));
        string? ReadStream() { using var snapshot = session.Mirror(id); return snapshot?.ReadHeader()?.Stream; }
        string? stream = null;
        for (var attempt = 0; attempt < 3 && stream is null; attempt++)
        {
            stream = ReadStream();
            if (stream is null && attempt < 2 && File.Exists(screenPath)) Thread.Sleep(5);
        }
        DateTime? transientSince = null;
        bool TransientReadFailure(string path)
        {
            if (!File.Exists(path)) { transientSince = null; return false; }
            var now = DateTime.UtcNow;
            transientSince ??= now;
            return now - transientSince.Value < TimeSpan.FromMilliseconds(500);
        }
        bool Valid()
        {
            if (!Tabs.Contains(row) || !row.IsRunning || IsClosingAll || row.IsClosing || row.Restarting || row.Session != session || row.TrackId != id || row.CliStartAt != cliStart || stream is null) return false;
            try
            {
                var (mirror, log) = session.ReadMirror(id);
                using (mirror)
                {
                    if (log is null) return TransientReadFailure(logPath);
                    if (log is not { MirrorProtocol: TabMirror.Protocol, CliExit: null, Exited: false } || log.CliStartAt != cliStart) return false;
                    var header = mirror?.ReadHeader();
                    if (header is null) return TransientReadFailure(screenPath);
                    transientSince = null;
                    return header.Stream == stream;
                }
            }
            catch { return false; }
        }
        async Task<bool> Send(string text, CancellationToken cancellation)
        {
            if (cancellation.IsCancellationRequested || !Valid() || stream is null) return false;
            using var mirror = session.Mirror(id);
            if (mirror is null) return false;
            mirror.BindInputToStream(stream);
            using var model = new TerminalViewModel(row, () => mirror);
            var until = DateTime.UtcNow + TerminalViewModel.RedrawWait + TimeSpan.FromSeconds(1);
            // A late attachment may need one redraw before the emulator knows the CLI's bracketed-paste mode.
            do
            {
                if (!Valid()) return false;
                model.Poll();
                if (model.IsLive && !model.Behind) break;
                await Task.Delay(40, cancellation);
            } while (DateTime.UtcNow < until);
            if (!model.IsLive || model.Behind || !Valid()) return false;
            async Task<bool> Flush()
            {
                var deadline = DateTime.UtcNow.AddSeconds(2);
                while (Valid() && !cancellation.IsCancellationRequested)
                {
                    if (mirror.Flush()) return true;
                    if (DateTime.UtcNow >= deadline) break;
                    await Task.Delay(20, cancellation);
                }
                return false;
            }
            try
            {
                if (!Valid() || !mirror.Paste(text, model.Emulator.BracketedPaste) || !await Flush()) return false;
                await Task.Delay(ContextCommand.EnterDelay, cancellation);
                return Valid() && mirror.SendText("\r") && await Flush();
            }
            finally { mirror.CancelPending(); }
        }
        var index = Tabs.IndexOf(row) + 1;
        var name = row.Parent is { } parent ? $"{parent.Name} › {row.Name}" : row.Name;
        // Display the actual running agent/model, even if a different choice is queued on the row.
        var agent = row.LaunchedAs?.Llm ?? row.Llm;
        var model = row.LaunchedAs?.Model ?? row.Model;
        // Read-only and off the UI thread: the dialog checks Valid() before it asks, and waits for it only briefly (#567).
        var about = new VoiceContextTab(name, row.Directory, agent, model);
        Task<string?> Context(CancellationToken cancellation) => Task.Run(() =>
        {
            using var mirror = session.Mirror(id);
            return VoiceContext.Build(about, mirror, () => session.ReadChannel(id), cancellation);
        }, cancellation);
        return new($"{index}. {name}", Valid, Send, agent, model, (row.Parent ?? row).Color, Context);
    }
}
