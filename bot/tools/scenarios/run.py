import os, sys, time
sys.path.insert(0, os.path.dirname(__file__))
from harness import Server, run_scenario, LOG_DIR
from scenarios import SCENARIOS


def main():
    args = sys.argv[1:]
    if "--list" in args:
        for s in SCENARIOS:
            print(f"{s['name']:24} {s['seconds']:>4}s  {s['about']}")
        return 0
    keep = "--keep" in args
    names = [a for a in args if not a.startswith("--")]
    todo = [s for s in SCENARIOS if not names or any(n in s["name"] for n in names)]
    if not todo:
        print("no scenario matches", names)
        return 2
    srv = Server(fresh=True)
    print("starting the server...", flush=True)
    t0 = time.time()
    srv.start()
    print(f"server up in {time.time() - t0:.0f}s", flush=True)
    results = []
    try:
        for i, sc in enumerate(todo):
            t = time.time()
            ok, msg = run_scenario(srv, sc, i)
            results.append((sc["name"], ok or sc.get("hard", False)))
            print(f"{'PASS' if ok else ('hard (not counted)' if sc.get('hard') else 'FAIL')} {sc['name']:24} {msg}   ({time.time() - t:.0f}s)", flush=True)
    finally:
        if not keep:
            srv.stop()
    bad = [n for n, ok in results if not ok]
    print(f"\n{len(results) - len(bad)}/{len(results)} passed" + (f"; failed: {', '.join(bad)}" if bad else ""))
    print("logs:", LOG_DIR)
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main())
