import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, expect, test, vi } from "vitest";
import { fakeApi, renderPage } from "@/test/helpers";
import MatchmakingView from "@/components/matchmaking/MatchmakingView";
import SubmissionsView from "@/components/submissions/SubmissionsView";
import TeamsView from "./TeamsView";
import { teamPermissions, type TeamDto } from "./teamTypes";

vi.mock("next/navigation", () => ({ useRouter: () => ({ push: vi.fn() }) }));
vi.mock("./TeamChatPanel", () => ({ default: () => null }));

const member = (userId: string) => ({ userId, fullName: `Name ${userId}`, email: `${userId}@example.com` });

const team = (name: string, eventStatus: string, over: Partial<TeamDto> = {}): TeamDto => ({
  teamId: name, teamName: `Team ${name}`, status: "Pending", leaderId: "me", eventStatus,
  category: { categoryId: `c-${name}`, categoryName: "Web", eventId: `e-${name}`, eventName: `Event ${name}` },
  currentRound: { roundId: `r-${name}`, roundName: "Round 1" },
  members: [member("me"), member("a"), member("b")],
  ...over,
});

const me = { id: "me", fullName: "Me", email: "me@example.com", roles: ["TeamLeader"] };

function openPage(page: React.ReactNode, teams: TeamDto[], routes: Parameters<typeof fakeApi>[0] = {}) {
  const api = fakeApi({
    "GET /Auth/me": { body: me },
    "GET /Events": { body: [] },
    "GET /teams/invitations/received": { body: [] },
    "GET /teams/mine": { body: teams },
    ...routes,
  });
  renderPage(page);
  return api;
}

const choose = async (name: string) =>
  userEvent.selectOptions(await screen.findByLabelText("Event and team"), name);

beforeEach(() => localStorage.clear());

test("Someone in two events chooses the team, and every change names that team", async () => {
  const api = openPage(<TeamsView />, [team("now", "Ongoing"), team("next", "Published")], {
    "PUT /teams/next": {},
    "DELETE /teams/next/members/a": {},
    "POST /teams/next/leave": {},
  });

  expect(await screen.findByRole("heading", { name: "Team now" })).toBeInTheDocument();
  await choose("next");
  expect(screen.getByRole("heading", { name: "Team next" })).toBeInTheDocument();

  const name = screen.getByLabelText("Team Name");
  expect(name).toHaveValue("Team next");
  await userEvent.type(name, "!");
  await userEvent.click(screen.getByRole("button", { name: "Save" }));
  await waitFor(() => expect(api.sent("PUT /teams/next")[0]?.body).toEqual({ teamName: "Team next!" }));

  await userEvent.click(screen.getAllByRole("button", { name: /Kick/ })[0]);
  await userEvent.click(within(await screen.findByRole("dialog")).getByRole("button", { name: "Kick" }));
  await waitFor(() => expect(api.sent("DELETE /teams/next/members/a")).toHaveLength(1));

  await userEvent.click(screen.getByRole("button", { name: "Disband Team" }));
  await userEvent.click(await screen.findByRole("button", { name: "Disband" }));
  await waitFor(() => expect(api.sent("POST /teams/next/leave")).toHaveLength(1));

  await choose("now");
  expect(screen.getByLabelText("Team Name")).toHaveValue("Team now"); // not the draft of the other team
});

test("A team in a past event does not keep its member out of a new one", async () => {
  const deadline = new Date(Date.now() + 86_400_000).toISOString();
  const event = (id: string) => ({
    eventId: id, eventName: id, registrationEndDate: deadline,
    categories: [{ categoryId: `c-${id}`, categoryName: `Track of ${id}`, teamCount: 0 }],
  });
  openPage(<TeamsView />, [team("old", "Completed", { status: "Champion" })], {
    "GET /Events": { body: [event("e-old"), event("e-new")] },
    "GET /teams/invitations/received": {
      body: [{ id: "i1", teamId: "x", teamName: "Newcomers", inviterUserName: "Lan", status: "Pending" }],
    },
  });

  expect(await screen.findByText("Newcomers")).toBeInTheDocument();
  await userEvent.click(await screen.findByRole("button", { name: /Create a team for another event/ }));
  expect(await screen.findByRole("option", { name: /Track of e-new/ })).toBeInTheDocument();
  expect(screen.queryByRole("option", { name: /Track of e-old/ })).not.toBeInTheDocument();
  expect(screen.queryByRole("button", { name: /Disband|Leave|Kick/ })).not.toBeInTheDocument();
});

test("A failed request is not shown as having no team", async () => {
  let reply = { status: 500, body: { message: "Database is down." } as unknown };
  openPage(<TeamsView />, [], { "GET /teams/mine": () => reply });

  expect(await screen.findByText("Could not load your teams")).toBeInTheDocument();
  reply = { status: 200, body: [team("now", "Ongoing")] };
  await userEvent.click(screen.getByRole("button", { name: /Retry/ }));
  expect(await screen.findByRole("heading", { name: "Team now" })).toBeInTheDocument();
});

test("Links typed for one team are not left in the form of another", async () => {
  const link = "https://github.com/example/second";
  const approved = { status: "Approved" };
  openPage(<SubmissionsView />, [team("one", "Ongoing", approved), team("two", "Ongoing", approved)], {
    "GET /submissions/team/one": { body: [] },
    "GET /submissions/team/two": {
      body: [{ submissionId: "s", repositoryUrl: link, round: { roundId: "r-two", roundName: "Round 1" } }],
    },
  });

  const repository = async () => (await screen.findAllByPlaceholderText(/github\.com/))[0];
  await userEvent.type(await repository(), "https://github.com/example/first");
  await choose("two");
  await waitFor(async () => expect(await repository()).toHaveValue(link));
  await choose("one");
  await waitFor(async () => expect(await repository()).toHaveValue(""));
});

test("An invitation comes from the chosen team, and a finished team invites nobody", async () => {
  const teams = [team("one", "Published"), team("two", "Published"), team("old", "Completed")];
  const api = openPage(<MatchmakingView />, teams, {
    "GET /matchmaking/suggestions": { body: [{ id: "u9", name: "Lan", role: null, skills: [], matchReasons: [] }] },
    "POST /teams/invitations": {},
  });

  await choose("two");
  expect(screen.queryByRole("option", { name: /Team old/ })).not.toBeInTheDocument();
  await waitFor(() => expect(api.sent("GET /matchmaking/suggestions").at(-1)?.url).toContain("teamId=two"));
  await userEvent.click(await screen.findByRole("button", { name: /Invite/ }));
  await waitFor(() =>
    expect(api.sent("POST /teams/invitations")[0]?.body).toMatchObject({ teamId: "two", inviteeUserId: "u9" }));
});

test("The people search asks who is free in the event of the chosen team", async () => {
  const api = openPage(<MatchmakingView />, [team("one", "Published"), team("two", "Published")], {
    "GET /matchmaking/suggestions": { body: [] },
    "GET /users/free-agents": { body: [] },
  });

  await choose("two");
  await userEvent.type(await screen.findByPlaceholderText(/Search by skill or name/), "Lan");
  const last = () => new URL(api.sent("GET /users/free-agents").at(-1)!.url, "http://x").searchParams;
  await waitFor(() => expect(api.sent("GET /users/free-agents").length).toBeGreaterThan(0));
  await waitFor(() => expect([last().get("categoryId"), last().get("search")]).toEqual(["c-two", "Lan"]));
});

const four = [member("me"), member("a"), member("b"), member("c")];
test.each([
  // status, event, user, members → can change the team, can kick, can leave
  ["Pending", "Ongoing", "me", 3, [true, true, true]],
  ["Pending", "Cancelled", "me", 3, [false, false, false]],
  ["Approved", "Published", "me", 4, [false, true, false]],
  ["Approved", "Published", "a", 4, [false, false, true]],
  ["Approved", "Ongoing", "a", 4, [false, false, false]],
  ["Approved", "Ongoing", "me", 3, [false, false, false]],
  ["Rejected", "Ongoing", "me", 3, [false, false, true]],
  ["Eliminated", "Ongoing", "me", 4, [false, false, false]],
])("A %s team in a %s event offers %s (%i members) only what the backend allows", (status, event, user, size, expected) => {
  const can = teamPermissions(team("x", event, { status, members: four.slice(0, size) }), user);
  expect([can.canModifyMembers, can.canKickMembers, can.canLeave]).toEqual(expected);
});

test("A join request is shown as one, whoever leads the team now", async () => {
  const names = { teamId: "one", teamName: "Team one", status: "Pending", createdAt: "2027-01-01T00:00:00Z" };
  const request = { ...names, id: "r", isJoinRequest: true, inviterUserId: "u1", inviterUserName: "Lan", inviteeUserId: "me", inviteeUserName: "Me" };
  const invitation = { ...names, id: "i", isJoinRequest: false, inviterUserId: "u2", inviterUserName: "Huy", inviteeUserId: "me", inviteeUserName: "Me" };
  const ownRequest = { ...request, id: "o", inviterUserId: "me", inviterUserName: "Me", inviteeUserId: "u3", inviteeUserName: "An" };
  openPage(<MatchmakingView />, [team("one", "Published")], {
    "GET /matchmaking/suggestions": { body: [] },
    "GET /teams/invitations/received": { body: [request, invitation] },
    "GET /teams/invitations/sent": { body: [ownRequest] },
  });

  await userEvent.click(await screen.findByText(/Received Invitations/));
  expect(await screen.findByText("Applicant: Lan")).toBeInTheDocument();
  expect(screen.getByText("Invited by: Huy")).toBeInTheDocument();
  await userEvent.click(screen.getByText(/Sent Invitations/));
  expect(await screen.findByText("(Leader: An)")).toBeInTheDocument(); // although the user is in that team
  expect(screen.getByRole("button", { name: "Cancel Request" })).toBeInTheDocument();
});
