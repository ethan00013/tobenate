# Contributing to tobenate

Thanks for helping. This guide covers how to set up, how changes are expected to look, and the rules for issues and
pull requests. It has a section for people and a section for AI coding agents; both follow the same rules.

The project is licensed under the [PolyForm Strict License 1.0.0](LICENSE). Contributions are welcome through forks
and pull requests, but the code may not be redistributed. See [License and contributions](#license-and-contributions).

---

## Contents

- [License and contributions](#license-and-contributions)
- [Setup](#setup)
- [Project rules](#project-rules)
- [Code conventions](#code-conventions)
- [Testing](#testing)
- [Issues](#issues)
- [Pull requests](#pull-requests)
- [For AI coding agents](#for-ai-coding-agents)

---

## License and contributions

The code is licensed under the [PolyForm Strict License 1.0.0](LICENSE), which allows noncommercial use but not
distribution or changes. On top of that license, the maintainer grants this **additional permission**:

> You may fork this repository on GitHub and make changes in your fork, solely to prepare contributions submitted back
> to this repository as pull requests. This permission does not allow you to distribute the software or your changes
> anywhere else, to publish builds of it, or to use it for any purpose the license does not permit.

By submitting a contribution (a pull request, patch or code in an issue) you confirm that you wrote it or have the right
to submit it, and you grant the maintainer a perpetual, worldwide, royalty-free, irrevocable license to use, modify,
distribute and relicense it as part of this project. You keep the copyright in your contribution.

Minecraft and its code, data and assets belong to Mojang Studios and Microsoft; nothing here grants rights to them.

---

## Setup

1. Fork the repository and clone your fork.
2. Install the [.NET 10 SDK](https://dotnet.microsoft.com/download). Python 3 and Node.js are only needed for the tools and the CI checks.
3. Get a Minecraft **26.3** server for testing and set `online-mode=false`. Use a throwaway copy, never a server with real players.
4. Build and test:

   ```bash
   dotnet build bot/tobenate.csproj
   dotnet test bot/tests/tobenate.tests.csproj
   ```

5. Run it with `bot/run.bat --port <your test server port>`, or `bot/start.bat` for the dashboard.

Runtime state (memory, fleet, logs) goes to `bot/state/`, which is gitignored.

---

## Project rules

These keep the bot behaving like a real player and the codebase maintainable.

1. **The game is the specification.** Protocol, physics and mechanics are written against the decompiled 26.3 game
   code. When you change one of them, cite the game class or method you checked (in a comment or the PR), and add it
   to `bot/docs/reference.md` if it is new.
2. **Never generate traffic a real client would not.** No packets out of order, no impossible movement, no reach or
   speed beyond vanilla. The bot must never be flagged by a vanilla server.
3. **Packet IDs are generated**, never typed by hand. Use `bot/tools/genids`.
4. **No Mojang assets or decompiled game source in the repository.** `bot/web/mc/`, `work/` and `server/` are gitignored
   for this reason. Commit the tools that extract data, not the extracted assets.
5. **Thread ownership.** Game state belongs to the tick thread. The network thread only decodes and enqueues; the web
   server only reads snapshots. Anything shared across bots (the coordinator) must be locked.
6. **Persistent files are written atomically** with `Util.AtomicFile`. Never write state with a bare `File.WriteAllText`.
7. **Tasks must end.** Every `BotTask` needs a way to fail: a timeout based on `OwnTicks`, a retry limit, or progress
   checks. A task that can spin forever is a bug even if the watchdog would eventually catch it.
8. **Use the shared failure memory** (`brain.Failures`) before retrying something that already failed.
9. **Keep changes focused.** One concern per pull request. Do not mix refactors with behaviour changes.

---

## Code conventions

- C# with nullable reference types enabled. The build must stay at **zero warnings**; CI treats warnings as errors.
- Follow the style of the surrounding code: four-space indentation, file-scoped namespaces, `PascalCase` members,
  `_camelCase` private fields, lowercase file names.
- Comments are lowercase prose that explain *why*, especially game mechanics and bugs found in testing. Do not narrate
  what the code plainly does.
- Put tunable numbers in `bot/src/constants.cs` with a comment, not inline.
- Hot paths (pathfinding, physics, per-tick reflexes) must not allocate per tick. Prefer static arrays and reused buffers.
- Large classes are split into `partial` files by concern (`navigator.moves.cs`, `dragontask.cage.cs`).
- Line endings are kept as they are in each file (`core.autocrlf` is off). Do not convert whole files.

---

## Testing

| Change | Expected testing |
| --- | --- |
| Pure logic (planner, odds, coordinator) | Add or update xUnit tests in `bot/tests/` |
| Protocol, physics, interaction | Run against a 26.3 test server and describe what you observed |
| AI tasks and survival | Run the relevant scenario in `bot/tools/scenarios/` and add a scenario for a new failure mode |
| Dashboard | Check the page in a browser; CI runs `node --check` on every script |

See [`bot/docs/scenarios.md`](bot/docs/scenarios.md) for the scenario harness. A good bug fix for the AI comes with the
scenario that reproduced it.

---

## Issues

Use the issue templates. Blank issues are disabled.

- **Bug reports** must include: what you ran (command or goal), what you expected, what happened, the relevant part of
  the log from `bot/state/logs/`, the server version and difficulty, and the commit you were on.
- **Feature requests** must describe the player behaviour you want, why it matters, and how you would know it works.
- **One problem per issue.** Search existing issues first.
- **Security problems** (for example, a way for other players to control the bots) must not be filed publicly.
  Report them privately through GitHub's private vulnerability reporting, or contact the maintainer.
- Issues without enough information to reproduce may be closed and can be reopened once the details are added.

---

## Pull requests

**Before opening**

- Open or reference an issue first for anything larger than a small fix, so the approach can be agreed.
- Branch from `master` in your fork. Use a descriptive branch name, for example `fix/portal-z-axis`.
- Rebase on the latest `master` before requesting review.

**Requirements**

- CI passes: build with zero warnings, unit tests, script syntax checks.
- The pull request template is filled in, including how you tested.
- One concern per pull request, with no unrelated formatting or renames.
- New behaviour is documented in `bot/docs/` when it changes how the bot plays, and the commands table when it adds a command.
- No secrets, server files, world data, logs, `bot/state/` or extracted Mojang assets.

**Commits**

- Write commit subjects in the imperative mood, under about 72 characters: `Fix portal entry for Z-axis portals`.
- Explain *why* in the body when it is not obvious.
- If an AI agent wrote part of the change, add a `Co-Authored-By:` trailer for it.

**Review**

- The maintainer reviews every pull request (see `.github/CODEOWNERS`). Expect questions about game mechanics and testing.
- Pull requests are squash-merged by the maintainer.
- Pull requests with no response to review for 30 days may be closed.

---

## For AI coding agents

This section is for AI coding agents (Claude Code, Codex, Copilot and similar) working in this repository, and for
the people directing them. Everything above applies to you as well. In addition:

**Orientation**

- Read `bot/docs/architecture.md` and `bot/docs/ai.md` before changing behaviour. They explain the tick, threads,
  task framework, planner, failure memory and watchdog.
- The source is under `bot/src/`. The entry point is `bot/src/program.cs`; the per-tick composition is `bot/src/core/bot.cs`.

**Build and verify**

- Build: `dotnet build bot/tobenate.csproj`. Test: `dotnet test bot/tests/tobenate.tests.csproj`. Both must pass with
  zero warnings before you report a task as done.
- If several agents build at once, give each its own output and intermediate folders so they do not share `obj/`:
  `dotnet build bot/tobenate.csproj -o <dir>/out -p:BaseIntermediateOutputPath=<dir>/obj/ -p:MSBuildProjectExtensionsPath=<dir>/obj/`.
- Do not claim runtime behaviour you have not observed. A change that only compiles must be reported as untested
  against a server.

**Boundaries**

- Do not connect to servers, start Minecraft servers, or run the bot unless the person directing you asks.
- Never run broad process kills (for example `taskkill /IM java.exe`). Stop only processes you started.
- Do not delete or move `server/`, `work/`, `bot/state/` or world folders.
- Do not commit, push or open pull requests unless asked. Never force-push `master`.
- Do not add Mojang assets, decompiled code or anything under `work/` to the repository.
- Do not weaken the chat command permission checks (`ChatMessage.IsConsole`, `ai.owners`). Console rights must never
  come from a player name.

**Working style**

- Make the smallest change that fixes the problem, in the style of the file you are editing. Keep each file's
  existing line endings.
- Use the existing helpers instead of writing new ones: `Util.AtomicFile`, `BotTask.OwnTicks` / `DropChild` /
  `EnsureOpen`, `brain.Failures`, `KillWatch`, `BowDraw`.
- When splitting files or moving code, make it a pure move in its own commit so the diff can be checked.
- When you find a problem outside the scope of your task, report it rather than fixing it silently.
- Summarise what you changed as `file:line` references, and state what you verified and how.
