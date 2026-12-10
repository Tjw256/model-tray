# Profiles and extraction integration

The gateway remains `http://127.0.0.1:8000/v1`. All profile and status endpoints
require the existing gateway API key, using `Authorization: Bearer <key>` or
`x-api-key`. `/health` keeps its existing unauthenticated behavior.

## Request routing

Use `model: "savannah-extraction"` in chat, Responses or native completion requests.
The gateway waits for every active response, including streamed responses, before
unloading a different profile. Requests arriving after a pending switch wait behind
it. Requests on the same profile can overlap, subject to that profile's slot count.
A disconnected waiting caller does not cancel other callers or active generations.

All other model names select the existing tray model and its adaptive VRAM policy.
The tray's context, quant, reasoning and slot choices continue to apply there. Model
listing always includes that stable model ID and configured profiles, without
switching or loading anything. Loading an extraction profile does not change
coding clients' synchronized context limits.

Named profiles forward the request body unchanged, including `chat_template_kwargs`,
reasoning fields, `max_tokens`, schemas and tools. The legacy route keeps its existing
merge behavior: it adds the tray effort unless the caller sets `reasoning_effort`
in kwargs or at the top level, and adds `preserve_thinking: false` unless the caller
sets that kwarg. Existing client values and `max_tokens` are preserved. Turning
thinking off for a named-profile retry needs no reload.

The same idle timeout chosen in the tray applies to all profiles. Savannah's old
standalone server had a separate 20-minute watchdog. It is not installed in Model
Tray. A request arriving during idle slot-save waits for unloading and reloads.
Named profiles do not save or restore implicit conversation caches.

## Exact Savannah configuration

Existing configs automatically get the built-in `savannah-extraction` profile unless
they already specify a `Profiles` dictionary. It reads this blob in place:

```text
%USERPROFILE%\.ollama\models\blobs\sha256-1a0d6fe2e48417f1571a57a7104b4d5da0c45c3d00de18fa7aa48affca5a24d7
```

It needs 25,820 MiB of free VRAM: the load peaked at 25,308 MiB (2026-11-15), plus
the tray's 512 MiB headroom. It uses 32768 context, one slot, f16 K/V for target and draft, shared-weight
`draft-mtp` depth 5, probabilistic draft sampling, four target/draft threads,
batch/ubatch 512, Flash Attention, all GPU layers, GPU embeddings,
`--fit off --load-mode none --no-host --jinja --reasoning-format deepseek --slots`.
There is no custom template, n-gram speculation, host prompt-cache flag or checkpoint
flag. The template is the GGUF's embedded `tokenizer.chat_template`.

This reproduces the saved benchmark configuration except for loopback binding,
private backend port, API key, alias and log destination. It does not start Ollama.

### Measured VRAM (RTX 5090, 32,607 MiB, 2026-11-15)

| | 32K | 128K |
|---|---|---|
| Engine peak in VRAM | 25,308 MiB | 31,551 MiB, plus 1,386 MiB spilled to system RAM |
| KV cache, main / MTP draft | 2,048 / 128 MiB | 8,192 / 512 MiB |
| Prompt reading at about 20K tokens | 2,933 tok/s | 875 tok/s |

Weights take 21,381 MiB and the recurrent state 898 MiB at any context. With f16 K/V,
each extra 1K tokens of context costs about 70 MiB. At 128K the engine needs about
32.0 to 32.4 GB, the whole card: Windows spills it into system RAM, pushes other apps'
VRAM out, and prompts read 3 to 50 times slower. So the profile stays at 32K. Around
80K is the most that fits next to typical desktop apps, and 64K needs about 27.9 GB
free; both are estimates from the 70 MiB per 1K. A q8_0 K/V cache at 128K is
estimated at 28.3 to 28.7 GB, untested, and quantised K/V changes the tokens, so it
needs its own quality run first.

## Qwen4-35B-A3B profile

`model: "qwen4-35b-a3b"` loads Qwen4-35B-A3B for Savannah's extraction, two requests at
once. The tray default and `savannah-extraction` stay on Qwen3.8. On Savannah's extraction
benchmark two slots ran 1.43 times as fast as one with the same recall; four slots moved
facts into wrong categories.

| | |
|---|---|
| Files | ggml-org `Qwen4-35B-A3B-Q4_K_M.gguf`, `mmproj-Qwen4-35B-A3B-BF16.gguf` and the MTP head `mtp-Qwen4-35B-A3B-Q4_K_M.gguf`, in `%USERPROFILE%\models\ggml-org\Qwen4-35B-A3B-GGUF` |
| llama.cpp | b12969 or newer (Qwen4 support, llama.cpp #33626). The profile uses b12977 from `llama-b12977-cuda13.5\llama-server.exe` beside the tray's own build folder; the tray's build is unchanged |
| Launch | Two slots of 32768 context each (`-c 65536 -np 2`), f16 K/V for target and draft, `draft-mtp` depth 3 with the separate MTP head, Flash Attention, all layers on the GPU, `--load-mode mmap --lazy-mode auto`, the GGUF's embedded template |
| Host memory | The 13,428 MiB per-layer n-gram table (`per_layer_token_embd.weight`) stays in the memory-mapped file and is read on demand. `HostWeightsMiB` 13,500 lets the residency check accept it and nothing more |
| Free VRAM needed | 29,000 MiB: the GPU peaked at 29,022 MiB in use with two slots, desktop included |
| Host memory after load | The tray trims the server's working set once the load is verified; a memory-mapped load otherwise keeps every page it read, about 23 GB |

The token-embedding override is anchored (`^token_embd[.]weight$`). llama.cpp matches
override patterns as regular expressions, so the unanchored Qwen3.8 pattern would also
move the n-gram table onto the GPU, where it does not fit. The same anchored pattern puts the MTP
head file's own token embeddings on the GPU (`--spec-draft-override-tensor`).

Thinking is set with `chat_template_kwargs.reasoning_effort`: `off`, `low`, `high`
(the template's default) or `xhigh`. `enable_thinking: false` equals `off`. The template
rejects `medium`, and `enable_thinking: true` together with `reasoning_effort: "off"`.

### Measured VRAM

With the desktop's own use included, the GPU held 26,731 MiB with one slot loaded and
28,737 MiB with two, and peaked at 29,022 MiB while two extractions ran.

## Future models

Add entries to `Profiles` in the private `config.json`, then restart the tray.
Each entry has `ModelFile`, optional `Projector`, `DraftModel`, `ChatTemplate` and
`LlamaServer`, `ContextTokens`, `Slots`, `RequiredFreeMiB`, `HostWeightsMiB` and an
`Arguments` string array. `ContextTokens` is each request's window: the server gets
`ContextTokens x Slots` and gives every slot its own window, which `/v1/models` reports
as `n_ctx` with the profile's `slots`. A profile must not add `--kv-unified`, which would
make the slots share one window. Paths should be absolute, except that a relative
`LlamaServer` is resolved next to the folder holding the tray's own llama.cpp build.
`Arguments` specifies model-specific KV, speculation, placement, batching and template
options. `ModelProfile.Savannah()` and `ModelProfile.Qwen4()` in `Profiles.cs` are
complete presets.

`LlamaServer` gives a profile its own llama.cpp build, for a model the tray's build
cannot load. Ownership, stopping and the fingerprint always use the build the
recorded process was started with. `DraftModel` passes a separate speculative-decoding
GGUF, such as an MTP head; the file is part of the fingerprint's `input_files`.
`HostWeightsMiB` is how much of the model may stay in host memory (default 0).

Model paths, context, slots, binding, authentication, template files, draft models
and extra GGUF shards are managed by the tray and cannot be set through `Arguments`.
Automatic fitting is disabled. Adapters and model-download/router options are
rejected because their assets are not covered by the fingerprint.

`RequiredFreeMiB` is a preflight floor, not a measurement of an unknown model.
Re-measure it for a new model. Profiles never shrink to fit. GPU-only placement
is checked from startup logs, allowing `HostWeightsMiB` of host weights; MTP evidence is required only when MTP is configured.
Missing files, insufficient VRAM, invalid flags and residency failures return 503.
Insufficient VRAM has the error type `insufficient_vram`, both after the VRAM wait
runs out and for requests refused at once while VRAM is still short, and `need_mib`,
the free VRAM the load needs. Every other failure has `server_error`, including a
profile that needs more VRAM than the whole card. A client that waits should send the
request again only once `/v1/status` shows its profile loaded, as after Load now, or
shows nothing loaded, `busy` false, a `state` other than `loading` or `unloading`, and
`free_vram_mib` at least `need_mib`. Sooner, its request would unload a profile someone
is using, or wait in the tray and hold up everyone else's requests.

## Status

`GET /v1/status` returns, for example:

```json
{
  "loaded_profile": "savannah-extraction",
  "state": "busy",
  "busy": true,
  "in_flight": 1,
  "free_vram_mib": 5800
}
```

`loaded_profile` is `null` when unloaded and `"default"` for the legacy tray model.
`state` is `sleeping`, `loading`, `unloading`, `ready`, `busy` or `error`. `in_flight` includes
requests waiting for admission/loading. `free_vram_mib: null` means the GPU poll
failed, never zero free memory. Status and profile listing never load the GPU.
Neither do the discovery probes `GET /props`, `/v1/props`, `/api/tags`, `/api/v1/models`
and `/version`: they carry no model name, so they are answered with the default profile's
answers from its last load, never with an exact profile's, and never switch profiles.

## Fingerprints

`GET /v1/profiles` lists each exact named profile and its fingerprint URL.
`GET /v1/profiles/{name}/fingerprint` returns:

```json
{
  "schema_version": 1,
  "profile": "savannah-extraction",
  "sha256": "<digest of the canonical manifest>",
  "manifest": {
    "schema_version": 1,
    "profile": "savannah-extraction",
    "gguf_sha256": "<full GGUF digest>",
    "projector_sha256": null,
    "llama_build": {"llama-server.exe": "<digest>", "ggml-cuda.dll": "<digest>"},
    "launch_args": ["<every actual launch argument, excluding credentials>"],
    "input_files": {"<additional input file path>": "<digest>"},
    "template_sha256": "<UTF-8 template digest>",
    "environment_sha256": "<digest of inherited GGML_/CUDA_ settings>",
    "request_policy": "passthrough"
  }
}
```

The build map includes the executable and every adjacent runtime DLL, sorted by
filename. Inherited `LLAMA_*` settings are cleared and CUDA graphs are enabled.
Authentication is injected through the child environment and is never fingerprinted.
All arguments, including non-output paths and transport flags, are covered. Moving
the log destination can therefore change the fingerprint too.

The fingerprint is captured before each exact-profile launch and saved with the
owned process receipt. While that process is alive the endpoint returns its captured
fingerprint, even if files have since changed on disk. While unloaded it hashes the
configured files without launching anything. The tray reuses a file's digest while
its size and last write time stay the same, so only the first fingerprint after the
tray starts, or after a file changes, reads the whole GGUF: about 25 s for Savannah's
20.9 GiB model, before llama-server starts.
A missing/unsupported template or unreadable asset returns 503, never an invented
digest. The adaptive legacy route is not an exact named profile.

Savannah should save `schema_version`, `profile` and `sha256` with each import and
keep the manifest as benchmark evidence. Compare fingerprints before and after a
batch; require a fresh benchmark after a change. Per-call prompt/sampling/thinking
settings remain the caller's responsibility and belong in its benchmark record.

## Key access and remote benchmarks

`Savannah.Worker` on this PC should read `ApiKey` from
`%LOCALAPPDATA%\LocalQwen\config.json` under the Windows account running Model Tray,
or receive it through its existing private credential configuration. Do not log it
or put it in a repository. The key can also be copied from the tray menu.

The separate `Savannah_Bench_Llama_Key` in SkillBase authenticates the existing
standalone `:8001` benchmark server. It is not automatically the Model Tray key.
Keep remote benchmarks on that server until T approves tailnet exposure and the
remote credential handoff. This change adds no listener or firewall rule on the
tailnet and does not edit Savannah's application configuration.

## Verification

Run `python verify_all.py` from `src/LocalQwenTray` for non-GPU regression checks.
These include profile draining, cancellation, thinking passthrough, model listing,
status auth, fingerprint invalidation and the idle-save race.

After the GPU reservation has been released, and only with exclusive test access:

```powershell
dotnet bin/Release/net10.0-windows/LocalQwenTray.dll --verify-profile <new-empty-output-folder>
```

This explicit mode uses the installed config's binary and key, checks compute
processes and backend-port availability before each load, then runs an independent
direct baseline and the gateway profile sequentially. It compares generated token
IDs for a fixed synthetic prompt at temperature 0, seed 42, with prompt reuse off.
It records both responses, backend decode timings, logs, arguments and fingerprint.
Gateway end-to-end timing includes cold loading; decode timing excludes it.
It stops only its own processes and temporary gateway. It never runs in `verify_all`.

Engine logs are retained in `%LOCALAPPDATA%\LocalQwen\engine-logs` across switches;
`native-engine.log.previous` remains for existing tooling. Inspect/remove archived
logs deliberately when no longer needed; no automatic evidence deletion is added.
