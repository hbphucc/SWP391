import { execFileSync } from "node:child_process";
import { randomBytes } from "node:crypto";
import { closeSync, mkdirSync, openSync } from "node:fs";
import { join } from "node:path";

// Named here, because COMPOSE_PROJECT_NAME would win over the file, and "down" would remove that project.
const compose = (args: string[], output: number | "ignore" = "ignore") =>
  execFileSync("docker", ["compose", "-p", "seal-e2e", "-f", join(__dirname, "compose.yml"), ...args], {
    stdio: ["ignore", output, "inherit"],
  });

/** Starts the backend on an empty database, and takes both away afterwards. */
export default async function setup() {
  // The tests read the password from here too.
  process.env.E2E_SECRET = randomBytes(24).toString("hex");
  process.env.E2E_PASSWORD = `Aa1!${randomBytes(12).toString("hex")}`;

  const stop = () => {
    mkdirSync("test-results", { recursive: true });
    const log = openSync("test-results/backend.log", "w");
    try {
      compose(["logs", "--no-color", "api"], log);
    } finally {
      closeSync(log);
      compose(["down", "--volumes", "--remove-orphans", "--rmi", "local"]);
    }
  };

  compose(["down", "--volumes", "--remove-orphans"]); // what an interrupted run left
  try {
    compose(["up", "--detach", "--build", "--quiet-pull"]);
    await untilHealthy();
  } catch (error) {
    stop();
    throw error;
  }
  return stop;
}

async function untilHealthy() {
  for (let second = 0; second < 60; second++) {
    const response = await fetch("http://localhost:5150/health").catch(() => null);
    if (response?.ok) return;
    await new Promise((resolve) => setTimeout(resolve, 1000));
  }
  throw new Error("The backend did not start. See test-results/backend.log.");
}
