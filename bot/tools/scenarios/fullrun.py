"""fresh normal world + one bot told !end, both detached (they outlive whoever started them).
python fullrun.py [tag]   -> work/fullrun/<tag>/ (server, bot.log, cmd.txt). stop: python fullrun.py --stop"""
import os, subprocess, sys, time, shutil
sys.path.insert(0, os.path.dirname(__file__))
import harness as h
h.PORT, h.RCON_PORT = 25570, 25577
if "--stop" in sys.argv:
    subprocess.run(["taskkill", "/F", "/IM", "tobenate.exe"]); subprocess.run(["taskkill", "/F", "/IM", "java.exe"]); sys.exit()
tag = sys.argv[1] if len(sys.argv) > 1 else time.strftime("%H%M")
d = os.path.join(h.ROOT, "work", "fullrun", tag); os.makedirs(d, exist_ok=True)
for n in ("libraries", "versions", "server.jar"):
    if not os.path.exists(os.path.join(d, n)):
        src = os.path.join(h.ROOT, "work", "scenario", n)
        (shutil.copytree if os.path.isdir(src) else shutil.copy)(src, os.path.join(d, n))
open(os.path.join(d, "eula.txt"), "w").write("eula=true\n")
props = h.PROPS.format(port=h.PORT, rcon=h.RCON_PORT, pw=h.RCON_PASS).replace("level-type=minecraft\:flat", "level-type=minecraft\:normal").replace("generate-structures=false", "generate-structures=true")
open(os.path.join(d, "server.properties"), "w").write(props)
fl = subprocess.CREATE_NEW_PROCESS_GROUP | subprocess.DETACHED_PROCESS
subprocess.Popen(["java", "-jar", "server.jar", "nogui"], cwd=d, stdin=subprocess.PIPE, stdout=open(os.path.join(d, "server.out"), "w"), stderr=subprocess.STDOUT, creationflags=fl)
r = h.Rcon(); r.connect(120)
r("gamerule advance_time true")
cmd = os.path.join(d, "cmd.txt"); open(cmd, "w").close()
tail = subprocess.Popen(["tail", "-f", cmd], stdout=subprocess.PIPE, creationflags=fl)
subprocess.Popen([h.BOT_EXE, "--port", str(h.PORT), "--name", "run" + tag, "--web-port", "8300"], stdin=tail.stdout, stdout=open(os.path.join(d, "bot.log"), "w"), stderr=subprocess.STDOUT, creationflags=fl)
time.sleep(15)
open(cmd, "a").write("!end\n")
print("started", d)
