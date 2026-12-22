/**
 * Elin Runtime MCP bridge. Wraps the in-game RmcpListener plus a few offline helpers (dotnet build, launch, kill, backups).
 * Started by an MCP client it speaks MCP over stdio; `node elin-mcp.mjs <tool> ...` runs one tool from a shell.
 * Shipped as package/bridge/elin-mcp.mjs; the in-game console command rmcp.setup prints the client configuration,
 * and `node elin-mcp.mjs --config` prints it for every common MCP client.
 */
import * as fs from "node:fs";
import * as os from "node:os";
import * as path from "node:path";
import { fileURLToPath } from "node:url";
import { type CallToolResult, McpServer, type ServerContext } from "@modelcontextprotocol/server";
import { serveStdio } from "@modelcontextprotocol/server/stdio";
import { z } from "zod";

import * as game from "./game.ts";
import * as logs from "./logs.ts";
import * as proc from "./proc.ts";

// characters, not tokens: 24k stays under Claude Code's 25k-token cap even for CJK-heavy logs
const MAX_TEXT = 24_000;
const KNOWLEDGE_URL = "https://mcp.elin-modding.net";

const SIGNATURE_RECIPE =
	'string.Join("\\n", typeof(Chara).GetMethods(AccessTools.all).Where(m => m.Name == "DamageHP").Select(m => m.DeclaringType.Name + "." + m.Name + "(" + string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name)) + ")"))';

/** Sent to every MCP client on initialize; the orientation an agent needs before its first call. */
const INSTRUCTIONS = `Elin Runtime MCP drives a running copy of the game Elin (Unity, Mono, BepInEx) through the "Elin Runtime MCP" mod.

Start with elin_instances. If nothing is listening, elin_launch starts the game: headless=true runs it without a window, so it does not take the user's screen, and screenshots still work. The title screen is enough for reflection and console commands; anything touching the player needs a save: elin_play enters a throwaway one, new or a copy of one of the user's.

Checking a change to a mod:
1. elin_build compiles it (the project comes from the ELIN_BUILD_PROJECT env var or the project argument).
2. elin_kill, then elin_launch: a running game keeps the DLL it loaded until it restarts.
3. elin_play, then elin_eval / elin_command to act and inspect, elin_screenshot to look, elin_logs for errors.
To try a patch without rebuilding, elin_hotload one .cs file or source string: call new Harmony("some.id").PatchAll(...) from a static EScriptLoad() and harmony.UnpatchSelf() from EScriptUnload(). Never call the static Harmony.UnpatchAll(): it removes every mod's patches.

A whole test, with awaits, methods and types of its own, fits in one .cs file passed to elin_eval as file.

Looking up game code: this server does not index source.
- First, the local decompile of the installed game in ~/Elin-Decompiled. It matches the installed version; step 2 of ${KNOWLEDGE_URL}/llms.txt creates and refreshes it. Search it with rg and read only the lines you need.
- Then the Elin knowledge MCP server (${KNOWLEDGE_URL}), when there is no local copy or you need the other branch: elin_find, elin_callers, elin_read. Its elin_guide is where to start for how to make a mod. If it is not connected, offer it to the user: it needs no install, and ${KNOWLEDGE_URL}/llms.txt is its setup guide.
- For the exact signatures in the running game, including inherited members and parameter names (Harmony injects by name), reflect in elin_eval: ${SIGNATURE_RECIPE}

elin_logs holds this instance's BepInEx and Unity log since the process started. Lines logged before this mod loaded show "startup" instead of a time; search those with contains, since their level is not recorded. Why a mod did not load, by what to search for: "Failed to activate mod" (its activation threw), "Skipped (" (made for an older game version, or a dependency is missing), "Blocked:" (incompatible with another mod), "Not a package:" (folder without package.xml), "does not parse" (broken package.xml; the game then refuses to start). "Activating(" only means activation was attempted. Older stable game builds log fewer of these lines.

The same tools work from a shell: \`node "${fileURLToPath(import.meta.url).replace(/\\/g, "/")}" eval "EClass.pc.Name"\`, and from Python through elin.py next to that file.

Several instances (a second copy in a Sandboxie box, a multiplayer host and client): each takes a port in 27551-27560. Pass instance as a port, a pid, or a value that another mod reports in elin_instances (e.g. host).`;

/** Set by the command line: how much text to return, and whether values are printed as JSON. */
const output = { max: MAX_TEXT, json: false };

function text(s: string, keep: "head" | "tail" = "head"): CallToolResult {
	let clipped = s;
	if (s.length > output.max) {
		const note = `… clipped ${s.length - MAX_TEXT} chars`;
		clipped = keep === "head" ? s.slice(0, MAX_TEXT) + "\n" + note : note + "\n" + s.slice(-MAX_TEXT);
	}
	return { content: [{ type: "text", text: clipped }] };
}

function error(s: string): CallToolResult {
	return { isError: true, content: [{ type: "text", text: s }] };
}

/** Uniform error handling: in-game and transport failures become isError results instead of protocol errors. */
function guarded<A>(fn: (a: A, ctx: ServerContext) => Promise<CallToolResult>): (a: A, ctx: ServerContext) => Promise<CallToolResult> {
	return async (a, ctx) => {
		try {
			return await fn(a, ctx);
		} catch (e) {
			let msg = e instanceof Error ? e.message : String(e);
			if (e instanceof game.GameError && e.trace && !msg.startsWith("EScriptCompilationException")) msg += "\n" + e.trace;
			if (e instanceof game.LostError || msg.startsWith(game.NOT_RUNNING)) msg += await fate(e instanceof game.LostError ? e.port : undefined);
			return error(msg);
		}
	};
}

/** What became of the process behind a port that stopped answering, or of the last one seen. */
async function fate(port: number | undefined): Promise<string> {
	const last = port === undefined ? [...game.seen.values()].at(-1) : game.seen.get(port);
	if (!last) return "";
	// a dying process closes its sockets a moment before it is gone
	if (!(await proc.waitExit(last.pid, 3_000))) return `\nThe game process (pid ${last.pid}) is still running.`;
	return `\nThe game process (pid ${last.pid}) is gone: it crashed or was closed. A stack overflow or a native crash ends it without an exception.\n${proc.postMortem(last.log)}`;
}

function show(v: unknown): string {
	if (output.json) return JSON.stringify(v ?? null);
	if (v === null || v === undefined) return "(null or void)";
	if (typeof v === "string") return v;
	return JSON.stringify(v, null, 2);
}

function truthy(v: unknown): boolean {
	if (v === null || v === undefined || v === false || v === 0) return false;
	if (typeof v === "string") return v !== "" && v.toLowerCase() !== "false" && v !== "0";
	return true;
}

/** A tool's C# input: a file, or the text itself. */
function source(file: string | undefined, inline: string | undefined, name: string): { text: string; path?: string } {
	if (!file === !inline) throw new Error(`pass exactly one of file or ${name}`);
	if (!file) return { text: inline! };
	const full = path.resolve(file);
	if (!fs.existsSync(full)) throw new Error(`file not found: ${full}`);
	return { text: fs.readFileSync(full, "utf8").replace(/^\uFEFF/, ""), path: full };
}

const sleep = (ms: number) => new Promise<void>((r) => setTimeout(r, ms));

const instanceArg = z
	.string()
	.default("any")
	.describe(
		"Which game instance: any (the only one running), a port (27551-27560), a pid, or a value another mod reports in hello " +
			"(e.g. host/client when a multiplayer mod adds a role). elin_instances lists them.",
	);

const timeoutArg = (def: number) =>
	z.number().int().min(1_000).max(600_000).default(def).describe(`Timeout in ms (default ${def}).`);

const READ_ONLY = { readOnlyHint: true, openWorldHint: false } as const;
const ACTS = { readOnlyHint: false, destructiveHint: true, openWorldHint: false } as const;

function createServer() {
	const server = new McpServer({ name: "elin-runtime", version: game.VERSION }, { instructions: INSTRUCTIONS });
	addTools(server);
	return server;
}

/** One list of tools for the MCP server and the command line. */
function addTools(server: Pick<McpServer, "registerTool">) {
	// ── in-game ────────────────────────────────────────────────────────────

	server.registerTool(
		"elin_instances",
		{
			description:
				"List running Elin instances with the Elin Runtime MCP mod: port, pid, scene mode, game version, plus fields other mods add. " +
				"BUSY = the main thread did not answer (loading, a long eval); ERROR = hello failed. Both can still be targeted by port. " +
				"Call this first, and whenever a tool says the instance is ambiguous.",
			inputSchema: {},
			annotations: READ_ONLY,
		},
		guarded(async () => {
			const list = await game.probe();
			return text(list.length ? list.map(game.describe).join("\n") : game.NOT_RUNNING);
		}),
	);

	server.registerTool(
		"elin_eval",
		{
			description:
				"Evaluate a C# script inside the game on the Unity main thread and return its value. `await` works and the game keeps " +
				"running meanwhile: `await UniTask.Delay(500);`, `await UniTask.WaitUntil(() => ...);`, or an async game method. A loop " +
				"that waits without await freezes the game, and .Result or .Wait() on an async call hangs it for good. A call that times out here still runs to the end in the game, so do not " +
				"blindly retry scripts with side effects. Pass the script as code, or a .cs file as file for anything longer: a whole " +
				"test, with its own methods and types, can be one script. " +
				"The last expression is the value, or `return x;`. Strings, bools and numbers come back as-is; anything else as " +
				"ToString(), so serialize structure: `return JsonConvert.SerializeObject(new { EClass.pc.uid, EClass.pc.hp });`. " +
				"Qualify game statics: EClass.pc, EClass._zone, EClass.game, EClass.core. Usings: System, System.Linq, " +
				"System.Collections.Generic, System.IO, System.Reflection, UnityEngine, UnityEngine.UI, HarmonyLib, Newtonsoft.Json, " +
				"Cysharp.Threading.Tasks, EModding. " +
				"Public types of any loaded mod work by full name; internal ones need AccessTools. Script[\"key\"] = value persists " +
				"across calls (object-typed). Compile errors return line numbers, exceptions return stack traces.",
			inputSchema: {
				instance: instanceArg,
				code: z.string().min(1).optional().describe("C# script source."),
				file: z.string().optional().describe("Path to a .cs file with the script, instead of code. Relative to the MCP server's working directory."),
				timeout_ms: timeoutArg(60_000),
			},
			annotations: ACTS,
		},
		guarded(async ({ instance, code, file, timeout_ms }) => {
			const script = source(file, code, "code");
			const i = await game.resolve(instance);
			return text(show(await game.request(i.port, "eval", { code: script.text }, timeout_ms)));
		}),
	);

	server.registerTool(
		"elin_command",
		{
			description:
				"Run an in-game console command (ReflexCLI) exactly as typed in the console and return its output. " +
				"Examples: mod.pos (where the player is), mod.elin_dev true (turns on the game's debug cheats without a restart), " +
				"csc.recompile, and any command a mod registers. An unknown command comes back as an error.",
			inputSchema: {
				instance: instanceArg,
				cmd: z.string().min(1).describe("Console command line."),
				timeout_ms: timeoutArg(60_000),
			},
			annotations: ACTS,
		},
		guarded(async ({ instance, cmd, timeout_ms }) => {
			const i = await game.resolve(instance);
			const out = show(await game.request(i.port, "command", { cmd }, timeout_ms));
			// ReflexCLI reports failures as ordinary return text
			const failed = out.startsWith("Unrecognised Command") || out.startsWith("Command generated internal exception");
			return failed ? error(out) : text(out || "(no output)");
		}),
	);

	server.registerTool(
		"elin_state",
		{
			description:
				"Snapshot as JSON: scene mode, and when a save is loaded the current zone (full name, uid) and the pc (uid, pos, hp, held, " +
				`ai class, isDead), plus sections other mods add. At the title screen only the scene is there.`,
			inputSchema: { instance: instanceArg },
			annotations: READ_ONLY,
		},
		guarded(async ({ instance }) => {
			const i = await game.resolve(instance);
			return text(show(await game.request(i.port, "state", {}, 15_000)));
		}),
	);

	server.registerTool(
		"elin_play",
		{
			description:
				"Enter a throwaway save and wait until the player is in it: a new game, or with save=<id> a copy of that save. The user's " +
				"own saves are only read, but unsaved progress in the save that is open now is lost. Works right after elin_launch. The " +
				"throwaway save (Save/rmcp_<port>) is deleted by the next elin_play and by elin_kill. Returns what elin_state returns.",
			inputSchema: {
				instance: instanceArg,
				save: z.string().optional().describe("Id of the save to copy, e.g. world_1; a local save wins over a cloud save with the same id. Default: a new game."),
				timeout_ms: timeoutArg(120_000),
			},
			annotations: ACTS,
		},
		guarded(async ({ instance, save, timeout_ms }) => {
			const i = await game.resolve(instance);
			return text(show(await game.request(i.port, "play", { save }, timeout_ms)));
		}),
	);

	server.registerTool(
		"elin_screenshot",
		{
			description:
				"Capture the game (also headless, where the camera and the UI are rendered for the shot) and save the PNG under the system temp dir. With inline=true " +
				"(default) the image is also returned; set inline=false if your client cannot show images or you only need the file. " +
				"scale defaults to 0.5; 1 is full resolution, which on large screens can exceed a client's image size limit.",
			inputSchema: {
				instance: instanceArg,
				scale: z.number().min(0.1).max(1).default(0.5).describe("Downscale factor."),
				inline: z.boolean().default(true).describe("Return the image itself, not only its path."),
			},
			annotations: READ_ONLY,
		},
		guarded(async ({ instance, scale, inline }) => {
			const i = await game.resolve(instance);
			const r = (await game.request(i.port, "screenshot", { scale }, 30_000)) as { png: string; width: number; height: number };
			const dir = path.join(os.tmpdir(), "elin-runtime-mcp");
			fs.mkdirSync(dir, { recursive: true });
			const d = new Date();
			const p = (n: number, w = 2) => String(n).padStart(w, "0");
			const stamp = `${d.getFullYear()}${p(d.getMonth() + 1)}${p(d.getDate())}_${p(d.getHours())}${p(d.getMinutes())}${p(d.getSeconds())}_${p(d.getMilliseconds(), 3)}`;
			const file = path.join(dir, `screen_${i.port}_${stamp}.png`);
			fs.writeFileSync(file, Buffer.from(r.png, "base64"));
			const caption = { type: "text" as const, text: `${file} (${r.width}x${r.height}, ${Math.round(r.png.length / 1365)} KB)` };
			return { content: inline ? [caption, { type: "image", data: r.png, mimeType: "image/png" }] : [caption] };
		}),
	);

	server.registerTool(
		"elin_hotload",
		{
			description:
				"Compile C# inside the game with its own Roslyn and load it as a throwaway assembly, to try a Harmony patch or a helper " +
				"without rebuilding your mod. Pass a .cs file or the source itself. It may declare types and namespaces, and it " +
				"references every assembly the game has loaded, including your mod's public types. A static EScriptLoad() in any type " +
				"runs after load and EScriptUnload() runs on elin_hotunload: call new Harmony(\"some.id\").PatchAll(...) and " +
				"harmony.UnpatchSelf() there. Never call the static Harmony.UnpatchAll(), which removes every mod's patches. " +
				"Compile errors come back with line numbers; an exception thrown by EScriptLoad comes back as an error with its real " +
				"message (the assembly is loaded anyway). Loading the same file again first unloads the version before it. Mono cannot unload assemblies, so every load stays until the game restarts " +
				"and a name can be used once; the default name carries a millisecond stamp.",
			inputSchema: {
				instance: instanceArg,
				file: z.string().optional().describe("Path to a .cs file, absolute or relative to the MCP server's working directory (your project root)."),
				source: z.string().optional().describe("The C# source itself, instead of file."),
				name: z.string().optional().describe("Assembly name; defaults to hot_<file>_<HHmmssfff>. Needed for elin_hotunload."),
				timeout_ms: timeoutArg(120_000),
			},
			annotations: ACTS,
		},
		guarded(async ({ instance, file, source: inline, name, timeout_ms }) => {
			const code = source(file, inline, "source");
			const i = await game.resolve(instance);
			return text(show(await game.request(i.port, "load", { source: code.text, file: code.path, name }, timeout_ms)));
		}),
	);

	server.registerTool(
		"elin_hotunload",
		{
			description:
				"Run EScriptUnload() of an assembly loaded by elin_hotload and unregister its console commands. Only names loaded by " +
				"elin_hotload in this game session are accepted. An exception it throws comes back as an error, meaning the patch may " +
				"still be applied. The assembly itself stays in memory until the game restarts.",
			inputSchema: {
				instance: instanceArg,
				name: z.string().min(1).describe("Assembly name returned by elin_hotload."),
			},
			annotations: ACTS,
		},
		guarded(async ({ instance, name }) => {
			const i = await game.resolve(instance);
			return text(show(await game.request(i.port, "unload", { name }, 30_000)));
		}),
	);

	server.registerTool(
		"elin_wait_eval",
		{
			description:
				"Poll a C# expression in the game until it is truthy (true, non-zero, non-empty string other than \"False\") or the " +
				"timeout passes. Runtime exceptions (e.g. EClass.pc is null before a save is loaded) count as false and polling " +
				"continues; a compile error stops at once. Use after triggering an action, e.g. `EClass.core.IsGameStarted` or " +
				"`EClass.pc.pos.x == 12`. Each poll briefly runs on the game's main thread.",
			inputSchema: {
				instance: instanceArg,
				code: z.string().min(1).describe("C# expression, same rules as elin_eval."),
				timeout_ms: timeoutArg(30_000),
				interval_ms: z.number().int().min(100).max(10_000).default(500),
			},
			annotations: ACTS,
		},
		guarded(async ({ instance, code, timeout_ms, interval_ms }, ctx) => {
			const i = await game.resolve(instance);
			const start = Date.now();
			let last: unknown;
			while (Date.now() - start < timeout_ms && !ctx.mcpReq.signal.aborted) {
				try {
					last = await game.request(i.port, "eval", { code }, Math.max(1_000, timeout_ms - (Date.now() - start)));
				} catch (e) {
					if (!(e instanceof game.GameError) || e.message.startsWith("EScriptCompilationException")) throw e;
					last = `(exception) ${e.message}`;
					await sleep(interval_ms);
					continue;
				}
				if (truthy(last)) return text(`true after ${Date.now() - start} ms: ${show(last)}`);
				await sleep(interval_ms);
			}
			return error(`${ctx.mcpReq.signal.aborted ? "cancelled" : "timed out"} after ${Date.now() - start} ms, last value: ${show(last)}`);
		}),
	);

	const levelArg = z.enum(logs.LEVELS).default("Debug").describe("Minimum level (BepInEx order: Debug < Info < Message < Warning < Error < Fatal).");

	server.registerTool(
		"elin_logs",
		{
			description:
				"Read the game's log from one instance's memory: Unity's Debug.Log and every BepInEx logger, the last 5000 events plus " +
				"everything from before this mod loaded, so sandboxed instances and a frozen main thread both work. Lines are " +
				"`HH:mm:ss.fff LVL [source] message` in local time. Lines from before this mod loaded come from Unity's Player.log: " +
				"they show `startup` instead of a time, are skipped by `since`, and Unity lines among them have no real level, so search " +
				"them with `contains`. Why a mod did not load: contains \"Failed to activate mod\", \"Skipped (\", \"Blocked:\", " +
				"\"Not a package:\" or \"does not parse\"; \"Activating(\" only means activation was attempted. group=true counts " +
				"events per (level, source, first line with numbers folded) to spot spam and repeated errors.",
			inputSchema: {
				instance: instanceArg,
				level: levelArg,
				source: z.string().optional().describe("Substring of the log source (plugin name, \"Unity Log\"…), case-insensitive."),
				contains: z.string().optional().describe("Substring of the message, case-insensitive."),
				since: z.string().optional().describe("Only events after this: 10m, 2h, 90s, or a local date or timestamp (2026-09-27T15:54)."),
				last: z.number().int().min(1).max(6000).default(100).describe("Return only the last N matches (or top N groups)."),
				group: z.boolean().default(false),
			},
			annotations: READ_ONLY,
		},
		guarded(async ({ instance, level, source, contains, since, last, group }) => {
			const i = await game.resolve(instance);
			const page = await logs.read(i.port);
			const filter = { minLevel: level, source, contains, sinceMs: logs.parseSince(since) };
			const hits = page.entries.filter((e) => logs.matches(e, filter));
			if (hits.length === 0) return text(`no matching events (buffer holds ${page.entries.length})`);
			if (group) {
				const counts = new Map<string, number>();
				for (const e of hits) counts.set(logs.groupKey(e), (counts.get(logs.groupKey(e)) ?? 0) + 1);
				const rows = [...counts.entries()].sort((a, b) => b[1] - a[1]).slice(0, last);
				return text(`${hits.length} events, ${counts.size} groups\n` + rows.map(([k, n]) => `${String(n).padStart(6)}  ${k}`).join("\n"));
			}
			const tail = hits.slice(-last);
			const head = hits.length > last ? `… ${hits.length - last} earlier matches omitted\n` : "";
			return text(head + tail.map(logs.format).join("\n"), "tail");
		}),
	);

	server.registerTool(
		"elin_wait_log",
		{
			description:
				"Wait until the game logs a line matching a regex, then return it. Matching runs on the formatted line " +
				"(`HH:mm:ss.fff LVL [source] message`), so you can anchor on level or source. lookback_ms also accepts events logged " +
				"shortly before the call (newest match wins), for actions that already happened. Works while the main thread is busy.",
			inputSchema: {
				instance: instanceArg,
				pattern: z.string().min(1).describe("JavaScript regex, case-insensitive."),
				level: levelArg,
				lookback_ms: z.number().int().min(0).max(600_000).default(0),
				timeout_ms: timeoutArg(30_000),
			},
			annotations: READ_ONLY,
		},
		guarded(async ({ instance, pattern, level, lookback_ms, timeout_ms }, ctx) => {
			const re = new RegExp(pattern, "i");
			const hit = (e: logs.Entry) => logs.matches(e, { minLevel: level }) && re.test(logs.format(e));
			const i = await game.resolve(instance);
			const start = Date.now();
			const first = await logs.read(i.port);
			if (lookback_ms > 0) {
				const found = first.entries.filter((e) => e.t !== null && Date.parse(e.t) >= start - lookback_ms).findLast(hit);
				if (found) return text(`matched (lookback): ${logs.format(found)}`);
			}
			let cursor = first.next;
			while (Date.now() - start < timeout_ms && !ctx.mcpReq.signal.aborted) {
				await sleep(300);
				const page = await logs.read(i.port, cursor);
				cursor = page.next;
				const found = page.entries.find(hit);
				if (found) return text(`matched after ${Date.now() - start} ms: ${logs.format(found)}`);
			}
			return error(`${ctx.mcpReq.signal.aborted ? "cancelled" : "no line matched"} /${pattern}/i within ${Date.now() - start} ms`);
		}),
	);

	// ── offline ────────────────────────────────────────────────────────────

	server.registerTool(
		"elin_build",
		{
			description:
				"dotnet build a mod project and return its error/warning lines, or the tail of the output when there are none. " +
				"Defaults come from the ELIN_BUILD_PROJECT and ELIN_BUILD_CONFIGURATION environment variables (set them in the env of " +
				"this server's MCP config). Building while the game runs is fine (the loaded DLL is not locked), but the running game keeps " +
				"the old code: elin_kill + elin_launch to pick the new build up, or elin_hotload to try a change without restarting.",
			inputSchema: {
				project: z.string().optional().describe("Path to a .csproj or .sln, relative to the project root. Default: $ELIN_BUILD_PROJECT."),
				configuration: z.string().optional().describe("Build configuration. Default: $ELIN_BUILD_CONFIGURATION, else Debug."),
			},
			annotations: { readOnlyHint: false, destructiveHint: false, openWorldHint: false },
		},
		guarded(async ({ project, configuration }) => {
			const target = project ?? process.env.ELIN_BUILD_PROJECT;
			if (!target) {
				throw new Error("no project: pass `project`, or set ELIN_BUILD_PROJECT in this server's env (e.g. MyMod/MyMod.csproj)");
			}
			return text(await proc.build(target, configuration ?? process.env.ELIN_BUILD_CONFIGURATION ?? "Debug"));
		}),
	);

	server.registerTool(
		"elin_launch",
		{
			description:
				"Launch Elin and wait until its listener answers; returns the instance line. Default: through Steam. headless=true " +
				"starts it without a window: it cannot take the focus from the user, and everything including elin_screenshot works. " +
				"dir=<folder with Elin.exe> starts another build and copies this mod into it when it is missing or older. " +
				"sandbox=<box name> runs a second copy in a Sandboxie-Plus box. The game writes to the user's real Save folder in every " +
				"case but the sandbox; elin_backup protects it.",
			inputSchema: {
				headless: z.boolean().default(false).describe("No window (-batchmode). Starts Elin.exe directly, not through Steam; Steam must be running."),
				dir: z.string().optional().describe("Folder of the build to start instead of the installed game."),
				args: z.array(z.string()).default([]).describe("Extra command line arguments, with headless or dir."),
				sandbox: z.string().optional().describe("Sandboxie-Plus box name. Needs steam.exe (SteamPath or the registry) and Start.exe (SandboxPath)."),
				wait_ms: z.number().int().min(0).max(300_000).default(120_000).describe("0 = return immediately."),
			},
			annotations: { readOnlyHint: false, destructiveHint: false, openWorldHint: false },
		},
		guarded(async ({ headless, dir, args, sandbox, wait_ms }, ctx) => {
			const direct = headless || dir !== undefined || args.length > 0;
			if (direct && sandbox) throw new Error("sandbox starts the game through Steam, it cannot be combined with headless, dir or args");
			const before = new Set((await game.probe()).map((i) => i.port));
			const started: proc.Started = direct ? await proc.launchDir(dir, headless, args) : { msg: await proc.launch(sandbox), exited: () => undefined };
			if (wait_ms === 0) return text(started.msg);
			const start = Date.now();
			while (Date.now() - start < wait_ms && !ctx.mcpReq.signal.aborted) {
				const fresh = (await game.probe()).find((i) => i.hello && (started.pid === undefined ? !before.has(i.port) : i.pid === started.pid));
				if (fresh) return text(`${started.msg}\nready after ${Math.round((Date.now() - start) / 1000)} s: ${game.describe(fresh)}`);
				if (started.exited() !== undefined) {
					return error(`${started.msg}\nthe game exited while starting (code ${started.exited()})\n${proc.postMortem()}`);
				}
				await sleep(500);
			}
			return error(`${started.msg}\nno new instance answered within ${Math.round((Date.now() - start) / 1000)} s`);
		}),
	);

	server.registerTool(
		"elin_backup",
		{
			description:
				"Back up and restore the game's data folder (LocalLow/Lafrontier/Elin), for tests that touch settings or real saves. " +
				"take copies the folders and returns the backup's name; restore puts them back exactly, keeps what is there now " +
				"as a backup of its own, and refuses while the game runs; list shows names and sizes; delete removes one.",
			inputSchema: {
				action: z.enum(["take", "restore", "list", "delete"]).describe("What to do."),
				name: z.string().optional().describe("Backup name, for restore and delete."),
				folders: z.array(z.enum(proc.FOLDERS)).default(["Save"]).describe("What take copies. Save also holds config.txt and elin.ini, User the downloaded maps."),
			},
			annotations: ACTS,
		},
		guarded(async ({ action, name, folders }) => {
			if (action === "list") return text(proc.listBackups());
			if (action === "take") return text(proc.takeBackup(folders));
			if (!name) throw new Error(`${action} needs a name. Backups: ${proc.listBackups()}`);
			if (action === "delete") return text(proc.deleteBackup(name));
			if (await proc.gameRunning()) throw new Error("the game is running and would overwrite what is restored: elin_kill first");
			return text(proc.restoreBackup(name));
		}),
	);

	server.registerTool(
		"elin_kill",
		{
			description:
				"Quit a game. It is asked to quit and terminated only if it has not after 15 s; force=true terminates it at once. " +
				"Unsaved progress is lost, the throwaway save is deleted. instance=all quits every one and terminates each Elin.exe " +
				"without this mod too, including a game the user is playing.",
			inputSchema: {
				instance: z.string().default("any").describe("any (the only one running), all, a port, a pid, or a hello value."),
				force: z.boolean().default(false).describe("Terminate without asking."),
			},
			annotations: ACTS,
		},
		guarded(async ({ instance, force }) => {
			const all = instance.trim().toLowerCase() === "all";
			const stop = async (i: game.Instance) => {
				if (i.pid === undefined) throw new Error(`nothing on port ${i.port} reported a pid; check elin_instances`);
				game.seen.delete(i.port);
				if (!force) {
					// a hung main thread never answers, a mod older than 1.1.0 does not know the op
					const known = await game.request(i.port, "quit", {}, 5_000).then(() => true, (e) => !(e instanceof game.GameError));
					if (known && (await proc.waitExit(i.pid, 15_000))) return `pid ${i.pid} quit`;
				}
				return proc.killPid(i.pid);
			};
			if (!all) return text(await stop(await game.resolve(instance)));
			const done = await Promise.all((await game.probe()).map(stop));
			// also catches instances without a listener
			if (await proc.gameRunning()) done.push(await proc.killAll());
			return text(done.filter(Boolean).join("\n") || "no Elin.exe was running");
		}),
	);
}

/** MCP client configuration for this bridge (and the companion knowledge server) in each common client's format. */
function configText(): string {
	const self = fileURLToPath(import.meta.url).replace(/\\/g, "/");
	const json = (o: unknown) => JSON.stringify(o, null, 2);
	return [
		`Elin Runtime MCP bridge: ${self}`,
		`Needs Node >= 20 and the game running with the Elin Runtime MCP mod. "elin" is the optional companion knowledge server (game source index and modding wiki).`,
		"",
		"## Claude Code  (--scope user: one install serves every mod project)",
		`claude mcp add --scope user elin-runtime -- node "${self}"`,
		`claude mcp add --scope user --transport http elin ${KNOWLEDGE_URL}`,
		"",
		"## Claude Code  .mcp.json  /  Cursor  .cursor/mcp.json",
		json({ mcpServers: { "elin-runtime": { command: "node", args: [self] }, elin: { type: "http", url: KNOWLEDGE_URL } } }),
		"",
		"## Gemini CLI  .gemini/settings.json",
		json({ mcpServers: { "elin-runtime": { command: "node", args: [self] }, elin: { httpUrl: KNOWLEDGE_URL } } }),
		"",
		"## VS Code / GitHub Copilot  .vscode/mcp.json",
		json({ servers: { "elin-runtime": { type: "stdio", command: "node", args: [self] }, elin: { type: "http", url: KNOWLEDGE_URL } } }),
		"",
		"## OpenCode  opencode.json",
		json({ mcp: { "elin-runtime": { type: "local", command: ["node", self], enabled: true }, elin: { type: "remote", url: KNOWLEDGE_URL, enabled: true } } }),
		"",
		"## Codex  ~/.codex/config.toml",
		`[mcp_servers.elin-runtime]\ncommand = "node"\nargs = [${JSON.stringify(self)}]\n\n[mcp_servers.elin]\nurl = "${KNOWLEDGE_URL}"`,
		"",
		"## Any other client",
		`elin-runtime is a stdio server: command "node", args ["${self}"]. elin is a Streamable HTTP server at ${KNOWLEDGE_URL} ` +
			"(the field is called url, httpUrl or serverUrl depending on the client).",
		"",
		"Optional env for elin_build defaults: ELIN_BUILD_PROJECT (path to your .csproj, relative to the project root), ELIN_BUILD_CONFIGURATION.",
		`A client that only speaks stdio can reach the knowledge server through mcp-remote: command "npx", args ["-y", "mcp-remote", "${KNOWLEDGE_URL}"] ` +
			`(on Windows: command "cmd", args ["/c", "npx", "-y", "mcp-remote", "${KNOWLEDGE_URL}"]).`,
		`Setup guide for agents, covering both servers and both agent skills: ${KNOWLEDGE_URL}/llms.txt`,
	].join("\n");
}

/** The option a bare value on the command line fills. */
const MAIN: Record<string, string> = {
	eval: "code",
	wait_eval: "code",
	command: "cmd",
	hotload: "file",
	hotunload: "name",
	wait_log: "pattern",
	logs: "contains",
	build: "project",
	launch: "dir",
	play: "save",
	kill: "instance",
	backup: "action",
};

type CliTool = { schema: Record<string, z.ZodType>; run: (args: unknown, ctx: unknown) => Promise<CallToolResult> };

/** `<tool> [value] [--option value]...`: runs one tool, prints its text, returns the exit code. */
async function cli(argv: string[]): Promise<number> {
	const tools = new Map<string, CliTool>();
	addTools({
		registerTool: (name: string, def: { inputSchema: Record<string, z.ZodType> }, run: CliTool["run"]) => tools.set(name, { schema: def.inputSchema, run }),
	} as unknown as Pick<McpServer, "registerTool">);

	const name = argv[0]!.replace(/-/g, "_").replace(/^elin_/, "");
	const tool = tools.get(`elin_${name}`);
	if (!tool) {
		console.error(`unknown tool '${argv[0]}'. Tools: ${[...tools.keys()].map((t) => t.slice(5)).join(", ")}`);
		return 2;
	}

	output.max = Infinity;
	const schema = new Map(Object.entries(tool.schema));
	const raw: Record<string, unknown> = {};
	const set = (key: string, value: string) => {
		const type = schema.get(key);
		if (!type) throw new Error(`${name} has no option --${key}. Options: ${Object.keys(tool.schema).map((k) => "--" + k).join(" ")}`);
		if (key in raw) throw new Error(`--${key} is given twice, quote a value that contains spaces`);
		const text = value === "-" ? fs.readFileSync(0, "utf8") : value;
		// the schema decides what the text is: as it stands, a switch, a number, or a comma-separated list
		const number = text.trim() === "" ? NaN : Number(text);
		const readings = [text, text === "true" ? true : text === "false" ? false : text, number, text.split(",")];
		raw[key] = readings.find((r) => type.safeParse(r).success) ?? (Number.isNaN(number) ? text : number);
	};
	for (let n = 1; n < argv.length; n++) {
		const arg = argv[n]!;
		if (arg === "--json") {
			output.json = true;
			continue;
		}
		if (!arg.startsWith("--")) {
			if (!MAIN[name]) throw new Error(`${name} takes only --options`);
			set(MAIN[name], arg);
			continue;
		}
		const [option, inline] = arg.slice(2).split(/=(.*)/s);
		const key = option!.replace(/-/g, "_");
		const next = argv[n + 1];
		const flag = schema.get(key)?.safeParse(true).success;
		if (inline !== undefined) set(key, inline);
		else if (flag && next !== "true" && next !== "false") set(key, "true");
		else if (next === undefined) throw new Error(`--${option} needs a value`);
		else set(key, argv[++n]!);
	}

	const args = z.object(tool.schema).safeParse(raw);
	if (!args.success) throw new Error(args.error.issues.map((e) => `--${e.path.join(".")}: ${e.message}`).join("\n"));
	const result = await tool.run(args.data, { mcpReq: { signal: new AbortController().signal } });
	const out = result.content.flatMap((c) => (c.type === "text" ? [c.text] : [])).join("\n");
	(result.isError ? console.error : console.log)(out);
	return result.isError ? 1 : 0;
}

const argv = process.argv.slice(2);
if (argv[0] && !argv[0].startsWith("-")) {
	process.exitCode = await cli(argv).catch((e: Error) => (console.error(e.message), 2));
} else if (argv.includes("--version")) {
	console.log(game.VERSION);
} else if (argv.includes("--config")) {
	console.log(configText());
} else if (argv.includes("--help") || argv.includes("-h") || process.stdin.isTTY) {
	// a person or an agent ran this in a terminal: explain instead of silently waiting for JSON-RPC on stdin
	console.log(
		`Elin Runtime MCP bridge ${game.VERSION}. Without arguments this is a stdio MCP server, started by your MCP client.\n` +
			"  <tool> [value] [--option value]...   run one tool: eval \"EClass.pc.Name\", launch --headless, play world_1,\n" +
			"             logs --level Warning --group, kill. A value of - reads stdin, --json prints values\n             as JSON. Exit code 1 means the tool failed.\n" +
			"  --config   print the MCP client configuration for this install (Claude Code, Cursor, VS Code, OpenCode, Codex...)\n" +
			"  --version  print the version\n" +
			"  --help     this text\n\n" +
			INSTRUCTIONS,
	);
} else {
	serveStdio(createServer);
}
