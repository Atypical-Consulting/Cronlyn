# /// script
# dependencies = ["pandas>=2.2"]
# ///
# Sums the "amount" column of the CSV named in the payload with pandas (resolved by uv) and writes a run report.
import json
import os
import sys

import pandas as pd

payload = json.load(sys.stdin)
df = pd.read_csv(payload["path"])
total = int(df["amount"].sum())
print(f"{len(df)} rows, total {total}")

with open(os.environ["CRONLYN_REPORT"], "w", encoding="utf-8") as f:
    json.dump({"summary": f"Summed {len(df)} rows: {total}", "metrics": {"rows": len(df), "total": total}}, f)
