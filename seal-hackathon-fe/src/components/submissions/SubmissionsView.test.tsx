import { act, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, expect, test, vi } from "vitest";
import { fakeApi, renderPage } from "@/test/helpers";
import type { TeamDto } from "@/components/team/teamTypes";
import SubmissionsView from "./SubmissionsView";

const team = (over: Partial<TeamDto> = {}): TeamDto => ({
  teamId: "t", teamName: "Team", status: "Approved", leaderId: "me", eventStatus: "Ongoing",
  category: { categoryId: "c", categoryName: "Web", eventId: "e", eventName: "Event" },
  currentRound: { roundId: "A", roundName: "Round A" },
  members: [],
  ...over,
});

const submission = (round: string) => ({
  submissionId: round, repositoryUrl: `https://github.com/team/${round}`, slideUrl: `https://example.org/${round}.pdf`,
  round: { roundId: round, roundName: `Round ${round}` },
});

/** Opens the page. What the backend then answers can be changed through `now.teams`. */
function openPage(first: TeamDto, submissions: unknown[] = [], others: TeamDto[] = []) {
  const now = { teams: [first, ...others] };
  const api = fakeApi({
    "GET /Auth/me": { body: { id: "me", fullName: "Me", email: "me@example.com", roles: ["TeamLeader"] } },
    "GET /teams/mine": () => ({ body: now.teams }),
    "GET /submissions/team/t": { body: submissions },
    "GET /submissions/team/later": { body: [] },
    "POST /submissions": {},
  });
  renderPage(<SubmissionsView />);
  return { api, now };
}

const wait = (ms: number) => act(() => vi.advanceTimersByTimeAsync(ms));
const repository = () => screen.findByPlaceholderText(/github\.com/);

beforeEach(() => {
  localStorage.clear();
  vi.useFakeTimers({ shouldAdvanceTime: true });
});
afterEach(() => vi.useRealTimers());

test("a team waiting on the page gets the task and the form when the event starts", async () => {
  const { now } = openPage(team({ eventStatus: "Published", promptFileName: "task.pdf" }));
  expect(await screen.findByRole("button", { name: "Locked" })).toBeDisabled();
  expect(await repository()).toBeDisabled();

  now.teams = [team({ promptFileName: "task.pdf", promptDocumentId: "1" })];
  await wait(6000);

  expect(screen.getByRole("button", { name: "Download Prompt" })).toBeEnabled();
  await waitFor(async () => expect(await repository()).toBeEnabled());
});

test.each([
  ["without a project", [submission("A")], ""],
  ["with a project", [submission("A"), submission("B")], "https://github.com/team/B"],
])("the next round, %s, starts with its own form", async (_, submissions, expected) => {
  const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime });
  const { api, now } = openPage(team(), submissions);
  await waitFor(async () => expect(await repository()).toHaveValue("https://github.com/team/A"));
  await user.click(screen.getByRole("checkbox"));
  expect(screen.getByRole("checkbox")).toBeChecked();

  now.teams = [team({ currentRound: { roundId: "B", roundName: "Round B" } })];
  await wait(6000);

  await waitFor(async () => expect(await repository()).toHaveValue(expected));
  expect(screen.getByText("Round B")).toBeInTheDocument();
  expect(screen.getByRole("checkbox")).not.toBeChecked();
  expect(api.sent("POST /submissions")).toHaveLength(0);
});

test("what is being typed stays while the page keeps itself up to date", async () => {
  const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime });
  const { api } = openPage(team(), [submission("A")]);
  await waitFor(async () => expect(await repository()).toHaveValue("https://github.com/team/A"));
  await user.type(await repository(), "-new");

  await wait(12_000);

  expect(api.sent("GET /teams/mine").length).toBeGreaterThan(2);
  expect(await repository()).toHaveValue("https://github.com/team/A-new");
});

test.each(["Completed", "Cancelled"])("a %s event is not asked about again", async (eventStatus) => {
  const { api } = openPage(team({ eventStatus }));
  await repository();
  await wait(30_000);
  expect(api.sent("GET /teams/mine")).toHaveLength(1);
});

test("another event starting does not take the page, or what is typed, away from the team shown", async () => {
  const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime });
  const later = { teamId: "later", teamName: "Later" };
  const { now } = openPage(team(), [], [team({ ...later, eventStatus: "Published" })]);
  const selector = await screen.findByLabelText("Event and team");
  await user.type(await repository(), "https://github.com/team/draft");

  now.teams = [team(later), team()]; // the backend puts the event that started last first
  await wait(6000);

  expect(selector).toHaveValue("t");
  expect(await repository()).toHaveValue("https://github.com/team/draft");

  await user.selectOptions(selector, "later");
  expect(selector).toHaveValue("later");
  await waitFor(async () => expect(await repository()).toHaveValue(""));

  now.teams = [team()]; // the chosen team is gone
  await wait(6000);
  expect(screen.queryByText("You are not in a team")).not.toBeInTheDocument();
  await waitFor(async () => expect(await repository()).toBeEnabled());
});

test("when the team shown is gone, the page moves to one that is left", async () => {
  const later = team({ teamId: "later", teamName: "Later", currentRound: { roundId: "L", roundName: "Round L" } });
  const { now } = openPage(team(), [], [later]);
  expect(await screen.findByText("Round A")).toBeInTheDocument();

  now.teams = [later];
  await wait(6000);

  expect(await screen.findByText("Round L")).toBeInTheDocument();
});
