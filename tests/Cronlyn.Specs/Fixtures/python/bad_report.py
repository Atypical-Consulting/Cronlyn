# Writes a run report that is not JSON, then exits with 0.
import os

with open(os.environ["CRONLYN_REPORT"], "w", encoding="utf-8") as f:
    f.write("not json")
