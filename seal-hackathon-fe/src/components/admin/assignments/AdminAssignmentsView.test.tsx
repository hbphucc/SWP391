import { screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { expect, test } from "vitest";
import { fakeApi, renderPage } from "@/test/helpers";
import AdminAssignmentsView from "./AdminAssignmentsView";

const team = (id: string, round: string) => ({ teamId: id, teamName: `Team ${id}`, currentRoundId: round });
const judge = (id: string) => ({ id, fullName: `Judge ${id}`, email: `${id}@test.local`, roles: ["Judge"], isApproved: true });
const staff = (userId: string, role: string, roundId: string) => ({
  id: `${role}-${userId}-${roundId}`, userId, fullName: `${role} ${userId}`, email: "round", roundId, roundName: roundId, role, isActive: true,
});
const assignment = (judgeId: string, teams: string[] | null) => ({
  assignmentId: `a-${judgeId}`, isCategoryWide: teams === null,
  judge: { judgeId, fullName: `Judge ${judgeId}`, email: "" },
  round: { roundId: "r1", roundName: "Round 1" },
  category: { categoryId: "c1", categoryName: "Web", teams: (teams ?? ["A", "B"]).map((id) => ({ teamId: id, teamName: `Team ${id}` })) },
});

async function open(assignments = [assignment("j1", ["B"]), assignment("j2", null)]) {
  const api = fakeApi({
    "GET /events/e1/rounds": { body: [{ roundId: "r1", roundName: "Round 1" }, { roundId: "r2", roundName: "Round 2" }] },
    "GET /events/e1/categories": {
      body: [{ categoryId: "c1", categoryName: "Web", teams: [team("A", "r1"), team("B", "r1"), team("C", "r2")] }],
    },
    "GET /admin/events/e1/registered-mentors": { body: [] },
    "GET /admin/events/e1/registered-judges": { body: [judge("j1"), judge("j2"), judge("j3")] },
    "GET /admin/round-staff": {
      body: [staff("m1", "Mentor", "r1"), staff("j1", "Judge", "r1"), staff("j2", "Judge", "r1"), staff("j3", "Judge", "r1")],
    },
    "GET /admin/mentors/assignments": { body: [] },
    "GET /admin/judge-assignments": { body: assignments },
    "POST /admin/judge-assignments": { body: { message: "Assigned." } },
  });
  renderPage(<AdminAssignmentsView eventId="e1" />);
  await screen.findAllByRole("option", { name: "Round 1" });
  return Object.assign(userEvent.setup(), { api });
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
