using System.Text.Json;
namespace LocalQwenTray;

// Named profiles are exact launches. Arguments contain model-specific options so new
// architectures do not require changes to the gateway or the default Qwen policy.
internal sealed class ModelProfile
{
    public string ModelFile { get; set; } = "";
    public string? Projector { get; set; }
    public string? ChatTemplate { get; set; }
    // Each request's context window. Slots requests run at once, each in its own window, so the server gets
    // ContextTokens x Slots.
    public int ContextTokens { get; set; } = 32768;
    public int Slots { get; set; } = 1;
    public int RequiredFreeMiB { get; set; } = 25000;
    public string[] Arguments { get; set; } = [];
    // Optional llama-server for this profile, for a model the tray's own build cannot load. Empty = the tray's
    // LlamaServer. A relative path is resolved next to the folder that holds the tray's build, so a release
    // unzipped beside it (llama-b12977-cuda13.5/llama-server.exe) is found without a machine-specific path.
    public string? LlamaServer { get; set; }
    // Optional separate speculative-decoding model (an MTP head shipped as its own GGUF). Managed by the tray
    // so the file is part of the fingerprint; Arguments may not name a draft model.
    public string? DraftModel { get; set; }
    // Model weights llama.cpp may keep in host memory, in MiB. 0 = every weight on the GPU. Qwen4's per-layer
    // n-gram embedding table is read from the memory-mapped file on demand and never goes to the GPU.
    public int HostWeightsMiB { get; set; }

    public static ModelProfile Savannah() => new()
    {
        // Measured: the load peaked at 25,308 MiB at 32K (2026-11-15), plus the tray's 512 MiB headroom. At 25,000 a
        // load could pass the check and still not fit.
        RequiredFreeMiB = 25820,
        ModelFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ollama", "models", "blobs", "sha256-1a0d6fe2e48417f1571a57a7104b4d5da0c45c3d00de18fa7aa48affca5a24d7"),
        Arguments = ["-ngl", "999", "--load-mode", "none", "-t", "4", "-tb", "4", "-b", "512", "-ub", "512", "-fa", "on", "-ctk", "f16", "-ctv", "f16", "--spec-type", "draft-mtp", "--spec-draft-sampling", "probabilistic", "--no-host", "--spec-draft-n-max", "5", "--spec-draft-ngl", "999", "--spec-draft-threads", "4", "--spec-draft-threads-batch", "4", "--spec-draft-type-k", "f16", "--spec-draft-type-v", "f16", "-lv", "4", "--override-tensor", "token_embd.weight=CUDA0", "--reasoning-format", "deepseek", "--slots"]
    };

    // Qwen4-35B-A3B (ggml-org Q4_K_M, 36.0 GB file) for Savannah's extraction: two requests at once, each in a 32K
    // window. Two slots extract 1.43x as fast as one with the same recall, and four drift facts into wrong categories
    // (Savannah - Benchmarks, round 2). RequiredFreeMiB: the GPU peaked at 29,022 MiB in use with two slots, desktop
    // included. The model needs llama.cpp b12969 or newer; the tray's own build stays on the Qwen3.8 release.
    public const string Qwen4Name = "qwen4-35b-a3b";
    public static ModelProfile Qwen4()
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "models", "ggml-org", "Qwen4-35B-A3B-GGUF");
        return new()
        {
            RequiredFreeMiB = 29000,
            Slots = 2,
            HostWeightsMiB = 13500,   // per_layer_token_embd.weight is 13,428 MiB in this file
            LlamaServer = Path.Combine("llama-b12977-cuda13.5", "llama-server.exe"),
            ModelFile = Path.Combine(folder, "Qwen4-35B-A3B-Q4_K_M.gguf"),
            Projector = Path.Combine(folder, "mmproj-Qwen4-35B-A3B-BF16.gguf"),
            DraftModel = Path.Combine(folder, "mtp-Qwen4-35B-A3B-Q4_K_M.gguf"),
            // Same shape as Savannah's, except: memory-mapped loading, so the 13 GiB n-gram table is read lazily from disk
            // instead of held in RAM; an anchored token_embd override, because the pattern is a regex and an unanchored one
            // also matches per_layer_token_embd.weight and would put that table on the GPU; draft depth 3, which Qwen's
            // llama.cpp notes recommend for this model. The MTP head file carries its own token embeddings; they go to the GPU too.
            Arguments = ["-ngl", "999", "--load-mode", "mmap", "--lazy-mode", "auto", "-t", "8", "-tb", "8", "-b", "512", "-ub", "512", "-fa", "on", "-ctk", "f16", "-ctv", "f16", "--spec-type", "draft-mtp", "--spec-draft-sampling", "probabilistic", "--no-host", "--spec-draft-n-max", "3", "--spec-draft-ngl", "999", "--spec-draft-threads", "4", "--spec-draft-threads-batch", "4", "--spec-draft-type-k", "f16", "--spec-draft-type-v", "f16", "-lv", "4", "--override-tensor", "^token_embd[.]weight$=CUDA0", "--spec-draft-override-tensor", "^token_embd[.]weight$=CUDA0", "--reasoning-format", "deepseek", "--slots"]
        };
    }

    public void Validate(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name == "default" || name == Policy.Model || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') || string.IsNullOrWhiteSpace(ModelFile)
            || ContextTokens < 1 || Slots < 1 || RequiredFreeMiB < 1 || HostWeightsMiB < 0 || Arguments is null || Arguments.Any(a => a is null)
            || LlamaServer is { } server && string.IsNullOrWhiteSpace(server) || DraftModel is { } draft && string.IsNullOrWhiteSpace(draft))
            throw new InvalidOperationException("Invalid model profile: " + name);
        // Keep transport, authentication and the declared model/context under tray control.
        // Equals syntax is forbidden too, including llama.cpp's long option aliases.
        string[] reserved = ["-m", "--model", "--mmproj", "-c", "--ctx-size", "-np", "--parallel", "--host", "--port", "-a", "--alias", "--api-key", "--api-key-file", "--chat-template", "--chat-template-file", "--jinja", "--no-jinja", "--log-file", "--slot-save-path", "-mu", "--model-url", "-dr", "--docker-repo", "-hf", "-hfr", "--hf-repo", "-hff", "--hf-file", "--models-dir", "--models-preset", "--models-max", "--models-autoload", "--no-models-autoload", "--spec-draft-model", "-md", "--model-draft", "--ple", "--shard", "--spec-draft-hf", "-hfd", "-hfrd", "--hf-repo-draft", "--lora", "--lora-scaled", "--control-vector"];
        if (Arguments.Any(a => reserved.Contains(a.Split('=')[0]) || a.Contains("\0")))
            throw new InvalidOperationException("Profile arguments override a managed option: " + name);
        if (Arguments.Any(a => a.Split('=')[0] == "--fit")) throw new InvalidOperationException("Profile fitting is disabled: " + name);
        string[] credentialsOrTools = ["--hf-token", "-hft", "--ssl-key-file", "--ssl-cert-file", "--tools", "--mcp-servers-config", "--mcp-servers-json"];
        if (Arguments.Any(a => credentialsOrTools.Contains(a.Split('=')[0]))) throw new InvalidOperationException("Profile arguments cannot configure credentials or server tools: " + name);
    }

    public string[] BuildArguments(string name, string log) =>
        ["-m", Path.GetFullPath(ModelFile), "--fit", "off", "-c", (ContextTokens * Slots).ToString(), "-np", Slots.ToString(),
         ..(Projector is null ? Array.Empty<string>() : ["--mmproj", Path.GetFullPath(Projector)]),
         ..(DraftModel is null ? Array.Empty<string>() : ["--spec-draft-model", Path.GetFullPath(DraftModel)]),
         ..Arguments, "--host", "127.0.0.1", "--port", Policy.BackendPort.ToString(), "--alias", name, "--jinja",
         ..(ChatTemplate is null ? Array.Empty<string>() : ["--chat-template-file", Path.GetFullPath(ChatTemplate)]),
         "--log-colors", "off", "--log-file", log];

    // The llama-server this profile launches; see LlamaServer.
    public string Server(string trayServer) =>
        Path.GetFullPath(string.IsNullOrWhiteSpace(LlamaServer) ? trayServer
            : Path.IsPathRooted(LlamaServer) ? LlamaServer
            : Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(trayServer)))!, LlamaServer));
}

// A writer turnstile prevents a stream of old-profile requests from starving a
// pending switch. Same-profile requests still run concurrently. Cancellation
// removes a waiting request without interrupting any active stream.
internal sealed class ProfileAdmission(Func<string?, CancellationToken, Task> select)
{
    readonly SemaphoreSlim turn = new(1, 1);
    readonly object sync = new();
    TaskCompletionSource drained = Completed();
    string? current;
    int active;
    static TaskCompletionSource Completed() { var t = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); t.SetResult(); return t; }

    public async Task<IDisposable> Enter(string? profile, CancellationToken ct)
    {
        await turn.WaitAsync(ct);
        try
        {
            Task wait;
            lock (sync) wait = current == profile ? Task.CompletedTask : drained.Task;
            await wait.WaitAsync(ct);
            await select(profile, ct);
            lock (sync)
            {
                current = profile;
                if (active++ == 0) drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            return new Lease(this);
        }
        finally { turn.Release(); }
    }
    sealed class Lease(ProfileAdmission owner) : IDisposable
    {
        int disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            lock (owner.sync) { if (--owner.active == 0) owner.drained.TrySetResult(); }
        }
    }
}
