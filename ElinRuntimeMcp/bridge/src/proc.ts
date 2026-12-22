/** Build / launch / kill helpers. Everything here runs outside the game. */
import { spawn } from "node:child_process";
import * as fs from "node:fs";
import * as os from "node:os";
import * as path from "node:path";
import { fileURLToPath } from "node:url";

export const STEAM_APP = "2135150";

export function run(cmd: string, args: string[], opts: { cwd?: string; timeoutMs?: number } = {}): Promise<{ code: number | null; out: string }> {
	return new Promise((resolve, reject) => {
		const child = spawn(cmd, args, { cwd: opts.cwd, windowsHide: true, shell: false });
		let out = "";
		child.stdout.on("data", (d: Buffer) => (out += d.toString()));
		child.stderr.on("data", (d: Buffer) => (out += d.toString()));
		const timer = opts.timeoutMs
			? setTimeout(() => {
					child.kill();
					reject(new Error(`'${cmd} ${args.join(" ")}' timed out after ${opts.timeoutMs}ms\n${out}`));
				}, opts.timeoutMs)
			: null;
		child.on("error", (e) => {
			if (timer) clearTimeout(timer);
			reject(e);
		});
		child.on("close", (code) => {
			if (timer) clearTimeout(timer);
			resolve({ code, out });
		});
	});
}

export async function build(project: string, configuration: string): Promise<string> {
	const abs = path.resolve(project);
	if (!fs.existsSync(abs)) throw new Error(`project not found: ${abs}`);
	const { code, out } = await run("dotnet", ["build", abs, "-c", configuration, "--nologo", "-v", "q", "-clp:NoSummary"], {
		timeoutMs: 600_000,
	});
	const lines = out.split(/\r?\n/).map((l) => l.trim()).filter(Boolean);
	const diags = [...new Set(lines.filter((l) => /(error|warning) [A-Z]+\d+/.test(l)))];
	const head = code === 0 ? `build ${path.basename(abs)} ${configuration}: OK` : `build ${path.basename(abs)} ${configuration}: FAILED (exit ${code})`;
	const body = diags.length ? diags.join("\n") : lines.slice(-15).join("\n");
	return `${head}\n${body}`;
}

async function steamExe(): Promise<string | null> {
	if (process.env.SteamPath) {
		const exe = path.join(process.env.SteamPath, "steam.exe");
		if (fs.existsSync(exe)) return exe;
	}
	const { out } = await run("reg", ["query", "HKCU\\Software\\Valve\\Steam", "/v", "SteamExe"], { timeoutMs: 10_000 }).catch(() => ({ out: "" }));
	const m = /SteamExe\s+REG_SZ\s+(.+)/.exec(out);
	return m ? path.normalize(m[1]!.trim()) : null;
}

/** Launch through Steam; with a box name, inside that Sandboxie-Plus sandbox (for a second instance). */
export async function launch(sandbox: string | undefined): Promise<string> {
	const url = `steam://rungameid/${STEAM_APP}`;
	const steam = await steamExe();

	if (!sandbox) {
		if (steam) spawn(steam, [url], { detached: true, stdio: "ignore", windowsHide: true }).unref();
		else spawn("cmd", ["/c", "start", "", url], { detached: true, stdio: "ignore", windowsHide: true }).unref();
		return `launched ${url}`;
	}

	if (!steam) throw new Error("steam.exe not found (set SteamPath), a sandboxed launch needs it");
	const start = path.join(process.env.SandboxPath ?? "C:\\Program Files\\Sandboxie-Plus", "Start.exe");
	if (!fs.existsSync(start)) throw new Error(`Sandboxie Start.exe not found at ${start} (set SandboxPath)`);
	spawn(start, [`/box:${sandbox}`, steam, url], { detached: true, stdio: "ignore", windowsHide: true }).unref();
	return `launched ${url} in Sandboxie box ${sandbox}`;
}

const LOCAL_LOW = path.join(os.homedir(), "AppData", "LocalLow", "Lafrontier", "Elin");
const MOD = "Mod_ElinRuntimeMcp";
/** The mod folder this bridge ships in. */
const MOD_DIR = path.dirname(path.dirname(fileURLToPath(import.meta.url)));

/** The game this bridge is installed in: Package/<mod>/bridge, or steamapps/workshop/content/<app>/<item>/bridge. */
function ownGame(): string | null {
	const local = path.resolve(MOD_DIR, "../..");
	const workshop = path.resolve(MOD_DIR, "../../../../common/Elin");
	return [local, workshop].find((d) => fs.existsSync(path.join(d, "Elin.exe"))) ?? null;
}

/** The version of the mod in a folder, from the first line of its bridge; copies older than 1.1.0 do not carry one. */
function modVersion(dir: string): string {
	const bridge = path.join(dir, "bridge", "elin-mcp.mjs");
	return (fs.existsSync(bridge) && /^\/\/ Elin Runtime MCP bridge ([\d.]+)/.exec(fs.readFileSync(bridge, "utf8"))?.[1]) || "0";
}

export type Started = { msg: string; pid?: number; exited: () => number | null | undefined };

/** Start Elin.exe directly: any build folder, optionally without a window. */
export async function launchDir(dir: string | undefined, headless: boolean, args: string[]): Promise<Started> {
	const own = ownGame();
	const game = dir ? path.resolve(dir) : own;
	if (!game) throw new Error("cannot tell where the game is installed from this bridge's own path, pass dir=<folder with Elin.exe>");
	const exe = path.join(game, "Elin.exe");
	if (!fs.existsSync(exe)) throw new Error(`no Elin.exe in ${game}`);

	// a second game from one folder only shows an error dialog on the user's screen, even without a window
	const running = "[Console]::OutputEncoding = [Text.Encoding]::UTF8; (Get-Process Elin -ErrorAction Ignore).Path";
	const { out } = await run("powershell", ["-NoProfile", "-Command", running], { timeoutMs: 15_000 });
	// a Steam library can be reached by more than one path
	const real = (p: string) => fs.realpathSync.native(p).toLowerCase();
	if (out.split(/\r?\n/).some((p) => p && real(p) === real(exe))) {
		throw new Error(`${exe} is running already, and one folder runs only one game at a time`);
	}

	const notes: string[] = [];
	const target = path.join(game, "Package", MOD);
	// another build only has this mod if someone copied it there, and an old copy answers with old behavior
	if (game.toLowerCase() !== own?.toLowerCase() && fs.existsSync(path.join(MOD_DIR, "ElinRuntimeMcp.dll"))) {
		if (modVersion(target).localeCompare(modVersion(MOD_DIR), undefined, { numeric: true }) < 0) {
			fs.cpSync(MOD_DIR, target, { recursive: true });
			notes.push(`copied this mod into ${target}`);
		}
	}

	const argv = [...(headless ? ["-batchmode"] : []), ...args];
	// without the app id in its environment the game exits and lets Steam start the installed copy instead
	const env = { ...process.env, SteamAppId: STEAM_APP, SteamGameId: STEAM_APP };
	const child = spawn(exe, argv, { cwd: game, detached: true, stdio: "ignore", env });
	let code: number | null | undefined;
	child.on("exit", (c) => (code = c));
	child.on("error", () => (code = null));
	child.unref();
	return { msg: [`launched ${[exe, ...argv].join(" ")}`, ...notes].join("\n"), pid: child.pid, exited: () => code };
}

export function isAlive(pid: number): boolean {
	try {
		process.kill(pid, 0);
		return true;
	} catch {
		return false;
	}
}

/** Resolves to true once the process is gone, false when it is still there after timeoutMs. */
export async function waitExit(pid: number, timeoutMs: number): Promise<boolean> {
	for (const start = Date.now(); Date.now() - start < timeoutMs; ) {
		if (!isAlive(pid)) return true;
		await new Promise((r) => setTimeout(r, 200));
	}
	return !isAlive(pid);
}

/** The end of Player.log, and the crash report if there is one, for a process that is gone. */
export function postMortem(log = path.join(LOCAL_LOW, "Player.log")): string {
	let lines: string[];
	try {
		lines = fs.readFileSync(log, "utf8").split(/\r?\n/).filter((l) => l.trim() && !l.startsWith("(Filename:"));
	} catch {
		return `could not read ${log}`;
	}
	// after a native crash come hundreds of lines about system modules, after a normal exit pages of memory statistics
	const end = lines.findLastIndex((l) => l === "Crash!!!" || l.startsWith("Memory Statistics:"));
	const crashed = lines[end] === "Crash!!!";
	const tail = lines.slice(0, end < 0 ? undefined : end).slice(-20);
	const out = [`last lines of ${log}${crashed ? " before the crash" : ""}:`, ...tail.map((l) => "  " + l.slice(0, 300))];
	const crashes = path.join(os.tmpdir(), "Lafrontier", "Elin", "Crashes");
	if (crashed && fs.existsSync(crashes)) out.push(`crash report: ${path.join(crashes, fs.readdirSync(crashes).sort().at(-1) ?? "")}`);
	return out.join("\n");
}

// ── save backups ───────────────────────────────────────────────────────

const BACKUPS = path.join(process.env.LOCALAPPDATA ?? os.tmpdir(), "elin-runtime-mcp", "backups");
/** Parts of the game's data folder a backup may hold. */
export const FOLDERS = ["Save", "Cloud Save", "User", "Custom"] as const;

function size(dir: string): number {
	return fs
		.readdirSync(dir, { recursive: true, withFileTypes: true })
		.reduce((n, e) => n + (e.isFile() ? fs.statSync(path.join(e.parentPath, e.name)).size : 0), 0);
}

const mb = (n: number) => `${(n / 1e6).toFixed(1)} MB`;

function backupDir(name: string): string {
	const dir = path.join(BACKUPS, name);
	if (path.dirname(dir) !== BACKUPS || !fs.existsSync(dir)) throw new Error(`no backup '${name}'. Backups: ${listBackups()}`);
	return dir;
}

export function listBackups(): string {
	const names = fs.existsSync(BACKUPS) ? fs.readdirSync(BACKUPS).sort() : [];
	return names.length ? names.map((n) => `\n${n}  ${fs.readdirSync(path.join(BACKUPS, n)).join(", ")}  ${mb(size(path.join(BACKUPS, n)))}`).join("") : "none";
}

const stamp = () => new Date(Date.now() - new Date().getTimezoneOffset() * 60_000).toISOString().slice(0, 23).replace(/[-:.]/g, "").replace("T", "_");

/** A folder of the game's data, followed to where it really is: people move Save to another drive with a junction. */
function dataFolder(name: string): string {
	const dir = path.join(LOCAL_LOW, name);
	return fs.existsSync(dir) ? fs.realpathSync(dir) : dir;
}

export function takeBackup(folders: readonly string[]): string {
	const name = stamp();
	const found = folders.filter((f) => fs.existsSync(dataFolder(f)));
	if (!found.length) throw new Error(`nothing to back up in ${LOCAL_LOW}`);
	try {
		for (const f of found) {
			const from = dataFolder(f);
			// without the throwaway saves of elin_play
			const filter = (src: string) => path.dirname(src) !== from || !path.basename(src).startsWith("rmcp_");
			fs.cpSync(from, path.join(BACKUPS, name, f), { recursive: true, preserveTimestamps: true, filter });
		}
	} catch (e) {
		fs.rmSync(path.join(BACKUPS, name), { recursive: true, force: true });
		throw e;
	}
	return name;
}

/** Puts every folder of the backup back exactly as it was; what is there now becomes a backup of its own. */
export function restoreBackup(name: string): string {
	const dir = backupDir(name);
	const before = `${stamp()}_before_restore`;
	const done: string[] = [];
	const report = () => {
		const kept = fs.existsSync(path.join(BACKUPS, before)) ? `. What was there before is in backup ${before}` : "";
		return done.length ? `restored ${done.join(", ")} from ${name}${kept}` : "nothing was restored";
	};
	for (const f of fs.readdirSync(dir)) {
		const to = dataFolder(f);
		const old = `${to}.${before}`;
		const copy = path.join(BACKUPS, before, f);
		const existed = fs.existsSync(to);
		try {
			if (existed) {
				fs.cpSync(to, copy, { recursive: true, preserveTimestamps: true });
				// moves the whole folder or, while a file in it is open, nothing
				fs.renameSync(to, old);
			}
			fs.cpSync(path.join(dir, f), to, { recursive: true, preserveTimestamps: true });
		} catch (e) {
			const moved = fs.existsSync(old);
			if (moved || !existed) fs.rmSync(to, { recursive: true, force: true });
			if (moved) fs.renameSync(old, to);
			fs.rmSync(done.length ? copy : path.dirname(copy), { recursive: true, force: true });
			throw new Error(`${f} is as it was: ${(e as Error).message}\n${report()}`);
		}
		fs.rmSync(old, { recursive: true, force: true });
		done.push(f);
	}
	return report();
}

export function deleteBackup(name: string): string {
	fs.rmSync(backupDir(name), { recursive: true });
	return `deleted backup ${name}`;
}

export async function gameRunning(): Promise<boolean> {
	const { out } = await run("tasklist", ["/FI", "IMAGENAME eq Elin.exe", "/NH"], { timeoutMs: 15_000 });
	return /elin\.exe/i.test(out);
}

export async function killAll(): Promise<string> {
	// taskkill prints in the OEM code page, so report the exit code instead of echoing it
	const { code } = await run("taskkill", ["/F", "/IM", "Elin.exe"], { timeoutMs: 15_000 });
	return code === 0 ? "terminated every Elin.exe" : "";
}

export function killPid(pid: number): string {
	process.kill(pid);
	return `sent kill to pid ${pid}`;
}
