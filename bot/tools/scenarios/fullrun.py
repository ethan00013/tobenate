"""fresh normal world + one bot told !end, both detached (they outlive whoever started them).
python fullrun.py [tag]   -> work/fullrun/<tag>/ (server, bot.log, cmd.txt, pids.txt). stop: python fullrun.py --stop [tag]
--stop kills only the processes a run started (their pids are in its pids.txt), never every java / tobenate on the machine:
that also took down the real server, the main fleet and any IDE."""
import os, subprocess, sys, time, shutil
sys.path.insert(0, os.path.dirname(__file__))
import harness as h
h.PORT, h.RCON_PORT = 25570, 25577
RUNS = os.path.join(h.ROOT, "work", "fullrun")


def stop(tags):
    if not tags:
        tags = [t for t in os.listdir(RUNS) if os.path.isfile(os.path.join(RUNS, t, "pids.txt"))] if os.path.isdir(RUNS) else []
    for tag in tags:
        path = os.path.join(RUNS, tag, "pids.txt")
        if not os.path.isfile(path):
            print("no pids for", tag)
            continue
        with open(path) as f:
            pids = [p.strip() for p in f if p.strip().isdigit()]
        for pid in pids:
            # /T: the process and what it started (the server's java under its own window)
            subprocess.run(["taskkill", "/F", "/T", "/PID", pid], capture_output=True)
        os.remove(path)
        print("stopped", tag, " ".join(pids))


if "--stop" in sys.argv:
    stop([a for a in sys.argv[1:] if not a.startswith("--")])
    sys.exit()

tag = sys.argv[1] if len(sys.argv) > 1 else time.strftime("%H%M")
d = os.path.join(RUNS, tag); os.makedirs(d, exist_ok=True)
for n in ("libraries", "versions", "server.jar"):
    if not os.path.exists(os.path.join(d, n)):
        src = os.path.join(h.ROOT, "work", "scenario", n)
        (shutil.copytree if os.path.isdir(src) else shutil.copy)(src, os.path.join(d, n))
with open(os.path.join(d, "eula.txt"), "w") as f:
    f.write("eula=true\n")
props = h.PROPS.format(port=h.PORT, rcon=h.RCON_PORT, pw=h.RCON_PASS) \
    .replace("level-type=minecraft\\:flat", "level-type=minecraft\\:normal").replace("generate-structures=false", "generate-structures=true")
with open(os.path.join(d, "server.properties"), "w") as f:
    f.write(props)
fl = subprocess.CREATE_NEW_PROCESS_GROUP | subprocess.DETACHED_PROCESS
started = []
server = subprocess.Popen(["java", "-jar", "server.jar", "nogui"], cwd=d, stdin=subprocess.PIPE, stdout=open(os.path.join(d, "server.out"), "w"),
                          stderr=subprocess.STDOUT, creationflags=fl)
started.append(server.pid)


def note_pids():
    with open(os.path.join(d, "pids.txt"), "w") as f:
        f.write("\n".join(str(p) for p in started) + "\n")


note_pids()
r = h.Rcon(); r.connect(120)
r("gamerule advance_time true")
cmd = os.path.join(d, "cmd.txt"); open(cmd, "w").close()
tail = subprocess.Popen(["tail", "-f", cmd], stdout=subprocess.PIPE, creationflags=fl)
started.append(tail.pid)
bot = subprocess.Popen([h.BOT_EXE, "--port", str(h.PORT), "--name", "run" + tag, "--web-port", "8300", "--state", d], stdin=tail.stdout,
                       stdout=open(os.path.join(d, "bot.log"), "w"), stderr=subprocess.STDOUT, creationflags=fl)
started.append(bot.pid)
note_pids()
time.sleep(15)
with open(cmd, "a") as f:
    f.write("!end\n")
print("started", d, "(stop: python fullrun.py --stop " + tag + ")")
