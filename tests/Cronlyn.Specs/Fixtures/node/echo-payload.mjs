// Prints its standard input, its arguments and the CRONLYN_ variables.
import { readFileSync } from "node:fs";

console.log(`stdin: ${readFileSync(0, "utf8")}`);
console.log(`argv: ${JSON.stringify(process.argv.slice(2))}`);
for (const name of ["CRONLYN_JOB_ID", "CRONLYN_JOB_NAME", "CRONLYN_ATTEMPT"]) {
  console.log(`${name}=${process.env[name] ?? ""}`);
}
