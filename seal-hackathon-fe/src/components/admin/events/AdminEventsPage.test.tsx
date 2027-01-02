import { QueryClient } from "@tanstack/react-query";
import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { expect, test, vi } from "vitest";
import { fakeApi, renderPage } from "@/test/helpers";
import AdminEventsPage from "./AdminEventsPage";

vi.mock("next/navigation", () => {
  const router = { replace: vi.fn(), push: vi.fn() };
  const search = new URLSearchParams("event=e1");
  return { useRouter: () => router, useSearchParams: () => search, usePathname: () => "/dashboard/admin/events" };
});

test.each([
  ["Ongoing", true],
  ["Published", false],
])("The dates of a %s event that are locked go back exactly as stored", async (status, isLocked) => {
  // Seconds, which the form does not have. The start is still to come, so only the status can lock it.
  const dates = {
    registrationStartDate: "2099-01-01T10:00:30Z", registrationEndDate: "2099-01-05T10:00:30Z",
    startDate: "2099-01-10T10:00:30Z", endDate: "2099-01-20T10:00:30Z",
  };
  const texts = { description: "About", posterUrl: "poster.png", winnerImageUrl: "winner.png" };
  const api = fakeApi({
    "GET /Events": { body: [{ eventId: "e1", eventName: "Event", status, hasSubmissions: false, categories: [], rounds: [], prizes: [], ...texts, ...dates }] },
    "PUT /Events/e1": {},
  });
  renderPage(<AdminEventsPage />);

  await userEvent.click(await screen.findByRole("button", { name: /Edit Time/ }));
  expect(screen.queryAllByText("Locked: the event has already started.")).toHaveLength(isLocked ? 2 : 0);
  await userEvent.click(screen.getByRole("button", { name: "Save Event Time" }));

  await waitFor(() => expect(api.sent("PUT /Events/e1")).toHaveLength(1));
  expect(api.sent("PUT /Events/e1")[0].body).toMatchObject(texts); // nothing else is lost
  const sent = api.sent("PUT /Events/e1")[0].body as typeof dates;
  expect([sent.startDate === dates.startDate, sent.registrationEndDate === dates.registrationEndDate]).toEqual([isLocked, isLocked]);
});

/** An event with two rounds, whose team B is in the first until `action` moves it to the second. */
async function afterTeamMoves(action: string, button: RegExp, firstAnswer?: Promise<void>) {
  let moved = false;
  let asked = 0;
  const rounds = ["Qualifier", "Final"].map((roundName, index) => ({
    roundId: `r${index + 1}`, roundName, roundOrder: index + 1, submissionDeadline: "2026-01-02T10:00:00Z",
    maxTeamsAdvancing: 1, passThreshold: 50, isCompleted: false, hasSubmissions: false, criteria: [],
  }));
  const event = {
    eventId: "e1", eventName: "Event", status: "Ongoing", hasSubmissions: true, categories: [], prizes: [], rounds,
    registrationStartDate: "2026-01-01T00:00:00Z", registrationEndDate: "2026-01-01T01:00:00Z",
    startDate: "2026-01-01T02:00:00Z", endDate: "2099-01-01T00:00:00Z",
  };
  const api = fakeApi({
    "GET /Events": { body: [event] },
    "GET /events/e1/rounds": { body: rounds },
    "GET /events/e1/categories": async () => {
      const teams = [
        { teamId: "A", teamName: "Team A", currentRoundId: "r1" },
        { teamId: "B", teamName: "Team B", currentRoundId: moved ? "r2" : "r1" },
      ];
      if (asked++ === 0) await firstAnswer; // what it says was true when it was asked
      return { body: [{ categoryId: "c1", categoryName: "Web", teams }] };
    },
    "GET /admin/events/e1/registered-mentors": { body: [] },
    "GET /admin/events/e1/registered-judges": { body: [] },
    "GET /admin/round-staff": { body: [] },
    "GET /admin/mentors/assignments": { body: [] },
    [action]: () => { moved = true; return { body: { message: "Done." } }; },
  });
  // As in the app, where an answer counts as fresh for a minute.
  renderPage(<AdminEventsPage />, new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 60_000 } } }));
  const user = userEvent.setup();
  await user.click(await screen.findByRole("tab", { name: "Assignments" }));
  if (firstAnswer) await waitFor(() => expect(asked).toBe(1));
  else await screen.findByRole("option", { name: /Team B/ });

  await user.click(screen.getByRole("tab", { name: "Rounds" }));
  await user.click(screen.getAllByRole("button", { name: button })[0]);
  const dialog = await screen.findByRole("dialog");
  await user.click(within(dialog).getAllByRole("button").at(-1)!);
  await waitFor(() => expect(api.sent(action)).toHaveLength(1));
  await user.click(screen.getByRole("tab", { name: "Assignments" }));
  return api;
}

// The tabs stay mounted, so going back to one does not load it again.
test.each([
  ["closed", "POST /admin/rounds/r1/advance", /End Round/],
  ["deleted", "DELETE /events/e1/rounds/r1", /Delete Round/],
])("the assignments show where the teams are after a round was %s", async (_, action, button) => {
  await afterTeamMoves(action, button);
  await waitFor(() => expect(screen.queryByRole("option", { name: /Team B/ })).not.toBeInTheDocument());
  expect(screen.getByRole("option", { name: /Team A/ })).toBeInTheDocument();
});

test("an answer from before a round was closed does not bring the old teams back", async () => {
  let arrive = () => {};
  const late = new Promise<void>((resolve) => { arrive = resolve; });
  await afterTeamMoves("POST /admin/rounds/r1/advance", /End Round/, late);
  await new Promise((resolve) => setTimeout(resolve, 50)); // everything else has answered
  arrive();
  expect(await screen.findByRole("option", { name: /Team A/ })).toBeInTheDocument();
  await new Promise((resolve) => setTimeout(resolve, 50));
  expect(screen.queryByRole("option", { name: /Team B/ })).not.toBeInTheDocument();
});
