using System.Text;
using System.Text.Json;
namespace LocalQwenTray;

internal static class ProfileTests
{
    public static async Task Run()
    {
        var selected = new List<string?>();
        var admission = new ProfileAdmission((p, _) => { selected.Add(p); return Task.CompletedTask; });
        var first = await admission.Enter(null, default);
        var second = await admission.Enter(null, default);
        using var cancel = new CancellationTokenSource();
        var cancelled = admission.Enter("cancelled", cancel.Token);
        cancel.Cancel();
        try { await cancelled; throw new Exception("Waiting switch did not cancel"); }
        catch (OperationCanceledException) { }
        var extraction = admission.Enter("savannah-extraction", default);
        SelfTests.Check("same-profile requests overlap; a switch waits", selected.Count == 2 && !extraction.IsCompleted);
        first.Dispose();
        SelfTests.Check("switch waits for every active response", !extraction.IsCompleted);
        second.Dispose();
        using (await extraction.WaitAsync(TimeSpan.FromSeconds(3)))
            SelfTests.Check("cancelled switch never selects a profile", selected.SequenceEqual(new string?[] { null, null, "savannah-extraction" }));

        // Reproduce the old idle-save race with an explicit barrier, not a sleep.
        var saveStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new TestHost { SaveHook = async _ => { saveStarted.SetResult(); await releaseSave.Task; } };
        var supervisor = new Supervisor(new Controller(host), host: host) { IdleTimeout = TimeSpan.Zero };
        using (await supervisor.AdmitRequest(null, default)) { }
        var unload = supervisor.IdleTick(default);
        await saveStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        SelfTests.Check("slot-save exposes an unloading state", supervisor.IsUnloading && supervisor.State == TrayState.Loading);
        var arriving = supervisor.AdmitRequest(null, default);
        SelfTests.Check("request arriving during idle slot-save waits", !arriving.IsCompleted);
        releaseSave.SetResult();
        await unload;
        using (await arriving.WaitAsync(TimeSpan.FromSeconds(3)))
            SelfTests.Check("request reloads after the idle unload instead of using a dying engine", host.StopCalls == 1 && host.UpCalls == 2 && supervisor.IsReady);

        var dir = Path.Combine(Path.GetTempPath(), "localqwen-profile-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        try
        {
            var profile = ModelProfile.Savannah();
            profile.ModelFile = Path.Combine(dir, "model.gguf");
            var exe = Path.Combine(dir, "llama-server.exe");
            await File.WriteAllTextAsync(exe, "synthetic build one");
            void Model(string template)
            {
                using var writer = new BinaryWriter(File.Create(profile.ModelFile));
                writer.Write(0x46554747u); writer.Write(3u); writer.Write(0ul); writer.Write(2ul);
                void S(string value) { var b = Encoding.UTF8.GetBytes(value); writer.Write((ulong)b.Length); writer.Write(b); }
                S("synthetic.array"); writer.Write(9u); writer.Write(4u); writer.Write(2ul); writer.Write(7u); writer.Write(8u);
                S("tokenizer.chat_template"); writer.Write(8u); S(template);
            }
            Model("{{ messages }}");
            async Task<string> Digest(string? log = null)
            {
                var result = await ProfileFingerprint.Read("savannah-extraction", profile, exe, log ?? Path.Combine(dir,"engine.log"), default);
                return JsonSerializer.SerializeToElement(result).GetProperty("sha256").GetString()!;
            }
            var initial = await Digest();
            int filesRead = ProfileFingerprint.FilesRead;
            SelfTests.Check("fingerprint is deterministic and reads the embedded template", initial == await Digest() && ProfileFingerprint.EmbeddedTemplate(profile.ModelFile) == "{{ messages }}");
            SelfTests.Check("unchanged files are not read again for the next fingerprint", ProfileFingerprint.FilesRead == filesRead);
            Model("changed template");
            var changed = await Digest();
            SelfTests.Check("GGUF/template change invalidates the fingerprint", changed != initial);
            // Same length as build one: only the new write time tells the builds apart, as
            // with a replaced llama.cpp folder. Set it explicitly so the clock can't tie.
            await File.WriteAllTextAsync(exe, "synthetic build two");
            File.SetLastWriteTimeUtc(exe, File.GetLastWriteTimeUtc(exe).AddSeconds(1));
            initial = await Digest();
            SelfTests.Check("llama build change invalidates the fingerprint", initial != changed);
            profile.Arguments = [..profile.Arguments, "--seed", "43"];
            changed = await Digest();
            SelfTests.Check("launch flag change invalidates the fingerprint", initial != changed);
            await File.WriteAllTextAsync(Path.Combine(dir,"ggml-cuda.dll"), "synthetic CUDA build");
            SelfTests.Check("runtime DLL change invalidates the fingerprint", changed != await Digest());
            using var http = new HttpClient();
            var config = new AppConfig { ApiKey = "profile-test-key", LlamaServer = exe, Profiles = new() { ["savannah-extraction"] = profile } };
            var native = new NativeHost(config, new RecordingCommands { Result = new(0,"12345, 32607","") }, http, dir);
            var apiHost = new TestHost();
            var apiSupervisor = new Supervisor(new Controller(apiHost),host: apiHost);
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback,0);
            listener.Start(); int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
            await using var gateway = new Gateway(apiSupervisor,config.ApiKey,port,1,dir,config:config,native:native);
            await gateway.StartAsync();
            using var api = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            api.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",config.ApiKey);
            using var status = JsonDocument.Parse(await api.GetStringAsync("/v1/status"));
            SelfTests.Check("status returns sampled free VRAM without loading", status.RootElement.GetProperty("free_vram_mib").GetInt32() == 12345 && apiHost.UpCalls == 0);
            using var fingerprint = JsonDocument.Parse(await api.GetStringAsync("/v1/profiles/savannah-extraction/fingerprint"));
            SelfTests.Check("fingerprint endpoint returns the profile digest without loading", fingerprint.RootElement.GetProperty("sha256").GetString() == await Digest(native.LogPath) && apiHost.UpCalls == 0);
            using var missing = await api.GetAsync("/v1/profiles/missing/fingerprint");
            SelfTests.Check("unknown fingerprint returns 404 without loading", missing.StatusCode == System.Net.HttpStatusCode.NotFound && apiHost.UpCalls == 0);
            var args = ModelProfile.Savannah().BuildArguments("savannah-extraction", "engine.log");
            string Value(string flag) => args[Array.IndexOf(args, flag) + 1];
            SelfTests.Check("Savannah matches 32K, one slot, f16 target/draft KV and MTP5", Value("-c") == "32768" && Value("-np") == "1" && Value("-ctk") == "f16" && Value("-ctv") == "f16" && Value("--spec-draft-type-k") == "f16" && Value("--spec-draft-type-v") == "f16" && Value("--spec-type") == "draft-mtp" && Value("--spec-draft-n-max") == "5" && !args.Contains("--ctx-checkpoints") && !args.Contains("--cache-ram") && !args.Contains("--chat-template-file"));
            profile.Arguments = ["--host=0.0.0.0"];
            try { profile.Validate("test"); throw new Exception("Managed argument override accepted"); }
            catch (InvalidOperationException) { SelfTests.Check("profile cannot override loopback binding", true); }

            // Qwen4: its own llama.cpp build, an MTP head in a separate GGUF and an n-gram table left in host memory.
            var qwen4 = ModelProfile.Qwen4();
            qwen4.Validate(ModelProfile.Qwen4Name);
            var q4 = qwen4.BuildArguments(ModelProfile.Qwen4Name, "engine.log");
            string Q4(string flag) => q4[Array.IndexOf(q4, flag) + 1];
            var embdPattern = Q4("--override-tensor").Split('=')[0];
            SelfTests.Check("Qwen4 profile: two slots of 32K each, projector, MTP head file, f16 KV, MTP3, mmap with lazy n-gram table",
                Q4("-c") == "65536" && Q4("-np") == "2" && Q4("--mmproj").EndsWith("mmproj-Qwen4-35B-A3B-BF16.gguf") && Q4("--spec-draft-model").EndsWith("mtp-Qwen4-35B-A3B-Q4_K_M.gguf")
                && Q4("-ctk") == "f16" && Q4("-ctv") == "f16" && Q4("--spec-type") == "draft-mtp" && Q4("--spec-draft-n-max") == "3" && Q4("--load-mode") == "mmap" && Q4("--lazy-mode") == "auto"
                && Q4("--spec-draft-override-tensor") == Q4("--override-tensor") && Q4("--fit") == "off" && q4.Contains("--jinja") && !q4.Contains("--chat-template-file"));
            SelfTests.Check("Qwen4 token_embd override cannot catch the n-gram table (llama.cpp matches it as a regex)",
                System.Text.RegularExpressions.Regex.IsMatch("token_embd.weight", embdPattern) && !System.Text.RegularExpressions.Regex.IsMatch("per_layer_token_embd.weight", embdPattern));
            var defaults = new AppConfig().Profiles;
            SelfTests.Check("built-in profiles: Savannah unchanged on Qwen3.8, Qwen4 added", defaults.Count == 2 && defaults["savannah-extraction"].BuildArguments("s", "l").SequenceEqual(ModelProfile.Savannah().BuildArguments("s", "l"))
                && defaults["savannah-extraction"].LlamaServer is null && defaults["savannah-extraction"].DraftModel is null && defaults["savannah-extraction"].HostWeightsMiB == 0 && defaults.ContainsKey(ModelProfile.Qwen4Name));
            var trayServer = Path.Combine(dir, "tools", "llama-old", "llama-server.exe");
            SelfTests.Check("profile runtime: empty = the tray's build, relative = beside the tray's build folder, absolute kept",
                ModelProfile.Savannah().Server(trayServer) == Path.GetFullPath(trayServer)
                && qwen4.Server(trayServer) == Path.Combine(dir, "tools", "llama-b12977-cuda13.5", "llama-server.exe")
                && new ModelProfile { LlamaServer = exe }.Server(trayServer) == Path.GetFullPath(exe));
            foreach (var (label, broken) in new (string, ModelProfile)[] {
                ("draft model only through DraftModel", new() { ModelFile = "m.gguf", Arguments = ["-md", "draft.gguf"] }),
                ("extra GGUF shards rejected", new() { ModelFile = "m.gguf", Arguments = ["--ple=engrams.gguf"] }),
                ("blank runtime rejected", new() { ModelFile = "m.gguf", LlamaServer = " " }),
                ("negative host weights rejected", new() { ModelFile = "m.gguf", HostWeightsMiB = -1 }) })
            {
                try { broken.Validate("broken"); SelfTests.Check(label, false); }
                catch (InvalidOperationException) { SelfTests.Check(label, true); }
            }

            string hostLog = "offloaded 41/41 layers to GPU\nCUDA0 model buffer size = 20901.00 MiB\nCPU_Mapped model buffer size = 13428.00 MiB\nCUDA0 KV buffer size = 640.00 MiB\nllama_context: n_ctx = 32768\nCUDA0 KV buffer size = 64.00 MiB\ncreating MTP draft context against the target model 'x'\nadding speculative implementation 'draft-mtp'";
            NativeHost.ValidateProfileResidency(hostLog, true, qwen4.HostWeightsMiB);
            SelfTests.Check("declared host weights (Qwen4 n-gram table) pass the residency check", true);
            foreach (var (label, log, allowance) in new[] { ("host weights above the declared amount rejected", hostLog.Replace("13428.00", "13600.00"), qwen4.HostWeightsMiB), ("host weights rejected when a profile declares none", hostLog, 0) })
            {
                try { NativeHost.ValidateProfileResidency(log, true, allowance); SelfTests.Check(label, false); }
                catch (InvalidOperationException) { SelfTests.Check(label, true); }
            }

            // A separate MTP head file, as Qwen4's: llama.cpp logs the draft file it loads, and that file is a second offloaded model.
            const string headFile = @"C:\models\mtp-head.gguf";
            string draftLog = "offloaded 41/41 layers to GPU\nCUDA0 model buffer size = 20901.29 MiB\nCPU_Mapped model buffer size = 13428.04 MiB\nllama_context: n_seq_max = 2\nCUDA0 KV buffer size = 1280.00 MiB\nCUDA0 KV buffer size = 320.00 MiB\n"
                + $"common_speculative_init_result: loading draft model '{headFile}'\noffloaded 42/42 layers to GPU\nCUDA0 model buffer size = 1218.76 MiB\nllama_context: n_seq_max = 2\nCUDA0 KV buffer size = 128.00 MiB\nadding speculative implementation 'draft-mtp'";
            NativeHost.ValidateProfileResidency(draftLog, true, qwen4.HostWeightsMiB, headFile);
            SelfTests.Check("a separate MTP head file passes the residency check by its own load line", true);
            foreach (var (label, log, head) in new[] { ("a separate head file must be the profile's own", draftLog, @"C:\models\other.gguf"),
                ("a separate head file must be offloaded", draftLog.Replace("offloaded 42/42", "offloaded 40/42"), headFile),
                ("the built-in head's draft context is still required without a head file", draftLog, (string?)null) })
            {
                try { NativeHost.ValidateProfileResidency(log, true, qwen4.HostWeightsMiB, head); SelfTests.Check(label, false); }
                catch (InvalidOperationException) { SelfTests.Check(label, true); }
            }

            // The fingerprint covers the profile's own build and its draft model file.
            var otherDir = Path.Combine(dir, "other-build");
            Directory.CreateDirectory(otherDir);
            var otherExe = Path.Combine(otherDir, "llama-server.exe");
            await File.WriteAllTextAsync(otherExe, "synthetic newer build");
            var draft = Path.Combine(dir, "mtp.gguf");
            await File.WriteAllTextAsync(draft, "synthetic draft one");
            var own = new ModelProfile { ModelFile = profile.ModelFile, LlamaServer = otherExe, DraftModel = draft, Arguments = ["--spec-type", "draft-mtp"] };
            var ownConfig = new AppConfig { ApiKey = "profile-test-key", LlamaServer = exe, Profiles = new() { ["own-build"] = own } };
            var ownHost = new NativeHost(ownConfig, new RecordingCommands(), http, dir) { SelectedProfile = "own-build" };
            async Task<string> OwnDigest() => JsonSerializer.SerializeToElement(await ownHost.Fingerprint("own-build", default)).GetProperty("sha256").GetString()!;
            var ownDigest = await OwnDigest();
            var expected = JsonSerializer.SerializeToElement(await ProfileFingerprint.Read("own-build", own, otherExe, ownHost.LogPath, default)).GetProperty("sha256").GetString();
            SelfTests.Check("a profile with its own build launches and fingerprints that build", ownHost.Executable == Path.GetFullPath(otherExe) && ownDigest == expected);
            await File.WriteAllTextAsync(draft, "synthetic draft two");
            File.SetLastWriteTimeUtc(draft, File.GetLastWriteTimeUtc(draft).AddSeconds(1));
            SelfTests.Check("draft model change invalidates the fingerprint", ownDigest != await OwnDigest());
        }
        finally { Directory.Delete(dir, true); }
    }
}
