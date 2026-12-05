// Writes a run report to CRONLYN_REPORT.
import { writeFileSync } from "node:fs";

writeFileSync(process.env.CRONLYN_REPORT, JSON.stringify({ summary: "42 contacts synced", metrics: { contacts: 42 } }));
