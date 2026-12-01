"""
scenario harness: tests the bot's survival in a minute instead of waiting for a night to go wrong.

a throwaway vanilla server (superflat, own ports, own folder work/scenario) is started once; every scenario builds a small
arena with rcon commands, connects a fresh bot, gives it kit and a console command, then watches the bot's log
for a fixed time. a scenario passes when the bot is still alive at the end (plus whatever check it adds).

run:  python bot/tools/scenarios/run.py [name ...]      (no names = all scenarios)
      python bot/tools/scenarios/run.py --list
logs: work/scenario/logs/<scenario>.log
"""
import codecs, os, re, secrets, shutil, socket, struct, subprocess, sys, time

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", "..", ".."))
SERVER_DIR = os.path.join(ROOT, "work", "scenario")
LOG_DIR = os.path.join(SERVER_DIR, "logs")
# (TOBENATE_EXE: test a build in another folder while a long run keeps the Release exe locked)
BOT_EXE = os.environ.get("TOBENATE_EXE") or os.path.join(ROOT, "bot", "bin", "Release", "net10.0", "tobenate.exe")
PORT, RCON_PORT = 25590, 25597   # (fullrun.py uses 25570: scenarios must never touch a live run)


def _rcon_pass():
    """the throwaway server's rcon password: SCENARIO_RCON_PASSWORD, else the one a kept server already uses, else a
    new random one (never a fixed password in the source)."""
    env = os.environ.get("SCENARIO_RCON_PASSWORD")
    if env:
        return env
    try:
        with open(os.path.join(SERVER_DIR, "server.properties"), encoding="utf-8") as f:
            for line in f:
                if line.startswith("rcon.password=") and line.strip() != "rcon.password=":
                    return line.strip().split("=", 1)[1]
    except OSError:
        pass
    return secrets.token_urlsafe(12)


RCON_PASS = _rcon_pass()

PROPS = """\
online-mode=false
server-port={port}
enable-rcon=true
rcon.port={rcon}
rcon.password={pw}
level-name=world
level-type=minecraft\\:flat
generate-structures=false
difficulty=normal
spawn-protection=0
spawn-monsters=true
view-distance=6
simulation-distance=6
max-tick-time=-1
player-idle-timeout=0
enforce-secure-profile=false
pause-when-empty-seconds=-1
white-list=false
enforce-whitelist=false
sync-chunk-writes=false
"""


class Rcon:
    def __init__(self):
        self.s = None
        self.n = 0

    def _pkt(self, t, body):
        self.n += 1
        b = body.encode() + b"\x00\x00"
        return struct.pack("<iii", len(b) + 8, self.n, t) + b

    def _exactly(self, n):
        data = b""
        while len(data) < n:
            chunk = self.s.recv(n - len(data))
            if not chunk:   # (closed: an OSError, so cmd() reconnects; a short read used to end in struct.error)
                raise ConnectionError("rcon connection closed")
            data += chunk
        return data

    def _recv(self):
        n = struct.unpack("<i", self._exactly(4))[0]
        return self._exactly(n)[8:-2].decode(errors="replace")

    def connect(self, tries=60):
        for _ in range(tries):
            try:
                self.s = socket.create_connection(("127.0.0.1", RCON_PORT), timeout=10)
                self.s.sendall(self._pkt(3, RCON_PASS))
                self._recv()
                return
            except OSError:
                time.sleep(1)
        raise RuntimeError("rcon did not come up")

    def cmd(self, c):
        try:
            self.s.sendall(self._pkt(2, c))
            return self._recv()
        except OSError:
            self.connect(5)
            self.s.sendall(self._pkt(2, c))
            return self._recv()

    def __call__(self, *cmds):
        out = [self.cmd(c) for c in cmds]
        return out[-1] if len(out) == 1 else out


def warn_if_stale():
    """the scenarios run the built exe: say so when a source file is newer than it (a run that tests yesterday's bot)."""
    if not os.path.isfile(BOT_EXE):
        print(f"WARNING: {BOT_EXE} does not exist: dotnet build -c Release first", flush=True)
        return
    built = os.path.getmtime(BOT_EXE)
    src = os.path.join(ROOT, "bot", "src")
    newer = [os.path.join(d, f) for d, _, fs in os.walk(src) for f in fs if f.endswith(".cs") and os.path.getmtime(os.path.join(d, f)) > built]
    if newer:
        print(f"WARNING: {len(newer)} source file(s) are newer than {os.path.basename(BOT_EXE)} "
              f"(e.g. {os.path.relpath(newer[0], src)}): dotnet build -c Release first", flush=True)


class Server:
    def __init__(self, fresh=True):
        self.fresh = fresh
        self.proc = None
        self.rcon = Rcon()

    def start(self):
        warn_if_stale()
        os.makedirs(LOG_DIR, exist_ok=True)
        if self.fresh and os.path.isdir(os.path.join(SERVER_DIR, "world")):
            shutil.rmtree(os.path.join(SERVER_DIR, "world"))
        with open(os.path.join(SERVER_DIR, "server.properties"), "w") as f:
            f.write(PROPS.format(port=PORT, rcon=RCON_PORT, pw=RCON_PASS))
        with open(os.path.join(SERVER_DIR, "eula.txt"), "w") as f:
            f.write("eula=true\n")
        out = open(os.path.join(SERVER_DIR, "server.out"), "w")
        # detached from this console: the server must not die with whatever started the run
        flags = subprocess.CREATE_NEW_PROCESS_GROUP | getattr(subprocess, "DETACHED_PROCESS", 0)
        self.proc = subprocess.Popen(["java", "-jar", "server.jar", "nogui"], cwd=SERVER_DIR, stdin=subprocess.PIPE,
                                     stdout=out, stderr=subprocess.STDOUT, creationflags=flags)
        self.rcon.connect(120)
        r = self.rcon
        r("gamerule advance_time false", "gamerule advance_weather false", "gamerule mob_griefing true",
          "time set midnight", "weather clear",
          # spawn well away from the arenas at 0 0: the bot assumes vanilla's 16 block spawn protection and would not
          # touch a block of them (obsidian / furnace scenarios failed on that)
          "setworldspawn 400 -60 400", "forceload add -48 -48 48 48")
        time.sleep(3)

    def stop(self):
        try:
            self.rcon("stop")
        except Exception:
            pass
        if self.proc:
            try:
                self.proc.wait(30)
            except subprocess.TimeoutExpired:
                self.proc.kill()


class Bot:
    """one bot process; log in the scenario's log folder. console commands go to its stdin."""
    _web = 8200

    def __init__(self, name, logname, exe=None):
        Bot._web += 1
        self.name = name
        self.path = os.path.join(LOG_DIR, logname + ".log")
        self.log = open(self.path, "w", encoding="utf-8", errors="replace")
        self._read = 0          # how far text() has read the log
        self._text = ""
        self._dec = codecs.getincrementaldecoder("utf-8")(errors="replace")   # (a character cut in two waits for its rest)
        self.proc = subprocess.Popen([exe or BOT_EXE, "--port", str(PORT), "--name", name, "--web-port", str(Bot._web), "--ai-debug", "--no-restore", "--fleet", os.path.join(SERVER_DIR, "fleet.json"), "--state", SERVER_DIR] + os.environ.get("TOBENATE_ARGS", "").split(),
                                     stdin=subprocess.PIPE, stdout=self.log, stderr=subprocess.STDOUT, text=True)

    def say(self, line):
        self.proc.stdin.write(line + "\n")
        self.proc.stdin.flush()

    def text(self):
        """the whole log so far. only what was added since the last call is read (it was the whole file every half second)."""
        self.log.flush()
        with open(self.path, "rb") as f:
            f.seek(self._read)
            more = f.read()
        if more:
            self._read += len(more)
            self._text += self._dec.decode(more)
        return self._text

    def wait_for(self, pattern, timeout):
        end = time.time() + timeout
        while time.time() < end:
            if re.search(pattern, self.text()):
                return True
            time.sleep(0.5)
        return False

    def died(self):
        return "DIED at" in self.text()

    def stop(self):
        try:
            self.proc.kill()
        except Exception:
            pass
        self.log.close()


class Ctx:
    """what a scenario gets: rcon, the bot's name, helpers to build things and kit the bot out."""

    def __init__(self, rcon, name, bot, logname=""):
        self.r, self.name, self.bot, self.logname = rcon, name, bot, logname
        self.extras = []

    def extra_bot(self, name, exe=None):
        """a second bot in the same scenario (an opponent): its own log, stopped with the scenario."""
        b = Bot(name, f"{self.logname}_{name}", exe)
        self.extras.append(b)
        if not b.wait_for(r"loaded into the world", 60):
            raise RuntimeError(name + " never joined")
        time.sleep(2)
        self.r(f"clear {name}", f"effect clear {name}")
        return b

    def run(self, *cmds):
        return self.r(*cmds)

    def tp(self, x, y, z, yaw=0, dim="overworld"):
        self.r(f"execute in minecraft:{dim} run tp {self.name} {x} {y} {z} {yaw} 0")

    def fill(self, a, b, block, dim="overworld"):
        for _ in range(40):   # (a freshly force-loaded chunk takes a few ticks to be there)
            out = self.r(f"execute in minecraft:{dim} run fill {a[0]} {a[1]} {a[2]} {b[0]} {b[1]} {b[2]} {block}")
            if "not loaded" not in out:
                return out
            time.sleep(0.5)
        raise RuntimeError("fill: chunk never loaded: " + out)

    def set(self, p, block, dim="overworld"):
        self.r(f"execute in minecraft:{dim} run setblock {p[0]} {p[1]} {p[2]} {block}")

    def summon(self, mob, x, y, z, nbt="", dim="overworld"):
        out = self.r(f"execute in minecraft:{dim} run summon {mob} {x} {y} {z} {nbt}".strip())
        if "Summoned" not in out:
            raise RuntimeError("summon failed: " + out)

    def give(self, item, n=1):
        self.r(f"give {self.name} {item} {n}")

    def wear(self, kind="iron"):
        for slot, piece in (("head", "helmet"), ("chest", "chestplate"), ("legs", "leggings"), ("feet", "boots")):
            self.r(f"item replace entity {self.name} armor.{slot} with {kind}_{piece}")

    def offhand(self, item):
        self.r(f"item replace entity {self.name} weapon.offhand with {item}")

    def hp(self, hp):
        """set health: kill-free way is damage; heal up first."""
        self.r(f"effect give {self.name} instant_health 1 10 true")
        time.sleep(0.5)
        if hp < 20:
            self.r(f"effect give {self.name} instant_damage 1 0 true")  # 6 hp per level 0 hit
            n = max(0, round((20 - hp) / 6) - 1)
            for _ in range(n):
                self.r(f"effect give {self.name} instant_damage 1 0 true")

    def health(self):
        out = self.r(f"data get entity {self.name} Health")
        m = re.search(r"([\d.]+)f?$", out.strip())
        return float(m.group(1)) if m else -1.0

    def clear_mobs(self):
        self.r("kill @e[type=!player,type=!item]")

    def sky_arena(self, cx, cz, y, half=12, dim="overworld", floor="stone"):
        """a clean flat platform with air above it and nothing around."""
        self.fill((cx - half, y, cz - half), (cx + half, y + 10, cz + half), "air", dim)
        self.fill((cx - half, y - 1, cz - half), (cx + half, y - 1, cz + half), floor, dim)


def run_scenario(srv, sc, idx):
    name = f"sc{idx}"
    r = srv.rcon
    r("kill @e[type=!player]")
    logname = sc["name"]
    # the bot remembers furnaces, failures and bans per server + name: a scenario must not start with the last one's
    mem = os.path.join(SERVER_DIR, "memory", f"127.0.0.1_{PORT}_{name}.json")   # (--state SERVER_DIR)
    if os.path.exists(mem):
        os.remove(mem)
    bot = Bot(name, logname)
    ok, msg = False, ""
    ctx = None
    try:
        if not bot.wait_for(r"loaded into the world", 60):
            return False, "bot never joined"
        time.sleep(3)
        ctx = Ctx(r, name, bot, logname)
        r(f"clear {name}", f"effect clear {name}", "time set midnight")
        # put the superflat back where the arenas go: lava, holes and blocks from the last scenario killed the next one
        r("fill -16 -63 -16 16 -62 16 dirt", "fill -16 -61 -16 16 -61 16 grass_block", "fill -16 -60 -16 16 -50 16 air",
          "kill @e[type=item]")
        sc["setup"](ctx)
        time.sleep(2)   # (the arena's chunks reach the bot after the teleport: a plan made before that sees no lava)
        if sc.get("command"):
            bot.say(sc["command"])
        t0 = time.time()
        dur = sc.get("seconds", 60)
        while time.time() - t0 < dur:
            if bot.died():
                break
            if sc.get("until") and sc["until"](ctx, bot):
                break
            time.sleep(1)
        died = bot.died()
        ok = not died
        msg = "DIED" if died else "alive"
        hp = ctx.health()
        msg += f" hp={hp:.0f} after {time.time() - t0:.0f}s"
        if ok and sc.get("check"):
            ok2, m2 = sc["check"](ctx, bot)
            ok = ok and ok2
            msg += " | " + m2
    finally:
        bot.stop()
        for b in (ctx.extras if ctx else []):
            b.stop()
            try:
                r(f"kick {b.name}")
            except Exception:
                pass
        try:
            r(f"kick {name}")
        except Exception:
            pass
    return ok, msg
