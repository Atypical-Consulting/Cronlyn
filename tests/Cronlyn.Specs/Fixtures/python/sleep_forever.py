# Starts a child process, prints both process ids, then sleeps until it is stopped.
# The payload's "onSigterm" says what SIGTERM does: "exit" (print "stopping", stop the child, exit 0),
# "continue" (print "stopping", keep running) or "ignore".
import json
import os
import signal
import subprocess
import sys
import time

mode = (json.load(sys.stdin) or {}).get("onSigterm", "exit")
child = subprocess.Popen([sys.executable, "-c", "import time; time.sleep(3600)"])


def on_sigterm(signum, frame):
    print("stopping", flush=True)
    if mode == "exit":
        child.kill()
        child.wait()
        sys.exit(0)


signal.signal(signal.SIGTERM, signal.SIG_IGN if mode == "ignore" else on_sigterm)
print(f"pids: {os.getpid()} {child.pid}", flush=True)
while True:
    time.sleep(3600)
