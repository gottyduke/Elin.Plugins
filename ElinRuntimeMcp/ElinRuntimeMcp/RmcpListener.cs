using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Cysharp.Threading.Tasks;
using EModding;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ReflexCLI;
using UnityEngine;
using STask = System.Threading.Tasks.Task;

namespace ElinRuntimeMcp;

internal sealed class RmcpListener : EMono
{
    internal const int PortStart = 27551;
    internal const int PortCount = 10;

    internal const string ScriptState = "dev";

    // the save elin_play uses, one per running game; deleted when a new one starts and on quit
    private string ThrowawaySave => $"rmcp_{Port}";

    internal const string HelloEvent = "runtimemcp.hello";
    internal const string StateEvent = "runtimemcp.state";

    private readonly CancellationTokenSource _cts = new();
    private static readonly HashSet<string> _hotLoaded = [];
    private static readonly Dictionary<string, string> _hotFiles = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, MethodInfo> _scripts = [];
    private readonly int _pid = Process.GetCurrentProcess().Id;
    private readonly ConcurrentQueue<Request> _queue = [];
    private TcpListener? _listener;

    internal int Port { get; private set; }

    private void Awake()
    {
        for (var port = PortStart; port < PortStart + PortCount; port++) {
            var listener = new TcpListener(IPAddress.Loopback, port);
            try {
                listener.Start();
            } catch (SocketException) {
                continue;
            }

            _listener = listener;
            Port = port;
            break;
        }

        if (_listener is null) {
            RmcpMod.Log.LogWarning($"no free port in {PortStart}-{PortStart + PortCount - 1}");
            return;
        }

        RmcpMod.Log.LogInfo($"listening on 127.0.0.1:{Port}");
        STask.Run(AcceptLoop);
    }

    private void Update()
    {
        while (_queue.TryDequeue(out var request)) {
            Execute(request);
        }
    }

    private void OnDestroy()
    {
        _cts.Cancel();
        _listener?.Stop();
    }

    private sealed class Request(JObject msg)
    {
        public readonly JObject Msg = msg;
        public readonly TaskCompletionSource<JToken?> Tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

#region Socket threads

    private async STask AcceptLoop()
    {
        while (!_cts.IsCancellationRequested) {
            TcpClient client;
            try {
                client = await _listener!.AcceptTcpClientAsync();
            } catch when (_cts.IsCancellationRequested) {
                return;
            } catch (Exception ex) {
                RmcpMod.Log.LogWarning($"accept failed: {ex.Message}");
                await STask.Delay(500);
                continue;
            }

            _ = HandleClient(client);
        }
    }

    private async STask HandleClient(TcpClient client)
    {
        using (client) {
            client.NoDelay = true;
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, new UTF8Encoding(false));
            await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            writer.AutoFlush = true;
            writer.NewLine = "\n";

            while (!_cts.IsCancellationRequested) {
                string? line;
                try {
                    line = await reader.ReadLineAsync();
                } catch {
                    break;
                }

                if (line is null) {
                    break;
                }

                if (line.Length == 0) {
                    continue;
                }

                if (line[0] != '{') {
                    break;
                }

                var sw = Stopwatch.StartNew();
                JObject response;
                JToken? id = null;
                try {
                    var msg = JObject.Parse(line);
                    id = msg["id"];

                    // "log" and "ping" touch no Unity API: answered here so they work while the main thread is stuck
                    JToken? result;
                    var op = msg["op"]?.Type == JTokenType.String ? msg.Value<string>("op") : null;
                    if (op == "log") {
                        var args = msg["args"] as JObject ?? new JObject();
                        result = RmcpLogBuffer.Read(
                            args.Value<long?>("after") ?? 0,
                            Math.Clamp(args.Value<int?>("limit") ?? RmcpLogBuffer.Capacity, 1, RmcpLogBuffer.Capacity));
                    } else if (op == "ping") {
                        result = new JObject { ["pid"] = _pid, ["port"] = Port };
                    } else {
                        var request = new Request(msg);
                        _queue.Enqueue(request);
                        result = await request.Tcs.Task;
                    }

                    response = new() {
                        ["id"] = id,
                        ["ok"] = true,
                        ["result"] = result,
                        ["ms"] = sw.ElapsedMilliseconds,
                    };
                } catch (Exception ex) {
                    response = new() {
                        ["id"] = id,
                        ["ok"] = false,
                        ["error"] = $"{ex.GetType().Name}: {ex.Message}",
                        ["trace"] = ex.StackTrace,
                        ["ms"] = sw.ElapsedMilliseconds,
                    };
                }

                try {
                    await writer.WriteLineAsync(response.ToString(Formatting.None));
                } catch {
                    break;
                    // noexcept
                }
            }
        }
    }

#endregion

#region Main thread

    // async void: ops that finish at once reply in this frame, the others (a script that awaits, play, screenshot) reply later
    // while the game and further requests keep running
    private async void Execute(Request request)
    {
        try {
            request.Tcs.SetResult(await Run(request.Msg));
        } catch (Exception ex) {
            request.Tcs.TrySetException(ex);
        }
    }

    private async Task<JToken?> Run(JObject msg)
    {
        var op = msg.Value<string>("op") ?? throw new ArgumentException("missing string 'op'");
        var args = msg["args"] as JObject ?? new JObject();

        return op switch {
            "hello" => Hello(),
            "state" => State(),
            "command" => Require(args, "cmd").EvaluateAsCommand(),
            "eval" => await Eval(Require(args, "code")),
            "play" => await Play(args.Value<string>("save")),
            "screenshot" => await Screenshot(args.Value<float?>("scale") ?? 0.5f),
            "load" => Load(Require(args, "source"), args.Value<string>("file"), args.Value<string>("name")),
            "unload" => Unload(Require(args, "name")),
            "quit" => Quit(),
            _ => throw new ArgumentException($"unknown op '{op}'"),
        };
    }

    private static string Require(JObject args, string key)
    {
        return args.Value<string>(key) ?? throw new ArgumentException($"missing arg '{key}'");
    }

    // what another mod hands us is serialized key by key and defensively: one Vector3 (self-referencing
    // "normalized") must not take hello down with it, or the whole instance vanishes from elin_instances
    private static readonly JsonSerializer _extraSerializer = JsonSerializer.Create(new() {
        ReferenceLoopHandling = ReferenceLoopHandling.Ignore,
        Converters = [new UnityAsText()],
    });

    private static void AddExtras(JObject target, string eventId)
    {
        var extras = new Dictionary<string, object?>();
        BaseModManager.PublishEvent(eventId, extras);
        foreach (var (key, value) in extras) {
            if (target.ContainsKey(key)) {
                continue;
            }

            try {
                var writer = new ShallowWriter(6);
                _extraSerializer.Serialize(writer, value);
                target[key] = Sanitize(writer.Token ?? JValue.CreateNull());
            } catch (Exception ex) {
                target[key] = $"<unserializable {value!.GetType().Name}: {ex.Message}>";
            }
        }
    }

    // Unity types serialize into property soup (Vector3.normalized recurses forever, a GameObject drags in its scene): use their text
    private sealed class UnityAsText : JsonConverter
    {
        public override bool CanRead => false;

        public override bool CanConvert(Type objectType)
        {
            return objectType.Namespace?.StartsWith("UnityEngine", StringComparison.Ordinal) == true;
        }

        public override void WriteJson(JsonWriter writer, object? value, JsonSerializer serializer)
        {
            writer.WriteValue(value?.ToString());
        }

        public override object ReadJson(JsonReader reader, Type objectType, object? existingValue, JsonSerializer serializer)
        {
            throw new NotSupportedException();
        }
    }

    // a mod handing over a Chara or similar would otherwise serialize half the game
    private sealed class ShallowWriter(int maxDepth) : JTokenWriter
    {
        public override void WriteStartObject()
        {
            Check();
            base.WriteStartObject();
        }

        public override void WriteStartArray()
        {
            Check();
            base.WriteStartArray();
        }

        private void Check()
        {
            if (Top >= maxDepth) {
                throw new JsonSerializationException($"nested deeper than {maxDepth} levels, pass plain data");
            }
        }
    }

    // JSON.parse on the bridge side turns integers beyond 2^53 into neighbours (a SteamID quietly changes); send them as text
    private static JToken Sanitize(JToken token)
    {
        switch (token) {
            case JValue { Type: JTokenType.Integer } v:
                var text = Convert.ToString(v.Value, CultureInfo.InvariantCulture)!;
                return long.TryParse(text, out var n) && Math.Abs(n) <= 1L << 53 ? v : new JValue(text);
            case JContainer container:
                foreach (var child in container.Children().ToArray()) {
                    var clean = Sanitize(child is JProperty p ? p.Value : child);
                    if (child is JProperty prop) {
                        prop.Value = clean;
                    } else if (!ReferenceEquals(clean, child)) {
                        child.Replace(clean);
                    }
                }

                return token;
            default:
                return token;
        }
    }

    private JObject Hello()
    {
        var hello = new JObject {
            ["pid"] = _pid,
            ["port"] = Port,
            ["version"] = ModInfo.Version,
            ["gameVersion"] = core?.version.GetText(),
            ["gameStarted"] = core?.IsGameStarted ?? false,
            ["sceneMode"] = core?.scene?.mode.ToString(),
            ["scripting"] = EScript.IsScriptingAvailable,
            ["headless"] = Application.isBatchMode,
            ["exe"] = Process.GetCurrentProcess().MainModule!.FileName,
            ["log"] = Application.consoleLogPath,
        };
        AddExtras(hello, HelloEvent);
        return hello;
    }

    private static JObject State()
    {
        var state = new JObject {
            ["gameStarted"] = core.IsGameStarted,
            ["sceneMode"] = core.scene?.mode.ToString(),
        };

        if (core.IsGameStarted) {
            var zone = EClass._zone;
            state["zone"] = new JObject {
                ["name"] = zone.ZoneFullName,
                ["uid"] = zone.uid,
                ["isRegion"] = zone.IsRegion,
            };

            var pc = EClass.pc;
            state["pc"] = new JObject {
                ["uid"] = pc.uid,
                ["name"] = pc.Name,
                ["x"] = pc.pos.x,
                ["z"] = pc.pos.z,
                ["hp"] = pc.hp,
                ["maxHp"] = pc.MaxHP,
                ["isDead"] = pc.isDead,
                ["held"] = pc.held?.Name,
                ["heldUid"] = pc.held?.uid,
                ["ai"] = pc.ai?.GetType().Name,
            };
        }

        AddExtras(state, StateEvent);
        return state;
    }

    private static async Task<JToken?> Eval(string code)
    {
        if (!EScript.IsScriptingAvailable) {
            throw new InvalidOperationException("scripting provider unavailable, is _ModdingKit loaded?");
        }

        var states = (Dictionary<string, EScriptState>)AccessTools.Field(typeof(EScriptState), "ScriptStates").GetValue(null);
        if (!states.TryGetValue(ScriptState, out var state)) {
            states[ScriptState] = state = new();
        }

        // EvaluateAsCsharp blocks the main thread until the script's task is done, so a script that awaits the game would
        // hang it. Calling the compiled script's entry point instead hands back that task.
        if (!_scripts.TryGetValue(code, out var entry)) {
            // on the first line, so the line numbers in compile errors stay the caller's; a directive must come first itself
            var source = code.TrimStart().StartsWith('#') ? code : $"using Cysharp.Threading.Tasks; {code}";
            entry = Assembly.Load(EScript.ScriptProvider.CompileScriptAssembly(source, typeof(EScriptState), true))
                .GetTypes()
                .SelectMany(t => t.GetMethods(AccessTools.all))
                .First(m => m.Name == "<Factory>");
            _scripts[code] = entry;
        }

        var result = await (Task<object?>)entry.Invoke(null, [new object?[] { state, null }]);
        return ToToken(await Unwrap(result));
    }

    // a script may return the task of an async call instead of awaiting it
    private static async Task<object?> Unwrap(object? result)
    {
        var type = result?.GetType();
        if (result is UniTask uniTask) {
            await uniTask;
            return null;
        }

        if (type is { IsGenericType: true } && type.GetGenericTypeDefinition() == typeof(UniTask<>)) {
            result = typeof(UniTaskExtensions).GetMethods()
                .First(m => m is { Name: nameof(UniTaskExtensions.AsTask), IsGenericMethod: true })
                .MakeGenericMethod(type.GetGenericArguments())
                .Invoke(null, [result]);
        }

        if (result is not STask task) {
            return result is UniTaskVoid ? null : result;
        }

        await task;
        // an async method without a result is a Task<VoidTaskResult> underneath
        var value = task.GetType().GetProperty("Result")?.GetValue(task);
        return value?.GetType().Name == "VoidTaskResult" ? null : value;
    }

    private static JToken? ToToken(object? result)
    {
        // the script has already run: whatever it returned must come back as a value, never as a conversion error
        // (char and IntPtr have no JSON type; longs beyond 2^53 and decimals lose digits in JSON.parse)
        return result switch {
            null => null,
            string s => s,
            bool or byte or sbyte or short or ushort or int or uint or float or double => new JValue(result),
            long l when Math.Abs(l) <= 1L << 53 => new JValue(l),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => result.ToString(),
        };
    }

    /// <summary>Enter a throwaway save: a new game, or a copy of the save with this id.</summary>
    private async Task<JToken?> Play(string? save)
    {
        // the listener is up before the title screen. With a limit: a wait left behind by a caller that gave up would
        // start a new game out of nowhere later on
        await UniTask.WaitUntil(() => core && core.ui && (core.ui.GetLayer<LayerTitle>() || core.IsGameStarted))
            .Timeout(TimeSpan.FromSeconds(60));

        string? source = null;
        if (!string.IsNullOrEmpty(save)) {
            source = new[] { CorePath.RootSave, CorePath.RootSaveCloud }
                .Select(root => root + save)
                .FirstOrDefault(dir => File.Exists($"{dir}/game.txt"));
            if (source is null) {
                var ids = GameIO.GetGameList(CorePath.RootSave).Concat(GameIO.GetGameList(CorePath.RootSaveCloud))
                    .Select(g => g.id)
                    .Where(id => id != ThrowawaySave)
                    .Distinct();
                throw new ArgumentException($"no save '{save}'. Saves: {string.Join(", ", ids)}");
            }

            if (save == ThrowawaySave) {
                throw new ArgumentException($"'{ThrowawaySave}' is the throwaway save itself, it is deleted before every elin_play");
            }
        }

        core.game?.Kill();
        LayerTitle.KillActor();
        GameIO.DeleteGame(ThrowawaySave, false);

        if (source is null) {
            Game.Create(ThrowawaySave);
            Tutorial.debugSkip = true;
            core.game!.StartNewGame();
        } else {
            IO.CopyDir(source, CorePath.RootSave + ThrowawaySave, dir => dir == "Temp");
            Game.Load(ThrowawaySave, false);
        }

        await UniTask.WaitUntil(() => core.IsGameStarted && EClass.pc is not null && EClass._map is not null)
            .Timeout(TimeSpan.FromSeconds(60));
        await UniTask.DelayFrame(5);
        return State();
    }

    private JToken Quit()
    {
        if (core && core.game is not null && Game.id == ThrowawaySave) {
            GameIO.DeleteGame(ThrowawaySave, false);
        }

        Application.Quit();
        return "quitting";
    }

    // Load and Unload follow EScriptLoader.TryLoadScript / TryUnloadScript step for step, except that they run the
    // EScriptLoad / EScriptUnload hooks themselves: EScriptLoader swallows a hook's exception into a log line that only
    // says "Exception has been thrown by the target of an invocation", so the caller would hear "loaded" for a dead patch.

    private static string Load(string source, string? file, string? name)
    {
        var label = file ?? "hotload.cs";
        name ??= $"hot_{Path.GetFileNameWithoutExtension(label)}_{DateTime.Now:HHmmssfff}";
        if (AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == name)) {
            throw new InvalidOperationException($"assembly '{name}' is already loaded and Mono cannot unload it, pick another name");
        }

        var bytes = EScript.ScriptProvider.CompileAssembly([(source, label)], name, true);

        // it compiles, so the version before it can go: both patches would be applied otherwise
        var replaced = "";
        if (file is not null && _hotFiles.TryGetValue(file, out var previous) && _hotLoaded.Contains(previous)) {
            replaced = $"replaced {Unload(previous)}\n";
        }

        var assembly = Assembly.Load(bytes);

        assembly.RegisterScript(name);
        _hotLoaded.Add(name);
        if (file is not null) {
            _hotFiles[file] = name;
        }

        var (ran, errors) = RunHook(assembly, "EScriptLoad");
        ClassCache.assemblies.Add(assembly.FullName);
        CommandRegistry.assemblies.Add(assembly);

        if (errors.Length > 0) {
            throw new InvalidOperationException(
                $"'{name}' is loaded but its EScriptLoad threw, so the patch is probably not applied. " +
                $"Fix it and load again under a new name.\n{errors}");
        }

        return replaced + (ran == 0
            ? $"{name}: loaded, no EScriptLoad() found so nothing ran (call new Harmony(\"some.id\").PatchAll(...) from a static EScriptLoad)"
            : $"{name}: loaded, ran EScriptLoad in {ran} type(s)");
    }

    private static string Unload(string name)
    {
        // only what came in through Load: unregistering a real mod would break its type lookups and console commands
        if (!_hotLoaded.Contains(name)) {
            throw new ArgumentException(
                $"'{name}' was not hot-loaded in this session. Hot-loaded: {(_hotLoaded.Count > 0 ? string.Join(", ", _hotLoaded) : "none")}");
        }

        var assembly = AppDomain.CurrentDomain.GetAssemblies().Last(a => a.GetName().Name == name);

        assembly.UnregisterScript();
        var (ran, errors) = RunHook(assembly, "EScriptUnload");
        ClassCache.assemblies.Remove(assembly.FullName);
        CommandRegistry.assemblies.Remove(assembly);
        _hotLoaded.Remove(name);

        if (errors.Length > 0) {
            throw new InvalidOperationException($"EScriptUnload of '{name}' threw, so the patch may still be applied:\n{errors}");
        }

        return ran == 0
            ? $"{name}: no EScriptUnload() found, nothing was undone; the assembly stays loaded until the game restarts"
            : $"{name}: ran EScriptUnload in {ran} type(s); the assembly stays loaded until the game restarts";
    }

    /// <summary>Invoke every static method with this name, collecting the real (inner) exception of each failure.</summary>
    private static (int ran, string errors) RunHook(Assembly assembly, string method)
    {
        var ran = 0;
        var errors = new StringBuilder();
        foreach (var hook in assembly.GetTypes().SelectMany(t => t.GetMethods(AccessTools.all)).Where(m => m.Name == method && m.IsStatic)) {
            ran++;
            try {
                hook.Invoke(null, null);
            } catch (Exception ex) {
                var inner = ex is TargetInvocationException { InnerException: { } e } ? e : ex;
                errors.AppendLine($"{hook.DeclaringType?.FullName}.{method}: {inner.GetType().Name}: {inner.Message}");
                errors.AppendLine(inner.StackTrace);
            }
        }

        return (ran, errors.ToString());
    }

    private static async Task<JToken?> Screenshot(float scale)
    {
        Texture2D? tex = null;
        RenderTexture? rt = null;
        try {
            scale = Mathf.Clamp(scale, 0.1f, 1f);
            var w = Mathf.Max(1, Mathf.RoundToInt(Screen.width * scale));
            var h = Mathf.Max(1, Mathf.RoundToInt(Screen.height * scale));
            rt = RenderTexture.GetTemporary(w, h, 24, RenderTextureFormat.ARGB32);

            if (Application.isBatchMode) {
                await Render(rt);
            } else {
                await UniTask.WaitForEndOfFrame(core);
                var screen = ScreenCapture.CaptureScreenshotAsTexture();
                Graphics.Blit(screen, rt);
                Destroy(screen);
            }

            // RGB24: the raw capture carries alpha, which makes the PNG larger and half-transparent in viewers
            var active = RenderTexture.active;
            RenderTexture.active = rt;
            tex = new(w, h, TextureFormat.RGB24, false);
            tex.ReadPixels(new(0, 0, w, h), 0, 0);
            tex.Apply();
            RenderTexture.active = active;

            return new JObject {
                ["png"] = Convert.ToBase64String(tex.EncodeToPNG()),
                ["width"] = w,
                ["height"] = h,
            };
        } finally {
            if (tex) {
                Destroy(tex);
            }

            if (rt) {
                RenderTexture.ReleaseTemporary(rt);
            }
        }
    }

    /// <summary>-batchmode has no frame to capture: render the game camera, then the UI, into a texture.</summary>
    private static async STask Render(RenderTexture rt)
    {
        // the map is drawn with Graphics.DrawMesh in LateUpdate and dropped again before the end of the frame
        await UniTask.Yield(PlayerLoopTiming.LastPreLateUpdate);

        var overlays = FindObjectsOfType<Canvas>()
            .Where(c => c.isRootCanvas && c.enabled && c.renderMode == RenderMode.ScreenSpaceOverlay)
            .OrderBy(c => c.sortingOrder)
            .ToArray();
        var cam = Camera.main;
        var target = cam ? cam.targetTexture : null;
        var go = new GameObject("rmcp ui camera");
        try {
            // the minimap and the like draw into textures the UI shows
            foreach (var other in Camera.allCameras.Where(c => c.targetTexture)) {
                other.Render();
            }

            if (cam) {
                cam.targetTexture = rt;
                cam.Render();
            }

            var ui = go.AddComponent<Camera>();
            ui.enabled = false;
            ui.orthographic = true;
            ui.targetTexture = rt;
            // nothing below the UI at the title screen
            ui.clearFlags = cam ? CameraClearFlags.Depth : CameraClearFlags.SolidColor;
            ui.backgroundColor = Color.black;
            foreach (var canvas in overlays) {
                var camera = canvas.worldCamera;
                canvas.renderMode = RenderMode.ScreenSpaceCamera;
                canvas.worldCamera = ui;
                ui.cullingMask = 1 << canvas.gameObject.layer;
                Canvas.ForceUpdateCanvases();
                ui.Render();
                ui.clearFlags = CameraClearFlags.Depth;
                canvas.worldCamera = camera;
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            }
        } finally {
            foreach (var canvas in overlays) {
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            }

            if (cam) {
                cam.targetTexture = target;
            }

            Destroy(go);
        }
    }

#endregion
}
