// MODE=requests asks for one thing at a time, to see what each request costs.
// MODE=people has PEOPLE of them use the site at once, at the pace the pages really poll.
import http from "k6/http";
import crypto from "k6/crypto";
import { check, sleep } from "k6";
import exec from "k6/execution";
import { Trend } from "k6/metrics";

const API = "http://api:8080/api";
const PEOPLE = Number(__ENV.PEOPLE || 100);

const id = (name) => crypto.md5(name, "hex").replace(/(.{8})(.{4})(.{4})(.{4})(.{12})/, "$1-$2-$3-$4-$5");
const FINISHED = 18; // events 1 to 18 are over, 19 is being judged, 20 is open for registration
const event = id("event 18");

// [name, who asks, path]
const REQUESTS = [
  ["Events", null, "/events"],
  ["One event", null, `/events/${event}`],
  ["Winners of an event", null, `/ranking/round/${id("round 2 of 18")}`],
  ["Ranking, first round", null, `/ranking/round/${id("round 1 of 18")}`],
  ["Ranking, overall", null, `/ranking/event/${event}`],
  ["Event report", null, `/ranking/event/${event}/report`],
  ["My teams", "student4321", "/teams/mine"],
  ["My invitations", "student4321", "/teams/invitations/received"],
  ["Team chat", "student4321", `/teams/${id("team 1 of 19")}/chat`],
  ["Notifications", "student4321", "/notifications?page=1"],
  ["Teams to join", "student4900", "/teams/recruiting"],
  ["Judge's dashboard", "judge0", "/judge/dashboard"],
  ["Judge's scoring queue", "judge0", "/submissions/scoring-queue"],
  ["Admin: teams", "admin", `/admin/teams?eventId=${event}`],
  ["Admin: broadcasts", "admin", "/notifications/broadcast-history"],
  ["Admin: audit log", "admin", "/admin/audit-logs?page=1"],
];
const trends = REQUESTS.map((_, i) => new Trend(`request_${i}`, true));
const answers = new Trend("answers", true); // everything except signing in
const sizes = REQUESTS.map((_, i) => new Trend(`size_${i}`));

export const options = {
  scenarios: __ENV.MODE === "people"
    ? { people: { executor: "constant-vus", exec: "people", vus: PEOPLE, duration: "40s", gracefulStop: "30s" } }
    : { requests: { executor: "per-vu-iterations", exec: "requests", vus: 1, iterations: 1, maxDuration: "5m" } },
  setupTimeout: "2m",
  summaryTrendStats: ["med", "p(95)", "p(99)", "max", "count"],
  thresholds: { checks: ["rate==1"] },
};

// Signing in is limited to ten a minute for each address, so everybody has their own.
function signIn(name, n) {
  const response = http.post(`${API}/auth/login`, JSON.stringify({ email: `${name}@example.com`, password: __ENV.BENCH_PASSWORD }), {
    headers: { "Content-Type": "application/json", Origin: "http://benchmark", "X-Forwarded-For": `10.0.${n >> 8}.${n & 255}` },
    tags: { name: "sign in" },
  });
  const cookie = response.cookies.seal_token;
  if (!cookie) throw new Error(`${name} could not sign in: ${response.status} ${response.body}`);
  return cookie[0].value;
}

const isStudent = (vu) => vu % 10 < 6;
const isJudge = (vu) => vu % 10 === 6;
// 36 of the 60 students in the first fifteen teams of event 19, because only VUs ending in 0 to 5
// are students. They share accounts, or signing in would take longer than the test.
const student = (vu) => (vu - 1) % 60;
const nameOf = (vu) => (isJudge(vu) ? `judge${(vu / 10 | 0) % 9}` : isStudent(vu) ? `student${4321 + student(vu)}` : null);

export function setup() {
  const names = __ENV.MODE === "people"
    ? Array.from({ length: PEOPLE }, (_, i) => nameOf(i + 1))
    : REQUESTS.map(([, who]) => who);
  const tokens = {};
  names.forEach((name, n) => {
    if (name && !tokens[name]) tokens[name] = signIn(name, n);
  });
  return tokens;
}

function get(path, token, name) {
  const response = http.get(`${API}${path}`, {
    headers: token ? { Cookie: `seal_token=${token}` } : {}, tags: { name }, timeout: "30s",
  });
  answers.add(response.timings.duration);
  check(response, { "answered": (r) => r.status === 200 });
  return response;
}

export function requests(tokens) {
  REQUESTS.forEach(([name, who, path], i) => {
    for (let n = 0; n < 5; n++) get(path, tokens[who], name); // warm up
    const until = Date.now() + 2500;
    for (let n = 0; n < 200 && (n < 10 || Date.now() < until); n++) {
      const response = get(path, tokens[who], name);
      trends[i].add(response.timings.duration);
      sizes[i].add(response.body.length);
    }
  });
}

/** Six in ten have their team page open, one is a judge, and three look at events and results. */
export function people(tokens) {
  const vu = exec.vu.idInTest;
  const token = tokens[nameOf(vu)];
  if (exec.vu.iterationInScenario === 0) sleep(Math.random() * 3); // nobody arrives together

  if (isStudent(vu)) {
    get("/teams/mine", token, "My teams");
    get("/teams/invitations/received", token, "My invitations");
    get(`/teams/${id(`team ${Math.floor(student(vu) / 4) + 1} of 19`)}/chat`, token, "Team chat");
    sleep(3);
  } else if (isJudge(vu)) {
    get("/judge/dashboard", token, "Judge's dashboard");
    sleep(5);
  } else {
    const n = 1 + Math.floor(Math.random() * FINISHED);
    get("/events", null, "Events");
    sleep(3);
    get(`/ranking/round/${id(`round 2 of ${n}`)}`, null, "Winners of an event");
    sleep(3);
    get(`/ranking/event/${id(`event ${n}`)}`, null, "Ranking, overall");
    sleep(3);
  }
}

const ms = (value) => (value < 10 ? value.toFixed(1) : value.toFixed(0));

export function handleSummary({ metrics }) {
  const failed = metrics.checks.values.fails;
  if (__ENV.MODE === "people") {
    const time = metrics.answers.values;
    return { stdout: `| ${PEOPLE} | ${metrics.checks.values.passes + failed} | ${ms(time.med)} | ${ms(time["p(95)"])} | ${ms(time["p(99)"])} | ${failed} |\n` };
  }
  const rows = REQUESTS.map(([name], i) => {
    const time = metrics[`request_${i}`].values;
    return `| ${name} | ${ms(time.med)} | ${ms(time["p(95)"])} | ${(metrics[`size_${i}`].values.med / 1024).toFixed(1)} | ${time.count} |`;
  });
  return { stdout: ["| Request | Median ms | 95% within ms | Answer KB | Requests |", "|---|---:|---:|---:|---:|", ...rows, `Failed: ${failed}`, ""].join("\n") };
}
