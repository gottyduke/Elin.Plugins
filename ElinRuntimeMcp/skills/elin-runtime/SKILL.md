---
name: elin-runtime
description: Use when testing, debugging or inspecting an Elin mod inside the running game, when tools like elin_instances, elin_eval, elin_hotload or elin_logs are available, when an Elin Harmony patch compiles but has not been seen to fire, or when an Elin mod fails to load or behaves differently in game than expected.
---

# Elin Runtime

The **Elin Runtime MCP** mod runs a listener inside the game, and its `elin-runtime` MCP server turns that into tools. The running game is the ground truth: a change is done when you have watched it work in the game, not when it compiles.

Full reference: `README.md` in the mod folder, also at <https://github.com/gottyduke/Elin.Plugins/tree/master/ElinRuntimeMcp>. For "how do I make X" and for reading the game's source, the companion skill is `elin-modding` (<https://github.com/Elin-Modding-Resources/Elin.MCP/tree/main/skills>). Setup for both servers and both skills is at <https://mcp.elin-modding.net/llms.txt>.

## Which tools you have

| Server | Tools | If missing |
|---|---|---|
| `elin-runtime` (local, this mod) | `elin_instances`, `elin_eval`, `elin_wait_eval`, `elin_command`, `elin_state`, `elin_play`, `elin_screenshot`, `elin_hotload`, `elin_hotunload`, `elin_logs`, `elin_wait_log`, `elin_build`, `elin_launch`, `elin_kill`, `elin_backup` | Follow <https://mcp.elin-modding.net/llms.txt>, which the knowledge server's `elin_setup` tool also returns. It installs the mod from its GitHub release when it is missing and connects it. The client needs Node.js 20+ and the entry printed by `node "<mod folder>/bridge/elin-mcp.mjs" --config`. You cannot add an MCP server to your own running session, but every tool also runs from a shell: `node "<mod folder>/bridge/elin-mcp.mjs" eval "EClass.pc.Name"`. `--help` explains the form, and `bridge/elin.py` does the same for Python. Do not write a client of your own. |
| `elin` (remote knowledge server, <https://mcp.elin-modding.net>) | `elin_guide`, `elin_find`, `elin_outline`, `elin_callers`, `elin_read`, `elin_strings`, `elin_versions`, … | Recommended. It needs no install. The same `--config` output and the same setup page include it. |

Start with `elin_instances`. If nothing is listening, `elin_launch headless=true` starts the game without a window and waits for it. Prefer it to a window, which takes the user's screen. `dir` starts another build.

## From change to evidence

1. `elin_build` compiles the mod (`project` argument, or `ELIN_BUILD_PROJECT` from the server's env).
2. `elin_kill`, then `elin_launch`. The game keeps the DLL it loaded at startup until it restarts. `elin_hotload` cannot swap in a built DLL; it compiles `.cs` source.
3. `elin_play` when the code path needs a player or a zone, which is most of them. It enters a new throwaway game, or a copy of a save with `save="<id>"`, and never writes to the user's saves. Unsaved progress in a save that is open is lost, so ask before using it in a game the user is playing. The title screen is enough for reflection and console commands.
4. Trigger the code path with `elin_eval` or `elin_command`. Then confirm with `elin_wait_log` on a line your code logs, `elin_eval` reading the resulting state, or `elin_screenshot` for anything visual.
5. Run `elin_logs level="Warning" group=true` before reporting success. `elin_kill` when you are done.

The game writes its settings into the user's `Save` folder whatever save is loaded. When a test changes settings, `elin_backup action="take"` first and `action="restore"` after `elin_kill`.

## Trying a patch without rebuilding

`elin_hotload file="Probe.cs"` (or `source="..."`) compiles the code with the game's Roslyn. It can use every loaded assembly, including the public types of the user's mod.

```csharp
using HarmonyLib;

public static class Probe
{
    private static readonly Harmony _harmony = new("probe.die");
    public static void EScriptLoad() => _harmony.PatchAll(typeof(Probe).Assembly);
    public static void EScriptUnload() => _harmony.UnpatchSelf();
}

[HarmonyPatch(typeof(Chara), nameof(Chara.Die))]
internal static class ProbeDie
{
    [HarmonyPrefix]
    internal static void Log(Chara __instance) => UnityEngine.Debug.Log($"[probe] Die: {__instance.Name}");
}
```

- To retry after a fix, `elin_hotload` the same file again. The old version is unloaded first. After inline `source`, `elin_hotunload` the old name yourself (it is in the reply).
- To undo a patch, call `UnpatchSelf()` on your own `Harmony` instance. The static `Harmony.UnpatchAll()` strips every mod's patches.
- If `elin_hotload` returns an error from `EScriptLoad`, treat the patch as not applied.

## elin_eval rules

- The script runs on the main thread. `await` works and the game keeps running: `await UniTask.WaitUntil(() => ...).Timeout(TimeSpan.FromSeconds(5));`, or an async game method. A loop that waits without `await` freezes the game, and `.Result` or `.Wait()` hangs it for good.
- Put a test of more than a few lines into one `.cs` file and pass it as `file`. A script can declare methods and types, so setup, action, waits, and checks fit in one call:

  ```csharp
  var log = new List<string>();
  void Check(string what, bool ok) => log.Add($"{(ok ? "ok  " : "FAIL")} {what}");
  var t = ThingGen.Create("sword"); EClass.pc.Pick(t);
  Check("picked up", t.parent == EClass.pc);
  return string.Join("\n", log);
  ```
- To click a button from code without a focused window, set `EInput.skipFrame = 0;` first.
- A call that times out still finishes in the game, so check state before retrying anything with side effects.
- Qualify game statics: `EClass.pc`, `EClass._zone`, `EClass.game`, `EClass.core`.
- Return `JsonConvert.SerializeObject(...)` for structured results. Anything else non-primitive comes back as `ToString()`.
- Internal types need `AccessTools` or reflection. `Task` is Elin's own AI class; write `System.Threading.Tasks.Task` for the BCL one.
- `Script["key"] = value` keeps a value between calls.

## Looking up game code

This server does not index source. Look things up in this order:

1. **The local decompile** in `~/Elin-Decompiled`. It is built from the installed game, so it matches the running version. Step 2 of <https://mcp.elin-modding.net/llms.txt> creates and refreshes it, and the `elin-modding` skill covers checking that it is current and searching it.
2. **The knowledge server**, when you cannot build a local copy or need the branch the user does not run. `elin_guide` answers how to make something; `elin_find`, `elin_callers`, `elin_read` and `elin_strings` search its online index.

To confirm a signature in the running game, including inherited overloads and the parameter names Harmony binds by, reflect in `elin_eval`:
`string.Join("\n", typeof(Chara).GetMethods(AccessTools.all).Where(m => m.Name == "DamageHP").Select(m => m.DeclaringType.Name + "." + m.Name + "(" + string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name)) + ")"))`

Locate before you read. `Chara.cs` is about 67k tokens and `Card.cs` about 45k. Search for the member with `rg -n`, then read about 60 lines around the hit.

## When a mod does not load

The loader logs its decisions before this mod starts. Those lines show `startup` instead of a time and have no reliable level, so search them with `elin_logs contains="..."`:

| Search for | Meaning |
|---|---|
| `Failed to activate mod` | Activation threw. The line has the mod title and the reason. |
| `Skipped (` | Made for an older game version, or a dependency is missing. |
| `Blocked:` | Incompatible with another installed mod. |
| `Not a package:` / `No <id> in package.xml` | Missing `package.xml`, or one without `<id>`. |
| `does not parse` | Broken `package.xml`. The game refuses to start. |
| `Activating(` | Activation was attempted. It can still have failed. |

Older stable builds log fewer of these. Then read `Player.log`, which sits next to the game's `Save` folder.

## Common mistakes

| Mistake | Do instead |
|---|---|
| Testing right after `elin_build` | `elin_kill` and `elin_launch` first |
| Patch compiles, so it is reported as working | Trigger it and see its log line or effect |
| Patch loads but never fires | Search the call sites in the local decompile (`rg -n "\bName\("`, or `elin_callers`) to check the method runs on that path; reflect to check the overload and parameter names |
| Calling `elin_eval` on player state at the title screen | `elin_play` first |
| Reading a whole decompiled file | `rg -n` for the member, read a slice |
| Loading the user's save to test in it | Most zone changes autosave. `elin_play save="<id>"` works on a copy. |
| Judging a popup by a headless screenshot | IMGUI windows (`OnGUI`) are not in it. Launch with a window for those. |
| `elin_instances` shows `BUSY` | The main thread is loading or running a long eval. Wait, or target by port. `elin_logs` still works. |
