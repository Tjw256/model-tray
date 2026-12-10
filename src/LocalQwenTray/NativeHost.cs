using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
namespace LocalQwenTray;
internal record CommandResult(int ExitCode, string Output, string Error);
internal interface ICommandRunner { Task<CommandResult> Run(string file, string[] args, TimeSpan timeout, CancellationToken ct); }
internal record NativeIdentity(int Pid, long StartTimeUtcTicks, string Executable, int ContextTokens, int BudgetMiB, string? Variant = null, int Slots = 1, string? Profile = null, JsonElement? Fingerprint = null);
internal sealed class NativeHost(AppConfig config, ICommandRunner commands, HttpClient http, string? stateDirectory = null) : IQwenHost
{
    readonly string key = config.ApiKey;
    public string? SelectedProfile { get; set; }
    public string? OwnedProfile => ReadIdentity() is { } id && OwnedNativeProcess.Matches(id.Pid,id.StartTimeUtcTicks,ServerFor(id.Profile)) ? id.Profile : null;
    ModelProfile? Profile => SelectedProfile is null ? null : config.Profiles[SelectedProfile];
    int? codingContext;
    public int CodingContext => SelectedProfile is null && Loaded() is { } loaded ? loaded.Context : codingContext ?? Choice.Context;
    public async Task<object> Fingerprint(string name, CancellationToken ct)
    {
        if (ReadIdentity() is { } id && OwnedNativeProcess.Matches(id.Pid,id.StartTimeUtcTicks,ServerFor(id.Profile)) && id.Profile == name && id.Fingerprint is { } fingerprint) return fingerprint;
        return await ProfileFingerprint.Read(name, config.Profiles[name], ServerFor(name), LogPath, ct);
    }
    public string Executable => ServerFor(SelectedProfile);
    // A profile may bring its own llama.cpp build. Ownership is always checked against the build the recorded
    // process was launched for, so a pending switch to another profile never orphans or mis-adopts it.
    string ServerFor(string? profile) => profile is not null && config.Profiles.TryGetValue(profile, out var p) ? p.Server(config.LlamaServer) : Path.GetFullPath(config.LlamaServer);
    public LaunchChoice Choice { get; set; } = LaunchChoice.Default;
    // Called with the allocated context after each verified load (the tray keeps OpenCode's limit in step).
    public Action<int>? ContextLoaded { get; set; }
    public EngineShape? Loaded() => ReadIdentity() is { } id && Valid(id) ? new(id.Variant ?? Policy.DefaultVariant, id.ContextTokens, Math.Max(1, id.Slots)) : null;
    string StateDirectory => stateDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"LocalQwen");
    public string StatePath => Path.Combine(StateDirectory,"native-process.json");
    public string LogPath => Path.Combine(StateDirectory,"native-engine.log");
    // Optional custom chat template; without one the template embedded in the GGUF is used.
    public string? ChatTemplatePath => string.IsNullOrWhiteSpace(config.ChatTemplate) ? null : Path.GetFullPath(config.ChatTemplate);
    // Speculative decoding (all lossless; the model verifies every drafted token):
    //  - draft-mtp: Qwen3.8's built-in multi-token-prediction head drafts 5 tokens (5 measured fastest).
    //  - ngram-mod: drafts long runs copied from the context (file edits, echoed tool output): 174 -> 365-385 tok/s.
    //  - probabilistic drafts + rejection sampling match sampled (temperature > 0) output: +6-14% on thinking/answers.
    //  Measured 2026-10-09 at 48K context on an RTX 5090 (b11517).
    public static string[] BuildArguments(string model, string? projector, int context, string log, string? chatTemplate, int slots = 1) => ["-m",model,..(projector is null ? Array.Empty<string>() : ["--mmproj",projector]),"-ngl","999","--fit","off","--load-mode","none","-c",context.ToString(),"-np",slots.ToString(),..(slots > 1 ? new[]{"--kv-unified"} : Array.Empty<string>()),"-t","4","-tb","4","-b","512","-ub","512","-fa","on","-ctk","q4_0","-ctv","q4_0","--spec-type","draft-mtp,ngram-mod","--spec-draft-sampling","probabilistic","--no-host","--spec-draft-n-max","5","--spec-draft-ngl","999","--spec-draft-threads","4","--spec-draft-threads-batch","4","--ctx-checkpoints","4","--cache-ram","8192","-lv","4","--override-tensor","token_embd.weight=CUDA0","--host","127.0.0.1","--port",Policy.BackendPort.ToString(),"--alias",Policy.Model,"--jinja",..(chatTemplate is null ? Array.Empty<string>() : ["--chat-template-file",chatTemplate]),"--log-colors","off","--log-file",log,"--slot-save-path",System.IO.Path.Combine(System.IO.Path.GetDirectoryName(log)!,"sessions")];
    public static void ConfigureEnvironment(ProcessStartInfo info,string apiKey)
    {
        foreach(var name in info.Environment.Keys.Where(x=>x.StartsWith("LLAMA_",StringComparison.OrdinalIgnoreCase)).ToArray()) info.Environment.Remove(name);
        info.Environment["LLAMA_API_KEY"]=apiKey;
        // CUDA graphs stay ON: disabling them cost ~28% decode speed (174 -> 125 tok/s, isolated A/B
        // 2026-10-06) and did not stop the sustained-load GPU faults, which also occurred with graphs on.
        info.Environment.Remove("GGML_CUDA_DISABLE_GRAPHS");
    }
    static async Task<string> ReadLiveLog(string path,CancellationToken ct)
    {
        using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
        using var reader=new StreamReader(stream);
        return await reader.ReadToEndAsync(ct);
    }
    public static void ValidateResidency(string log) => ValidateProfileResidency(log, true);
    // hostWeightsMiB: model weights a profile declares in host memory (ModelProfile.HostWeightsMiB); any more fails.
    // A profile with its own MTP head file (DraftModel) logs "loading draft model '<file>'" and loads that file as a second
    // model, all of whose layers must be offloaded too; the built-in head logs the draft context against the target model.
    internal static void ValidateProfileResidency(string log, bool mtp, int hostWeightsMiB = 0, string? draftModel = null)
    {
        // The vision projector loads after the language model's context is created and logs its own buffers;
        // the CPU-weights check applies to the language-model load section only.
        int contextStart=log.IndexOf("llama_context:",StringComparison.Ordinal);
        string modelSection=contextStart>=0 ? log[..contextStart] : log;
        if(!Regex.IsMatch(log,@"offloaded (\d+)/\1 layers to GPU") || !log.Contains("CUDA0 model buffer size") || HostWeights(modelSection) > hostWeightsMiB || Regex.Matches(log,@"CUDA0 KV buffer size").Count < (mtp ? 2 : 1) || Regex.IsMatch(log,@"(?:CPU\w*|CUDA_Host)\s+KV buffer size") || mtp && (!log.Contains(draftModel is null ? "creating MTP draft context against the target model" : $"loading draft model '{draftModel}'") || !log.Contains("adding speculative implementation 'draft-mtp'"))
            || draftModel is not null && Regex.Matches(log,@"offloaded (\d+)/\1 layers to GPU").Count < 2) throw new InvalidOperationException("Native GPU-only residency verification failed; CPU model weights or missing main/draft GPU KV evidence");
    }
    // Sum of the host (CPU or pinned) model buffers; a line without a readable size counts as unlimited, so it fails.
    static double HostWeights(string modelSection) =>
        Regex.Matches(modelSection,@"(?m)(?:CPU\w*|CUDA_Host)\s+model buffer size\s*=\s*([\d.]+)?").Sum(m => m.Groups[1].Success && double.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var mib) ? mib : double.PositiveInfinity);
    public async Task VerifyResidency(ProbeResult probe,CancellationToken ct)
    {
        var identity=ReadIdentity();
        if(identity is null || !Valid(identity)) throw new InvalidOperationException("Native ownership lost before residency verification");
        if(probe.Detail!=$"context {identity.ContextTokens} tokens") throw new InvalidOperationException("Allocated context differs from requested native budget");
        ValidateProfileResidency(await ReadLiveLog(LogPath,ct), Profile is null || Profile.Arguments.Any(a => a.Split(',').Contains("draft-mtp")), Profile?.HostWeightsMiB ?? 0, Profile?.DraftModel);
        // A memory-mapped load leaves every page it read in the server's working set, 23 GB for Qwen4, though the GPU
        // holds all but the host weights. Trimming it once hands those pages back to the file cache, and the host
        // weights come back as requests read them (12.8 GB at most on two slots).
        if (Profile is { HostWeightsMiB: > 0 })
        {
            using var process = Process.GetProcessById(identity.Pid);
            if (OwnedNativeProcess.MatchesHandle(process, identity.StartTimeUtcTicks, ServerFor(identity.Profile))) EmptyWorkingSet(process.Handle);
        }
    }
    [System.Runtime.InteropServices.DllImport("psapi.dll")] static extern bool EmptyWorkingSet(IntPtr process);
    public async Task<IDisposable> AcquireLease(CancellationToken ct)
    {
        Directory.CreateDirectory(StateDirectory);
        while(true)
        {
            ct.ThrowIfCancellationRequested();
            try {return new FileStream(Path.Combine(StateDirectory,"native-lifecycle.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);}
            catch(IOException) {await Task.Delay(100,ct);}
        }
    }
    void Ensure(CommandResult result)
    {
        if(result.ExitCode!=0) throw new InvalidOperationException($"Command failed (exit {result.ExitCode}): "+Secrets.Redact(result.Error+" "+result.Output,key));
    }
    NativeIdentity? ReadIdentity()
    {
        if(!File.Exists(StatePath)) return null;
        try {return JsonSerializer.Deserialize<NativeIdentity>(File.ReadAllText(StatePath));}
        catch(JsonException) {return null;}
    }
    // Polling establishes liveness only. Launch and termination still require the complete
    // PID + creation-time + executable identity, so a reused PID can never be terminated.
    bool Valid(NativeIdentity identity) => string.Equals(Path.GetFullPath(identity.Executable),ServerFor(identity.Profile),StringComparison.OrdinalIgnoreCase) && OwnedNativeProcess.Exists(identity.Pid);
    public Task<EngineState> Inspect(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var identity=ReadIdentity();
        return Task.FromResult(identity is null ? new EngineState(false,false,0) : new EngineState(true,Valid(identity),0));
    }
    public async Task<GpuMemory> FreeVram(CancellationToken ct)
    {
        var result=await commands.Run("nvidia-smi",["--query-gpu=memory.free,memory.total","--format=csv,noheader,nounits","--id=0"],TimeSpan.FromSeconds(15),ct);
        Ensure(result); var fields=result.Output.Trim().Split(',');
        if(fields.Length!=2 || !int.TryParse(fields[0].Trim(),out int free) || !int.TryParse(fields[1].Trim(),out int total)) throw new InvalidOperationException("Cannot parse NVIDIA GPU 0 free/total memory");
        return new(free,total);
    }
    async Task<bool> Listening(CancellationToken ct)
    {
        using var client=new TcpClient();
        try {await client.ConnectAsync("127.0.0.1",Policy.BackendPort,ct);return true;}
        catch(SocketException){return false;}
    }
    // VRAM needs are measured on the reference quant; others differ by roughly their weights-file size.
    static int WeightSaving(long modelBytes)=>Policy.ReferenceWeightsMiB-(int)(modelBytes/(1024*1024));
    public async Task<bool> Fits(CancellationToken ct)
    {
        if (Profile is { } profile) return (await FreeVram(ct)).FreeMiB >= profile.RequiredFreeMiB;
        if(OllamaModels.Find(Choice.Variant) is not { } files) return true;   // let the load itself report the missing model
        try { Policy.ChooseLaunch(Policy.Budget(await FreeVram(ct)),Choice.Context,Choice.Slots,WeightSaving(files.ModelBytes)); return true; }
        catch(InsufficientVramException) { return false; }
    }
    public async Task LaunchNative(GpuMemory memory,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if((await Inspect(ct)).Running) throw new InvalidOperationException("Owned process already exists; use Start to adopt it");
        if(await Listening(ct)) throw new InvalidOperationException($"Unowned listener on internal port {Policy.BackendPort}; no process was stopped");
        var choice=Choice;
        var profile = Profile;
        var files=profile is null ? OllamaModels.Find(choice.Variant)
            ?? throw new FileNotFoundException($"Model {choice.Variant} is not downloaded in Ollama; run: ollama pull {OllamaModels.Repository}:{choice.Variant}")
            : new ModelFiles(SelectedProfile!, Path.GetFullPath(profile.ModelFile), profile.Projector, new FileInfo(profile.ModelFile).Length);
        int saving=WeightSaving(files.ModelBytes);
        int budget=Policy.Budget(memory);
        var (context,slots)=profile is null ? Policy.ChooseLaunch(budget,choice.Context,choice.Slots,saving) : (profile.ContextTokens, profile.Slots);
        // More than the whole card can never fit, so that is an error to fix, not a shortage to wait out.
        if (profile is not null && profile.RequiredFreeMiB > memory.TotalMiB)
            throw new InvalidOperationException($"Profile {SelectedProfile} needs {profile.RequiredFreeMiB} MiB free VRAM, more than this GPU's {memory.TotalMiB} MiB");
        if (profile is not null && memory.FreeMiB < profile.RequiredFreeMiB)
            throw new InsufficientVramException(memory.FreeMiB, profile.RequiredFreeMiB, $"Profile {SelectedProfile} needs {profile.RequiredFreeMiB} MiB free VRAM; exact launch settings will not be reduced");
        if(!File.Exists(Executable)) throw new FileNotFoundException($"llama-server.exe not found at {Executable}; set LlamaServer in {AppConfig.PathIn(StateDirectory)}");
        var template = profile is null ? ChatTemplatePath : profile.ChatTemplate;
        if(template is not null && !File.Exists(template)) throw new FileNotFoundException($"Chat template not found at {template}; fix or clear ChatTemplate in config.json");
        Directory.CreateDirectory(StateDirectory);
        Directory.CreateDirectory(SessionDirectory);
        // Separate per-load engine log; credentials travel only through the child environment.
        if(File.Exists(LogPath))
        {
            var history = Path.Combine(StateDirectory,"engine-logs");
            Directory.CreateDirectory(history);
            File.Copy(LogPath,Path.Combine(history,$"{DateTime.UtcNow:yyyyMMddTHHmmssfffffffZ}-{Guid.NewGuid():N}.log"));
            File.Copy(LogPath,LogPath+".previous",true);
        }
        File.WriteAllText(LogPath,"");
        var info=new ProcessStartInfo(Executable){UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=Path.GetDirectoryName(Executable)!};
        ConfigureEnvironment(info,key);
        foreach(var arg in profile is null ? BuildArguments(files.Model,files.Projector,context,LogPath,template,slots) : profile.BuildArguments(SelectedProfile!,LogPath)) info.ArgumentList.Add(arg);
        JsonElement? fingerprint = profile is null ? null : JsonSerializer.SerializeToElement(await ProfileFingerprint.Read(SelectedProfile!,profile,Executable,LogPath,ct));
        using var process=DetachedNative.Start(info);
        try
        {
            var identity=new NativeIdentity(process.Id,process.StartTime.ToUniversalTime().Ticks,Executable,context,budget,files.Variant,slots,SelectedProfile,fingerprint);
            for(int i=0; i<50 && !OwnedNativeProcess.Matches(identity.Pid,identity.StartTimeUtcTicks,Executable); i++)
            {
                if(process.HasExited) throw new InvalidOperationException("Native process exited before ownership could be verified");
                await Task.Delay(100,ct);
            }
            if(!OwnedNativeProcess.Matches(identity.Pid,identity.StartTimeUtcTicks,Executable)) throw new InvalidOperationException("Native process ownership could not be verified after launch");
            var staged=StatePath+".tmp";
            File.WriteAllText(staged,JsonSerializer.Serialize(identity)); File.Move(staged,StatePath,true);
        }
        catch {if(!process.HasExited)process.Kill();throw;}
    }
    public async Task Stop(CancellationToken ct)
    {
        var identity=ReadIdentity();
        if(identity is not null && Valid(identity))
        {
            using var process=Process.GetProcessById(identity.Pid);
            // Recheck this handle, not just the PID, immediately before termination.
            if(!OwnedNativeProcess.MatchesHandle(process,identity.StartTimeUtcTicks,ServerFor(identity.Profile))) throw new InvalidOperationException("Process ownership changed; refusing Stop");
            if(!process.HasExited) process.Kill();
            await process.WaitForExitAsync(ct);
        }
        if((await Inspect(ct)).Running) throw new InvalidOperationException("Owned process did not exit");
        for(int i=0; i<50 && await Listening(ct); i++) await Task.Delay(100,ct);
        if(await Listening(ct)) throw new InvalidOperationException($"Internal port {Policy.BackendPort} still open; unknown listener was not stopped");
        // Retain identity as a stopped receipt; never delete another process's ledger.
    }
    public async Task<ProbeResult> Probe(CancellationToken ct, bool verifyInference = true)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            using var request = Request(HttpMethod.Get, "models");
            using var response = await http.SendAsync(request, deadline.Token);
            if (!response.IsSuccessStatusCode) return new(false, false, $"models HTTP {(int)response.StatusCode}");
            using var models = JsonDocument.Parse(await response.Content.ReadAsStringAsync(deadline.Token));
            var entries = models.RootElement.GetProperty("data").EnumerateArray().ToArray();
            var alias = SelectedProfile ?? Policy.Model;
            bool Matches(JsonElement entry) => entry.GetProperty("id").GetString() == alias || entry.TryGetProperty("aliases", out var aliases) && aliases.EnumerateArray().Any(x => x.GetString() == alias);
            if (!entries.Any(Matches)) return new(false,true);
            var entry = entries.First(Matches);
            var responseIdentity = entry.GetProperty("id").GetString();
            int context = entry.GetProperty("meta").GetProperty("n_ctx").GetInt32();
            if (Profile is { } selected ? context != selected.ContextTokens : context < Policy.MinimumContext || context > Policy.ContextCap) return new(false,true,"Invalid allocated agent context");
            string detail = $"context {context} tokens";
            // A live models response observes engine availability without occupying a sequence.
            if (!verifyInference) return new(true, false, detail);
            using var completion = Request(HttpMethod.Post, "chat/completions");
            completion.Content = new StringContent(JsonSerializer.Serialize(new
            {
                model = alias, messages = new[] { new { role = "user", content = "Reply OK." } },
                max_tokens = 16, temperature = 0, stream = false,
                chat_template_kwargs = new { enable_thinking = false }
            }), Encoding.UTF8, "application/json");
            using var answer = await http.SendAsync(completion, deadline.Token);
            if (!answer.IsSuccessStatusCode) return new(false, false, $"completion HTTP {(int)answer.StatusCode}");
            using var body = JsonDocument.Parse(await answer.Content.ReadAsStringAsync(deadline.Token));
            var root = body.RootElement;
            if (!root.TryGetProperty("model", out var model) || model.GetString() != responseIdentity) return new(false, true);
            bool ready = root.TryGetProperty("choices", out var choices) && choices.GetArrayLength() > 0 &&
                choices[0].TryGetProperty("message", out var message) && message.TryGetProperty("content", out var content) &&
                content.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(content.GetString());
            return new(ready, false, detail);
        }
        catch (HttpRequestException ex) { return new(false, false, Secrets.Redact(ex.Message, key)); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new(false, false, "Readiness request timed out"); }
        catch (JsonException) { return new(false, false, "Invalid readiness response JSON"); }
        catch (KeyNotFoundException) { return new(false, false, "Missing readiness response fields"); }
    }
    HttpRequestMessage Request(HttpMethod method, string suffix)
    {
        var request = new HttpRequestMessage(method, $"http://127.0.0.1:{Policy.BackendPort}/v1/" + suffix);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return request;
    }
    public async Task SyncContext(ProbeResult probe, CancellationToken ct)
    {
        if (SelectedProfile is not null) return; // extraction must not rewrite coding clients' context limits
        var match = Regex.Match(probe.Detail, @"^context (\d+) tokens$");
        if (!probe.Ready || !match.Success) throw new InvalidOperationException("Model loaded but actual context unavailable; client metadata was not updated");
        codingContext = int.Parse(match.Groups[1].Value);
        try { ContextLoaded?.Invoke(int.Parse(match.Groups[1].Value)); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        // Optional hook (config ClientSyncCommand) that tells clients the allocated context; runs only when it changed.
        if (config.ClientSyncCommand is not { Length: > 0 } command) return;
        var marker = Path.Combine(StateDirectory, "client-context-synced.txt");
        if (File.Exists(marker) && File.ReadAllText(marker).Trim() == match.Groups[1].Value) return;
        Ensure(await commands.Run(command[0], command.Skip(1).Select(a => a.Replace("{context}", match.Groups[1].Value)).ToArray(), TimeSpan.FromSeconds(90), ct));
        File.WriteAllText(marker, match.Groups[1].Value);
    }
    // Short poll: with on-demand loading a client request is waiting on readiness.
    public Task Delay(CancellationToken ct) => Task.Delay(TimeSpan.FromSeconds(1), ct);

    // Session persistence: an idle unload would otherwise throw away the open conversation's cache, and the next
    // message would re-read it all (about 21 s at 48K tokens). Saving the slot takes ~1.4 s and restoring ~1.2 s
    // (2 GB at 48K; measured 2026-10-09), after which the next turn re-reads only the new tokens. The file is
    // only restored into an engine with the same executable, model variant and context.
    internal sealed record SessionInfo(string Executable, string Variant, int Context, int Slots, int[] SavedSlots, int Tokens, DateTimeOffset SavedAt);
    public const int MinimumSessionTokens = 4096;   // shorter conversations re-read faster than a save/restore round trip
    string SessionDirectory => Path.Combine(StateDirectory, "sessions");
    string SessionInfoPath => Path.Combine(SessionDirectory, "session.json");
    static string SessionFile(int slot) => $"session-{slot}.bin";
    async Task<int> SlotAction(int slot, string action, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Post, $"../slots/{slot}?action={action}");
        request.Content = new StringContent(JsonSerializer.Serialize(new { filename = SessionFile(slot) }), Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) return 0;
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return body.RootElement.TryGetProperty(action == "save" ? "n_saved" : "n_restored", out var n) ? n.GetInt32() : 0;
    }
    // Each slot that holds a long conversation is saved separately (two slots: e.g. a background job and a chat).
    public async Task SaveSession(CancellationToken ct)
    {
        if (SelectedProfile is not null) return; // exact profiles have no implicit session/cache flags
        if (Loaded() is not { } loaded) return;
        try
        {
            Directory.CreateDirectory(SessionDirectory);
            if (File.Exists(SessionInfoPath)) File.Delete(SessionInfoPath);   // never pair new files with old metadata
            var kept = new List<int>(); int total = 0;
            for (int slot = 0; slot < loaded.Slots; slot++)
            {
                int tokens = await SlotAction(slot, "save", ct);
                if (tokens >= MinimumSessionTokens) { kept.Add(slot); total += tokens; }
                else File.Delete(Path.Combine(SessionDirectory, SessionFile(slot)));
            }
            if (kept.Count > 0)
                File.WriteAllText(SessionInfoPath, JsonSerializer.Serialize(new SessionInfo(Executable, loaded.Variant, loaded.Context, loaded.Slots, [.. kept], total, DateTimeOffset.Now)));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or UnauthorizedAccessException) { }
    }
    public async Task RestoreSession(CancellationToken ct)
    {
        if (SelectedProfile is not null) return;
        if (Loaded() is not { } loaded || !File.Exists(SessionInfoPath)) return;
        try
        {
            var info = JsonSerializer.Deserialize<SessionInfo>(File.ReadAllText(SessionInfoPath));
            if (info is null || !string.Equals(info.Executable, Executable, StringComparison.OrdinalIgnoreCase) || info.Variant != loaded.Variant
                || info.Context != loaded.Context || info.Slots != loaded.Slots) return;
            foreach (var slot in info.SavedSlots) await SlotAction(slot, "restore", ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or UnauthorizedAccessException) { }
    }
    public async Task<string> Diagnostics(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var text = File.Exists(LogPath) ? await ReadLiveLog(LogPath,ct) : "No native engine log yet";
        return Secrets.Redact("Native diagnostic tail:\n" + string.Join('\n',text.Split('\n').TakeLast(100)),key);
    }
}
internal static class Secrets
{
    public static string Redact(string text, string key)
    {
        if (!string.IsNullOrEmpty(key)) text = text.Replace(key, "[REDACTED]", StringComparison.Ordinal);
        text = Regex.Replace(text, @"(?i)Bearer\s+[^\s'"",}\]]+", "Bearer [REDACTED]");
        return Regex.Replace(text, @"(?i)(api[_-]?key\s*['""\s:=]+)(\[[^\]]*\]|[^\s,}\]]+)", "$1[REDACTED]");
    }
}
