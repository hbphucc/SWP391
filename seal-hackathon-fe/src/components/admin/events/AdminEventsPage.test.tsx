import { screen, waitFor } from "@testing-library/react";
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
