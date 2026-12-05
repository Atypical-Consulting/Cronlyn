// Converts the payload's duration to days with the npm package "ms" (installed by npm ci), then writes a run report.
import { readFileSync, writeFileSync } from "node:fs";
import ms from "ms";

const { duration } = JSON.parse(readFileSync(0, "utf8"));
const days = ms(duration) / ms("1d");
console.log(`${duration} is ${days} days`);
writeFileSync(process.env.CRONLYN_REPORT, JSON.stringify({ summary: `${duration} is ${days} days`, metrics: { days } }));
