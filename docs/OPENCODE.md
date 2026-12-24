# OpenCode in SkreetOs

Checked against OpenCode **2.6.4**. SkreetOs needs OpenCode 2: version 1 has no `--standalone` and its chats stop with an error.

## Setting it up

1. Install OpenCode's command line version (`npm install -g @opencode/cli`; the older `opencode-ai` package is version 1), or OpenCode Desktop
   (SkreetOs finds the one inside it).
2. In SkreetOs, open **Settings → Connections → Sign-in status** and press **Copy sign-in command** beside OpenCode.
3. Paste it into a PowerShell terminal and pick a provider, for example OpenRouter. OpenCode asks for the key there; never paste
   one into a chat.

On the hub, run `opencode --standalone auth login`. For a Work hub, give it Work's folders first:

```bash
acc=~/.local/share/skreetos-hub/accounts/opencode   # the accounts folder in this Work user's SkreetOs data folder
env XDG_DATA_HOME="$acc/data" XDG_CONFIG_HOME="$acc/config" XDG_STATE_HOME="$acc/state" XDG_CACHE_HOME="$acc/cache" opencode --standalone auth login
```

Without a provider, OpenCode can still answer with its own free models. Those go through OpenCode's service: check its terms
before sending it private code.

## What the modes do

| Mode | Reads | Edits | Commands |
|---|---|---|---|
| Read-only | The project and extra folders | No | No |
| Can edit in folder (the default) | The same | The chat's folder and extra folders, never `.git` | No |
| Allow everything (no checks) | Anything | Anything | Yes |

- Automations and unattended runs are always read-only. A mode SkreetOs doesn't know counts as read-only, also in a saved pane. When none was picked, it's the default above.
- OpenCode's own `plan` agent isn't offered: it blocks edits but still runs commands.
- `opencode run` can't ask, so there is no "Ask first". SkreetOs never passes `--auto`. In **Allow everything**, `deny` rules in
  your own OpenCode settings still count, and what they set to `ask` is refused.
- In the two limited modes the project's own OpenCode settings, plugins and MCP servers are off, because those are programs that
  start whatever the rules say. `AGENTS.md` (or `CLAUDE.md`) still reaches the model, unless it's
  a link that leads out of the project. Plugins and MCP servers in your own OpenCode settings do
  start, and a plugin can replace a tool or change what's allowed: these modes are only as strict as the plugins you installed.
- Formatters are off in the limited modes, also when your own settings turn them on: they are commands that run after an edit.
- `.env` files can't be opened in the limited modes, but a text search can still show lines from them.
- A link or junction inside the folder is followed, so an edit through it lands where it points.
- Attaching a file gives the chat its folder as an extra folder, as with Claude and Gemini.

These are OpenCode's rules, not a sandbox. `dotnet run --project tests -- --opencode-live` runs the installed OpenCode against a
made-up model on this PC and shows which actions really are refused. Run it again after an OpenCode update.

## Good to know

- An answer appears a paragraph at a time: OpenCode's JSON output has no smaller pieces. A tool shows when it has finished.
- Each message starts a private OpenCode server, so the background one, and any window using it, is left alone.
- Models are `provider/model`, with an optional `#variant` for the effort: `openrouter/anthropic/claude-sonnet-5.5#high`.
- Tokens and cost are what OpenCode reports. The size of the context window is a guess.
- Saved facts go at the top of a chat's first message.
- On Windows a running chat active elsewhere continues as a copy. On the hub there is no model picker, for any agent: it uses the
  model saved for new tasks.
- In Work, skills are off in every mode: OpenCode also takes them from `~/.agents/skills`, which is Personal's.
- Work refuses Personal's OpenCode folders, also where the computer account's `XDG_…` or `OPENCODE_…` variables moved them.
- Paste Work's sign-in command into a terminal of its own and close it afterwards: the folders it sets stay set there.
- A chat that is only in the older `storage` files can be read but not continued.
- In Work, OpenCode's `XDG_…` variables also reach the commands it runs, so git and others look for settings in Work's folder.
- An environment variable such as `OPENROUTER_API_KEY` set for the whole computer account counts for both profiles.

## History

Chats come from `opencode.db` (tables `session_v2`, `session_message`, `session_part`) and from the JSON files older versions kept
in `storage`. The database is opened read-only and never changed. (If OpenCode crashed and left its `-wal` file, SQLite may put the
matching `-shm` file back beside it.) While OpenCode has it locked, the list
from a moment before stays. A layout SkreetOs doesn't know is reported on the Connections page rather than shown as empty; that
includes any database without the three tables above.
