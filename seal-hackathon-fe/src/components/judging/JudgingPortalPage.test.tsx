import { screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { expect, test, vi } from "vitest";
import { fakeApi, renderPage } from "@/test/helpers";
import JudgingPortalPage from "./JudgingPortalPage";

const nav = vi.hoisted(() => ({ search: "" }));
vi.mock("next/navigation", () => ({
  useRouter: () => ({ replace: vi.fn(), push: vi.fn() }),
  useSearchParams: () => new URLSearchParams(nav.search),
  usePathname: () => "/dashboard/judging",
}));
vi.mock("@/components/AuthProvider", () => ({ useAuth: () => ({ user: { roles: ["Judge"] }, isLoading: false }) }));

const team = {
  category: "Web", eventId: "e1", eventName: "Event", eventStatus: "Ongoing", roundId: "r1", roundName: "Round",
  submissionStatus: "Submitted", judgingStatus: "NotJudged", scoreState: "None", isLocked: false,
  isRoundClosed: false, isCalibrationRound: false, myScore: null, lastJudgedAt: null, projectName: null,
  repositoryUrl: null, demoUrl: null, slideUrl: null,
};

test("Not Scored lists only teams that can still be scored", async () => {
  nav.search = "tab=queue";
  fakeApi({
    "GET /judge/dashboard": { body: { stats: {}, events: [] } },
    "GET /judge/kick-requests": { body: [] },
    "GET /judge/teams": { body: [
      { ...team, teamId: "t1", submissionId: "s1", teamName: "Still open" },
      { ...team, teamId: "t2", submissionId: "s2", teamName: "Missed", roundId: "r0", isRoundClosed: true },
    ] },
  });
  renderPage(<JudgingPortalPage />);

  expect(await screen.findByText("Missed")).toBeInTheDocument();
  expect(screen.getByRole("button", { name: "Round closed" })).toBeDisabled();

  await userEvent.click(screen.getByRole("button", { name: "Not Scored" }));
  expect(screen.getByText("Still open")).toBeInTheDocument();
  expect(screen.queryByText("Missed")).not.toBeInTheDocument();
});

test("An event's count and its percentage agree when a closed round was missed", async () => {
  nav.search = "tab=progress";
  fakeApi({
    "GET /judge/dashboard": { body: { stats: {}, events: [{
      eventId: "e1", eventName: "Event", eventStatus: "Ongoing", eventStartDate: null, eventEndDate: null,
      currentRoundId: "r1", currentRoundName: "Round", judgingDeadline: null,
      assignedTeams: 2, judgedTeams: 1, notJudgedTeams: 0, notSubmittedTeams: 0, progressPercentage: 100,
    }] } },
    "GET /judge/kick-requests": { body: [] },
    "GET /judge/teams": { body: [] },
  });
  renderPage(<JudgingPortalPage />);

  expect(await screen.findByText("1/1 scored")).toBeInTheDocument();
});

test("A removal request that was cancelled meanwhile disappears when the judge answers it", async () => {
  nav.search = "tab=queue";
  let open = [{ kickRequestId: "k1", teamName: "Team", userName: "Lan", userEmail: "lan@example.com", reason: "x", requestedAt: "2027-01-01T00:00:00Z" }];
  fakeApi({
    "GET /judge/dashboard": { body: { stats: {}, events: [] } },
    "GET /judge/kick-requests": () => ({ body: open }),
    "GET /judge/teams": { body: [] },
    "POST /judge/kick-requests/k1/approve": () => {
      open = [];
      return { status: 400, body: { message: "Kick request has already been resolved." } };
    },
  });
  renderPage(<JudgingPortalPage />);

  await userEvent.click(await screen.findByRole("button", { name: "Approve Kick" }));
  expect(await screen.findByText("Kick request has already been resolved.")).toBeInTheDocument();
  await waitFor(() => expect(screen.queryByText("Request to Kick: Lan")).not.toBeInTheDocument());
});
