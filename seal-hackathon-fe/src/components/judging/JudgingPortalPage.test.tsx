import { screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { expect, test, vi } from "vitest";
import { fakeApi, renderPage } from "@/test/helpers";
import JudgingPortalPage from "./JudgingPortalPage";

vi.mock("next/navigation", () => ({
  useRouter: () => ({ replace: vi.fn(), push: vi.fn() }),
  useSearchParams: () => new URLSearchParams("tab=queue"),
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
