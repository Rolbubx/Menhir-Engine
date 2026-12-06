# MCP server: let an AI client drive the editor

The editor can run a [Model Context Protocol](https://modelcontextprotocol.io) server, so an AI client (Claude Code,
for example) can write scripts, compile them, play the game, look at the editor and build it.

Turn it on with **Window → MCP Server** (remembered for next time), or start the editor with `--mcp`. The Console then
prints the command that connects Claude Code:

```sh
claude mcp add --transport http menhir http://127.0.0.1:47631/mcp --header "Authorization: Bearer <token>"
```

The server only listens on `127.0.0.1`. Its tools compile and run C on your machine, so every request needs the bearer
token (made once, kept in `mcp-token.txt` next to the editor's `preferences.json`), and requests that come from a web page
(they carry an `Origin` header) are refused. Do not share the token.

## Tools

| Tool | Arguments | What it does |
|---|---|---|
| `help` | `topic?` (`all`, `scripting`, `input`, `mcp`, `components`, `postprocessing`) | The API documentation: the files of `Docs/`, plus the scene components (every property, default and limit) and the post-processing effects, written from the editor itself. |
| `create_script` | `name`, `type` (`c` or `cpp`), `content`, `overwrite?` | Writes `Assets/Scripts/<name>.c` or `.cpp`. Refuses to replace a script unless `overwrite` is true. |
| `read_script` | `name`, `start?` (1), `end?` (a line, or `MAX`) | The numbered lines `start` to `end` of a script. |
| `compile` | | Compiles the scripts now (what Play mode uses); returns the compiler's errors and warnings. |
| `run_script_in_command_bar` | `content` | Types C statements in the Console's command bar and runs them at once (below). |
| `play_mode` | `action` (`start` or `stop`) | Enters or leaves Play mode. |
| `screenshot` | | A PNG of the editor window (at most 1280 px wide). |
| `build` | | File → Build; returns once it is done, with the executable's path or the error. |

## The command bar

The bar at the bottom of the **Console** runs C statements immediately (Enter, or **Run**), and the tool
`run_script_in_command_bar` fills it and runs it. The text is the body of the `Start` callback of a script, so the
whole script API of [Scripting.md](Scripting.md) is there:

```c
MH_LOG("hello %d", 6 * 7);
```

It is compiled together with the project's scripts and run by a throwaway Play session on a copy of the open scene, for
two frames. What it logs comes back (and shows in the Console), and compile errors keep the snippet's line numbers.
**What it changes in the scene is not kept**: native scripts only see the running game, not the editor's scene. Like any
script, a crash in it (a bad pointer) closes the editor.
