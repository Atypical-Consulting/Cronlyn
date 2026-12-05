# Prints its standard input, its arguments and the CRONLYN_ variables.
import json
import os
import sys

print("stdin: " + sys.stdin.read())
print("argv: " + json.dumps(sys.argv[1:]))
for name in ("CRONLYN_JOB_ID", "CRONLYN_JOB_NAME", "CRONLYN_ATTEMPT"):
    print(f"{name}={os.environ.get(name, '')}")
