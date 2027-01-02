import { QueryClient } from "@tanstack/react-query";
import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { expect, test } from "vitest";
import { fakeApi, renderPage, type Reply } from "@/test/helpers";
import AdminAssignmentsView from "./AdminAssignmentsView";

const team = (id: string, round: string) => ({ teamId: id, teamName: `Team ${id}`, currentRoundId: round });
const judge = (id: string) => ({ id, fullName: `Judge ${id}`, email: `${id}@test.local`, roles: ["Judge"], isApproved: true });
const staff = (userId: string, role: string, roundId: string) => ({
  id: `${role}-${userId}-${roundId}`, userId, fullName: `${role} ${userId}`, email: "round", roundId, roundName: roundId, role, isActive: true,
});
const assignment = (judgeId: string, teams: string[] | null, assignmentIds = [`a-${judgeId}`]) => ({
  assignmentId: assignmentIds[0], assignmentIds, isCategoryWide: teams === null,
  judge: { judgeId, fullName: `Judge ${judgeId}`, email: "" },
  round: { roundId: "r1", roundName: "Round 1" },
  category: { categoryId: "c1", categoryName: "Web", teams: (teams ?? ["A", "B"]).map((id) => ({ teamId: id, teamName: `Team ${id}` })) },
});

/** What the backend answers. A test changes it to play another admin, then refreshes. */
const web = (...teams: ReturnType<typeof team>[]) => ({ categoryId: "c1", categoryName: "Web", teams });
const backend = (assignments: ReturnType<typeof assignment>[]) => ({
  rounds: [{ roundId: "r1", roundName: "Round 1" }, { roundId: "r2", roundName: "Round 2" }],
  categories: [web(team("A", "r1"), team("B", "r1"), team("C", "r2"))],
  assignments,
  mentorships: [{ id: "ma1", mentorUserId: "m1", mentorName: "Mentor m1", mentorEmail: "", teamId: "A", teamName: "Team A", isActive: true }],
  roster: [staff("m1", "Mentor", "r1"), staff("j1", "Judge", "r1"), staff("j2", "Judge", "r1"), staff("j3", "Judge", "r1")],
  summary: [{ roundId: "r1", roundName: "Round 1", roundOrder: 1, teamsInRound: 2, activeJudgeCount: 1, activeMentorCount: 1 }],
  slow: undefined as Promise<void> | undefined,
  refuse: undefined as Reply | undefined, // the answer to assigning a judge
  down: "", // the end of the address that does not work
});

async function open(assignments = [assignment("j1", ["B"]), assignment("j2", null)]) {
  const now = backend(assignments);
  const routes: Record<string, () => Reply | Promise<Reply>> = {
    "GET /events/e1/rounds": () => ({ body: now.rounds }),
    "GET /events/e1/categories": async () => { await now.slow; return { body: now.categories }; },
    "GET /admin/events/e1/registered-mentors": () => ({ body: [] }),
    "GET /admin/events/e1/registered-judges": () => ({ body: [judge("j1"), judge("j2"), judge("j3")] }),
    "GET /admin/round-staff": () => ({ body: now.roster }),
    "GET /admin/mentors/assignments": () => ({ body: now.mentorships }),
    "GET /admin/judge-assignments": () => ({ body: now.assignments }),
    "GET /admin/round-summary-reports/event/e1/round-summary": () => ({ body: now.summary }),
    "POST /admin/judge-assignments": () => now.refuse ?? { body: { message: "Assigned." } },
    // As in the backend, leaving the roster ends what this person had in the round.
    ...Object.fromEntries(now.roster.map(({ id, userId }) => [`DELETE /admin/round-staff/${id}`, () => {
      now.roster = now.roster.filter((item) => item.id !== id);
      now.assignments = now.assignments.filter((item) => item.judge.judgeId !== userId);
      now.mentorships = now.mentorships.filter((item) => item.mentorUserId !== userId);
      return { body: { message: "Removed." } };
    }])),
  };
  const api = fakeApi(Object.fromEntries(Object.entries(routes).map(([route, answer]) => [route, () =>
    now.down && route.endsWith(now.down) ? { status: 503, body: { message: "Unavailable" } } : answer()])));
  // As in the app, where an answer counts as fresh for a minute.
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 60_000 } } });
  const show = () => renderPage(<AdminAssignmentsView eventId="e1" />, client);
  const page = show();
  await screen.findAllByRole("option", { name: "Round 1" });
  const reopen = () => { page.unmount(); show(); };
  return Object.assign(userEvent.setup(), { api, now, reopen });
}

const selectWith = (option: string | RegExp) =>
  screen.getAllByRole("option", { name: option }).map((item) => item.closest("select")!).at(-1)!;

test("choosing a judge shows the teams that judge already has", async () => {
  const user = await open();
  await user.click(screen.getByRole("button", { name: /judge/i }));
  await screen.findByRole("option", { name: /Judge j1 \(round\)/ });
  const teamBox = (id: string) => screen.getByRole("checkbox", { name: `Team ${id}` });

  await user.selectOptions(selectWith(/Judge j1 \(round\)/), "j1");
  await waitFor(() => expect(teamBox("B")).toBeChecked());
  expect(teamBox("A")).not.toBeChecked();

  // What the organiser ticks stays until another judge is chosen.
  await user.click(teamBox("A"));
  expect(teamBox("A")).toBeChecked();

  // j2 has the whole category, and j3 has nothing yet.
  await user.selectOptions(selectWith(/Judge j1 \(round\)/), "j2");
  await waitFor(() => expect(wholeCategory()).toBeChecked());
  await user.selectOptions(selectWith(/Judge j1 \(round\)/), "j3");
  await waitFor(() => expect(wholeCategory()).not.toBeChecked());
  expect(teamBox("A")).not.toBeChecked();
  expect(teamBox("B")).not.toBeChecked();
  expect(selectWith(/Judge j1 \(round\)/)).toHaveValue("j3");
});

const wholeCategory = () => screen.getByRole("radio", { name: "Entire category" });

/** The round picker of the form that holds `select`. */
const roundOf = (select: HTMLSelectElement) =>
  [...select.closest(".glass-card")!.querySelectorAll("select")].find((item) => item.querySelector('option[value="r2"]'))!;

test("a mentor's team is cleared when the round changes", async () => {
  const user = await open();
  await screen.findByRole("option", { name: /Team A/ });
  await user.selectOptions(selectWith(/Team A/), "A");
  expect(selectWith(/Team A/)).toHaveValue("A");

  const round = roundOf(selectWith(/Team A/));
  await user.selectOptions(round, "r2");
  expect(selectWith(/Team C/)).toHaveValue("");
  await user.selectOptions(round, "r1");
  expect(selectWith(/Team A/)).toHaveValue("");
});

/** Opens the judge tab with `judgeId` chosen. */
async function chooseJudge(judgeId: string, assignments?: ReturnType<typeof assignment>[]) {
  const user = await open(assignments);
  await user.click(screen.getByRole("button", { name: /judge/i }));
  await screen.findByRole("option", { name: /Judge j1 \(round\)/ });
  await user.selectOptions(selectWith(/Judge j1 \(round\)/), judgeId);
  await waitFor(() => expect(screen.getByRole("button", { name: "Refresh" })).toBeEnabled()); // loaded
  const sentTeams = () => user.api.sent("POST /admin/judge-assignments").map((call) => (call.body as { teamIds: string[] }).teamIds);
  return { user, sentTeams, assign: screen.getByRole("button", { name: "Assign Judge" }) };
}

test("a judge gets the whole category only when the organiser says so", async () => {
  const { user, sentTeams, assign } = await chooseJudge("j3");
  expect(assign).toBeDisabled(); // no team ticked is not the same as all of them

  await user.click(wholeCategory());
  await user.click(assign);
  await waitFor(() => expect(sentTeams()).toEqual([[]]));
});

test("a team that left the round has to be dropped before the judge is assigned again", async () => {
  const { user, sentTeams, assign } = await chooseJudge("j1", [assignment("j1", ["C", "B"])]);
  const left = screen.getByRole("checkbox", { name: /Team C.*left the round/ });
  expect(left).toBeChecked();
  await user.click(screen.getByRole("checkbox", { name: "Team A" }));
  expect(assign).toBeDisabled();

  await user.click(left);
  expect(screen.queryByRole("checkbox", { name: /Team C/ })).not.toBeInTheDocument();
  await user.click(assign);
  await waitFor(() => expect(sentTeams()).toEqual([["B", "A"]]));
});

test("dropping every team that left does not hand the judge the whole category", async () => {
  const { user, sentTeams, assign } = await chooseJudge("j1", [assignment("j1", ["C"])]);
  await user.click(screen.getByRole("checkbox", { name: /Team C/ }));
  expect(wholeCategory()).not.toBeChecked();
  expect(assign).toBeDisabled();
  expect(sentTeams()).toEqual([]);

  // Saying "the whole category" is enough, whatever was ticked before.
  await user.click(wholeCategory());
  expect(assign).toBeEnabled();
});

test("a judge who is not on the chosen round cannot be assigned", async () => {
  const user = await open();
  await user.click(screen.getByRole("button", { name: /judge/i }));
  await screen.findByRole("option", { name: /Judge j1 \(round\)/ });
  const assign = screen.getByRole("button", { name: "Assign Judge" });
  await user.selectOptions(selectWith(/Judge j1 \(round\)/), "j1");
  await waitFor(() => expect(assign).toBeEnabled());

  await user.click(wholeCategory()); // leaves the judge as the only thing missing
  await user.selectOptions(roundOf(selectWith(/Judge j1 \(round\)/)), "r2");
  await waitFor(() => expect(screen.getByRole("button", { name: "Refresh" })).toBeEnabled()); // loaded
  expect(assign).toBeDisabled();
});

test("a mentor who is not on the chosen round cannot be assigned", async () => {
  const user = await open();
  await screen.findByRole("option", { name: /Mentor m1/ });
  const assign = screen.getByRole("button", { name: "Assign Mentor" });
  await user.selectOptions(selectWith(/Mentor m1/), "m1");
  await user.selectOptions(selectWith(/Team A/), "A");
  expect(assign).toBeEnabled();

  await user.selectOptions(roundOf(selectWith(/Team A/)), "r2");
  await user.selectOptions(selectWith(/Team C/), "C");
  expect(assign).toBeDisabled();
});

const refresh = async (user: Awaited<ReturnType<typeof open>>) => {
  await user.click(screen.getByRole("button", { name: "Refresh" }));
  await waitFor(() => expect(screen.getByRole("button", { name: "Refresh" })).toBeEnabled());
};

test("refreshing shows that a team has left the round since", async () => {
  const { user, assign } = await chooseJudge("j1");
  await user.click(screen.getByRole("checkbox", { name: "Team A" }));
  expect(assign).toBeEnabled();

  user.now.categories = [web(team("A", "r1"), team("B", "r2"), team("C", "r2"))];
  await refresh(user);
  expect(screen.getByRole("checkbox", { name: /Team B.*left the round/ })).toBeChecked();
  expect(screen.getByRole("checkbox", { name: "Team A" })).toBeChecked(); // not saved yet, and not lost
  expect(assign).toBeDisabled();
});

test("nothing can be assigned while the teams are being refreshed", async () => {
  const { user, assign } = await chooseJudge("j1");
  expect(assign).toBeEnabled();
  let finish = () => {};
  user.now.slow = new Promise((resolve) => { finish = resolve; });
  await user.click(screen.getByRole("button", { name: "Refresh" }));
  await waitFor(() => expect(user.api.sent("GET /events/e1/categories")).toHaveLength(2));
  await new Promise((resolve) => setTimeout(resolve, 50)); // everything else has answered
  expect(assign).toBeDisabled();
  finish();
  await waitFor(() => expect(assign).toBeEnabled());
});

test("refreshing keeps the round and category while they still exist", async () => {
  const { user } = await chooseJudge("j1");
  const mobile = { categoryId: "c2", categoryName: "Mobile", teams: [team("D", "r2")] };
  user.now.categories = [...user.now.categories, mobile];
  await refresh(user);

  const form = within(screen.getByRole("button", { name: "Assign Judge" }).closest<HTMLElement>(".glass-card")!);
  const [round, category] = form.getAllByRole("combobox");
  await user.selectOptions(round, "r2");
  await user.selectOptions(category, "c2");
  await waitFor(() => expect(screen.getByRole("button", { name: "Refresh" })).toBeEnabled());

  user.now.categories = [user.now.categories[0], { ...mobile, teams: [...mobile.teams, team("E", "r2")] }];
  await refresh(user);
  expect(screen.getByRole("checkbox", { name: "Team E" })).toBeInTheDocument();
  expect([round, category].map((select) => (select as HTMLSelectElement).value)).toEqual(["r2", "c2"]);

  user.now.categories = [user.now.categories[0]];
  await refresh(user);
  expect([round, category].map((select) => (select as HTMLSelectElement).value)).toEqual(["r2", "c1"]);
});

test("refreshing keeps the ticks when only another judge's assignment changed", async () => {
  const { user } = await chooseJudge("j1", [assignment("j1", ["B", "C"])]);
  await user.click(screen.getByRole("checkbox", { name: "Team A" }));
  user.now.assignments = [assignment("j3", ["A"]), assignment("j1", ["C", "B"])]; // same teams in another order
  await refresh(user);
  expect(screen.getByRole("checkbox", { name: "Team A" })).toBeChecked();

  // This judge's own teams were changed, so what is saved now is shown.
  user.now.assignments = [assignment("j1", ["A"])];
  await refresh(user);
  expect(screen.getByRole("checkbox", { name: "Team B" })).not.toBeChecked();
});

test("refreshing updates the teams a mentor can get", async () => {
  const user = await open();
  await screen.findByRole("option", { name: /Team A/ });
  const rounds = screen.getAllByRole("option", { name: "Round 2" }).map((item) => item.closest("select")!);
  expect(rounds).toHaveLength(2); // the roster's and the mentor's
  for (const round of rounds) await user.selectOptions(round, "r2");
  await user.selectOptions(selectWith(/Team C/), "C");

  user.now.categories = [web(team("A", "r2"), team("B", "r1"), team("C", "r1"))];
  await refresh(user);
  expect(screen.queryByRole("option", { name: /Team C/ })).not.toBeInTheDocument();
  expect(selectWith(/Team A/)).toHaveValue("");
  expect(rounds.map((round) => round.value)).toEqual(["r2", "r2"]);
});

test("refreshing updates the summary", async () => {
  const user = await open();
  await user.click(screen.getByRole("button", { name: "Round Summary" }));
  await screen.findByRole("cell", { name: "2" });
  user.now.summary = [{ ...user.now.summary[0], teamsInRound: 7 }];
  await refresh(user);
  expect(screen.getByRole("cell", { name: "7" })).toBeInTheDocument();
});

test("opening the screen again right after a round was closed shows where the teams are now", async () => {
  const user = await open();
  await screen.findByRole("option", { name: /Team B/ });
  user.now.rounds = [user.now.rounds[0], { roundId: "r3", roundName: "Round 3" }];
  user.now.categories = [web(team("A", "r1"), team("B", "r2"))];
  user.reopen();
  await waitFor(() => expect(screen.queryByRole("option", { name: /Team B/ })).not.toBeInTheDocument());
  expect(screen.getByRole("option", { name: /Team A/ })).toBeInTheDocument();
  expect(screen.getAllByRole("option", { name: "Round 3" })).not.toHaveLength(0);
});

test.each(["/rounds", "/categories", "/registered-judges", "/round-staff", "GET /admin/judge-assignments"])(
  "a judge cannot be assigned after %s could not be refreshed", async (address) => {
    const { user, sentTeams, assign } = await chooseJudge("j2"); // has the whole category
    expect(assign).toBeEnabled();

    // Someone else gives j2 one team, and this screen does not hear of it.
    user.now.assignments = [assignment("j2", ["A"])];
    user.now.down = address;
    await refresh(user);
    expect(assign).toBeDisabled();
    expect(screen.getByText(/could not be loaded and may be out of date/)).toBeInTheDocument();
    await user.click(assign);
    expect(sentTeams()).toEqual([]);

    user.now.down = "";
    await refresh(user);
    expect(screen.queryByText(/could not be loaded and may be out of date/)).not.toBeInTheDocument();
    expect(screen.getByRole("checkbox", { name: "Team A" })).toBeChecked();
    await user.click(assign);
    await waitFor(() => expect(sentTeams()).toEqual([["A"]]));
  },
);

test("a mentor cannot be assigned after the teams could not be refreshed", async () => {
  const user = await open();
  await screen.findByRole("option", { name: /Mentor m1/ });
  await user.selectOptions(selectWith(/Mentor m1/), "m1");
  await user.selectOptions(selectWith(/Team A/), "A");
  user.now.down = "/categories";
  await refresh(user);
  expect(screen.getByRole("button", { name: "Assign Mentor" })).toBeDisabled();
});

test("the summary counts a judge who was assigned a moment ago", async () => {
  const user = await open();
  await user.click(screen.getByRole("button", { name: "Round Summary" }));
  await screen.findByRole("cell", { name: "2" });
  await user.click(screen.getByRole("button", { name: "Judge Assignments" }));
  user.now.summary = [{ ...user.now.summary[0], activeJudgeCount: 5 }];
  await user.click(screen.getByRole("button", { name: "Round Summary" }));
  expect(await screen.findByRole("cell", { name: "5" })).toBeInTheDocument();
});

/** The buttons of one list, such as "Round Staff Roster". */
const removeButtons = (list: string) =>
  within(screen.getByText(list).closest<HTMLElement>(".glass-card")!).getAllByRole("button", { name: "Remove" });

test.each([
  ["Mentor Assignments", "Active Mentor Assignments", "GET /admin/mentors/assignments"],
  ["Judge Assignments", "Active Judge Assignments", "GET /admin/judge-assignments"],
])("under %s nobody can be removed after a refresh that failed", async (tab, list, address) => {
  const user = await open();
  await user.click(screen.getByRole("button", { name: tab }));
  const buttons = () => [...removeButtons("Round Staff Roster"), ...removeButtons(list)];
  await waitFor(() => buttons().forEach((button) => expect(button).toBeEnabled()));

  user.now.down = address;
  await refresh(user);
  buttons().forEach((button) => expect(button).toBeDisabled());

  user.now.down = "";
  await refresh(user);
  buttons().forEach((button) => expect(button).toBeEnabled());
});

test.each([
  ["Judge Assignments", "Active Judge Assignments", "Judge j1", 1],
  ["Mentor Assignments", "Active Mentor Assignments", "Mentor m1", 0],
])("under %s, taking someone off the roster takes their assignments off the list", async (tab, list, name, index) => {
  const user = await open();
  await user.click(screen.getByRole("button", { name: tab }));
  const listed = () => within(screen.getByText(list).closest<HTMLElement>(".glass-card")!).queryByText(name);
  await waitFor(() => expect(listed()).toBeInTheDocument());

  await waitFor(() => expect(removeButtons("Round Staff Roster")[index]).toBeEnabled());
  await user.click(removeButtons("Round Staff Roster")[index]);
  await waitFor(() => expect(listed()).not.toBeInTheDocument());
});

test("assigning says which assignment was on the screen, and shows when that one is old", async () => {
  const { user, assign } = await chooseJudge("j1", [assignment("j1", ["B"], ["a1"])]);
  const lastSent = () => user.api.sent("POST /admin/judge-assignments").at(-1)?.body;
  await user.click(screen.getByRole("checkbox", { name: "Team A" }));

  // Meanwhile someone else has saved.
  user.now.assignments = [assignment("j1", ["A"], ["a2"])];
  user.now.refuse = { status: 409, body: { code: "AssignmentChanged", message: "Someone else has changed this." } };
  await user.click(assign);
  expect(await screen.findByText("Someone else has changed this.")).toBeInTheDocument();
  expect(lastSent()).toMatchObject({ teamIds: ["B", "A"], expectedAssignmentIds: ["a1"] });

  user.now.refuse = undefined;
  await refresh(user);
  expect(screen.getByRole("checkbox", { name: "Team B" })).not.toBeChecked();
  await user.click(assign);
  await waitFor(() => expect(lastSent()).toMatchObject({ teamIds: ["A"], expectedAssignmentIds: ["a2"] }));
});

test("assigning a judge who has nothing says so", async () => {
  const { user, assign } = await chooseJudge("j3");
  await user.click(wholeCategory());
  await user.click(assign);
  await waitFor(() => expect(user.api.sent("POST /admin/judge-assignments")).toHaveLength(1));
  expect(user.api.sent("POST /admin/judge-assignments")[0].body).toMatchObject({ teamIds: [], expectedAssignmentIds: [] });
});
