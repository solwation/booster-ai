namespace BoosterAI;

public sealed record VoiceChoice(string Id, string Name);

public sealed partial class MainViewModel
{
    public string VoicePushToTalkKey { get => _cfg.VoicePushToTalkKey; set { _cfg.VoicePushToTalkKey = value; Raise(); } }
    public IReadOnlyList<string> VoiceKeys { get; } = ["F8", "F9", "F10", "F11", "F12"];
    public bool VoiceAutoRewrite { get => _cfg.VoiceAutoRewrite; set { _cfg.VoiceAutoRewrite = value; Raise(); } }
    public bool VoiceAutoSubmit { get => _cfg.VoiceAutoSubmit; set { _cfg.VoiceAutoSubmit = value; Raise(); } }
    public IReadOnlyList<string> VoiceAgents { get; } = ["claude", "codex"];
    public string VoiceRewriteAgent
    {
        get => _cfg.VoiceRewriteAgent;
        set { if (_cfg.VoiceRewriteAgent == value) return; _cfg.VoiceRewriteAgent = value; _cfg.VoiceRewriteAccount = ""; _cfg.VoiceRewriteModel = Catalog.StandardModel; Raise(); Raise(nameof(VoiceModels)); Raise(nameof(VoiceRewriteModel)); Raise(nameof(VoiceAccounts)); Raise(nameof(VoiceAccount)); }
    }
    public IReadOnlyList<string> VoiceModels => Catalog.ModelsFor(VoiceRewriteAgent);
    public string VoiceRewriteModel { get => _cfg.VoiceRewriteModel; set { _cfg.VoiceRewriteModel = value; Raise(); } }
    public IReadOnlyList<VoiceChoice> VoiceAccounts => new[] { new VoiceChoice("", DefaultAccountName(VoiceRewriteAgent)) }
        .Concat(AccountsFor(VoiceRewriteAgent).Select(a => new VoiceChoice(a.Id, a.Name))).ToList();
    public VoiceChoice? VoiceAccount { get => VoiceAccounts.FirstOrDefault(a => a.Id == _cfg.VoiceRewriteAccount); set { if (value is null) return; _cfg.VoiceRewriteAccount = value.Id; Raise(); } }
    private IReadOnlyList<VoiceChoice> _voiceDevices = [];
    public IReadOnlyList<VoiceChoice> VoiceDevices => _voiceDevices;
    public VoiceChoice? VoiceDevice { get => _voiceDevices.FirstOrDefault(d => d.Id == _cfg.VoiceInputDevice); set { if (value is null) return; _cfg.VoiceInputDevice = value.Id; Raise(); Raise(nameof(VoiceDeviceError)); } }
    public string VoiceDeviceError => _cfg.VoiceInputDevice.Length > 0 && !_voiceDevices.Any(d => d.Id == _cfg.VoiceInputDevice && d.Id != MissingDeviceId)
        ? Loc.Get("voice.error.deviceMissing") : "";
    private string? MissingDeviceId;
    private bool _voicePreparing;
    public bool VoicePreparing { get => _voicePreparing; private set { Set(ref _voicePreparing, value); Raise(nameof(CanPrepareVoice)); } }
    public bool CanPrepareVoice => !VoicePreparing;
    private string _voicePreparation = "";
    public string VoicePreparation { get => _voicePreparation; private set => Set(ref _voicePreparation, value); }
    public void RefreshVoiceDevices()
    {
        try
        {
            _voiceDevices = VoiceServices.Runtime?.GetInputDevices().Select(d => new VoiceChoice(d.Id, d.Name)).ToList() ?? [];
            MissingDeviceId = null;
            if (_cfg.VoiceInputDevice.Length > 0 && !_voiceDevices.Any(d => d.Id == _cfg.VoiceInputDevice))
            {
                MissingDeviceId = _cfg.VoiceInputDevice;
                _voiceDevices = _voiceDevices.Append(new VoiceChoice(MissingDeviceId, Loc.Get("voice.device.missing"))).ToList();
            }
            // Choosing a default here would silently replace a saved microphone. The empty choice remains explicit.
            _voiceDevices = new[] { new VoiceChoice("", Loc.Get("voice.device.default")) }.Concat(_voiceDevices).ToList();
            VoicePreparation = Loc.Get(VoiceServices.Runtime?.IsPrepared == true ? "voice.prepare.ready" : "voice.error.prepare");
        }
        catch { VoicePreparation = Loc.Get("voice.error.capture"); }
        Raise(nameof(VoiceDevices)); Raise(nameof(VoiceDevice)); Raise(nameof(VoiceDeviceError));
    }
    public async Task PrepareVoiceAsync(CancellationToken cancellation)
    {
        if (VoicePreparing) return;
        if (VoiceServices.Runtime is not { } runtime) { VoicePreparation = Loc.Get("voice.error.prepare"); return; }
        VoicePreparing = true;
        try
        {
            await runtime.PrepareAsync(WslDistro, new Progress<string>(text => VoicePreparation = text), cancellation);
            VoicePreparation = Loc.Get("voice.prepare.ready");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex) { VoicePreparation = ex.Message; }
        finally { VoicePreparing = false; }
    }
    internal VoicePromptOptions VoiceOptions => new(_cfg.VoiceInputDevice, WslDistro, VoiceAutoRewrite, VoiceAutoSubmit,
        VoiceRewriteAgent, VoiceRewriteModel, AccountDirectory(VoiceRewriteAgent, _cfg.VoiceRewriteAccount) ?? "");
}

public sealed partial class MainViewModel
{
    internal VoiceRecipient? VoiceRecipientFor(TabViewModel row)
    {
        if (!row.IsRunning || row.IsClosing || row.Restarting || row.Session is not { } session || row.TrackId is not { } id) return null;
        var cliStart = row.CliStartAt;
        var stream = session.Mirror(id)?.ReadHeader()?.Stream;
        bool Valid()
        {
            if (!Tabs.Contains(row) || !row.IsRunning || IsClosingAll || row.IsClosing || row.Restarting || row.Session != session || row.TrackId != id || row.CliStartAt != cliStart) return false;
            try { return stream is not null && session.Mirror(id)?.ReadHeader()?.Stream == stream && session.ReadLog(id) is { MirrorProtocol: TabMirror.Protocol, CliExit: null, Exited: false } log && log.CliStartAt == cliStart; }
            catch { return false; }
        }
        async Task<bool> Send(string text, CancellationToken cancellation)
        {
            if (cancellation.IsCancellationRequested || !Valid()) return false;
            using var model = TerminalViewModel.For(row);
            model.Poll();
            if (!model.IsLive || !Valid() || session.Mirror(id) is not { } mirror || stream is null) return false;
            mirror.BindInputToStream(stream);
            try
            {
                if (!Valid() || !mirror.Paste(text, model.Emulator.BracketedPaste)) return false;
                await Task.Delay(ContextCommand.EnterDelay, cancellation);
                return Valid() && mirror.SendText("\r");
            }
            finally { if (cancellation.IsCancellationRequested || !Valid()) mirror.CancelPending(); }
        }
        var index = Tabs.IndexOf(row) + 1;
        var name = row.Parent is { } parent ? $"{parent.Name} › {row.Name}" : row.Name;
        return new($"{index}. {name} · {Loc.Display("llm", row.Llm)}", Valid, Send);
    }
}
