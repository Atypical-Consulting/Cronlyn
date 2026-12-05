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
# Short sleeps: Python runs a signal handler between bytecodes, and a SIGTERM that lands after the last check but before sleep() blocks
# is not handled until sleep() returns. The test sends it right after reading the pids line, while this loop starts: with
# time.sleep(3600) a slow machine sometimes printed "stopping" an hour late.
while True:
    time.sleep(0.1)
