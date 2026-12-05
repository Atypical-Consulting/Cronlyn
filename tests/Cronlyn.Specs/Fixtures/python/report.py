# Writes a run report to CRONLYN_REPORT.
import json
import os

with open(os.environ["CRONLYN_REPORT"], "w", encoding="utf-8") as f:
    json.dump({"summary": "Imported 1200 prices", "metrics": {"rows": 1200, "skipped": 3}}, f)
