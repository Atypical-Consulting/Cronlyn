// Starts a child process, prints both process ids, then waits until it is stopped.
// The payload's "onSigterm" says what SIGTERM does: "exit" (print "stopping", stop the child, exit 0),
// "continue" (print "stopping", keep running) or "ignore".
import { spawn } from "node:child_process";
import { readFileSync } from "node:fs";

const mode = JSON.parse(readFileSync(0, "utf8"))?.onSigterm ?? "exit";
const child = spawn(process.execPath, ["-e", "setInterval(() => {}, 3600000)"], { stdio: "ignore" });

process.on("SIGTERM", () => {
  if (mode === "ignore") {
    return;
  }

  console.log("stopping");
  if (mode === "exit") {
    child.kill("SIGKILL");
    process.exit(0);
  }
});
console.log(`pids: ${process.pid} ${child.pid}`);
setInterval(() => {}, 3600000);
