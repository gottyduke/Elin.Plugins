"""Elin Runtime MCP from Python: every tool of elin-mcp.mjs (next to this file) as a function.

    import sys; sys.path.insert(0, r"<Elin>/Package/Mod_ElinRuntimeMcp/bridge")
    import elin

    elin.launch(headless=True)
    elin.play()
    assert elin.eval("EClass.pc.hp") > 0
    elin.eval(file="test.cs", timeout_ms=60_000)
    print(elin.logs(level="Warning", group=True))
    elin.kill()

The first argument may be passed by position. eval returns the value as it is in C# (null is
None); a script that returns JsonConvert.SerializeObject(...) returns text, for json.loads. The other tools return text.
A failed tool raises elin.Error with its message. Needs only node and the standard library.
"""
import json
import pathlib
import subprocess

BRIDGE = pathlib.Path(__file__).with_name("elin-mcp.mjs")


class Error(RuntimeError):
    pass


def __getattr__(tool):
    if tool.startswith("_"):
        raise AttributeError(tool)

    def call(value=None, **options):
        # the value goes through stdin: no quoting, no length limit
        argv = ["node", str(BRIDGE), tool, "--json"] + ([] if value is None else ["-"])
        for key, v in options.items():
            if v is not None:
                argv.append(f"--{key}=" + (str(v).lower() if isinstance(v, bool) else ",".join(v) if isinstance(v, (list, tuple)) else str(v)))
        done = subprocess.run(argv, input="" if value is None else str(value), capture_output=True, encoding="utf-8")
        if done.returncode:
            raise Error(done.stderr.strip())
        text = done.stdout.removesuffix("\n")
        try:
            return json.loads(text)
        except ValueError:
            return text

    return call
