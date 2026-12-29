import { screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { expect, test } from "vitest";
import { fakeApi, renderPage } from "@/test/helpers";
import AdminTeamsPage from "./AdminTeamsPage";

test("Only the teams of the chosen event are loaded, again after one is approved", async () => {
  const event = (n: number) => ({
    eventId: `e${n}`, eventName: `Event ${n}`, status: "Published", rounds: [],
    categories: [{ categoryId: `c${n}`, categoryName: "Web" }],
  });
  let status = "Pending";
  const api = fakeApi({
    "GET /Events": { body: [event(1), event(2)] },
    "GET /admin/judge-assignments": { body: [] },
    "GET /admin/mentors/assignments": { body: [] },
    "GET /admin/teams": () => ({
      body: [{ teamId: "t2", teamName: "Team two", status, category: { categoryId: "c2", categoryName: "Web" }, members: [] }],
    }),
    "PUT /admin/teams/t2/approve": () => {
      status = "Approved";
      return {};
    },
  });
  renderPage(<AdminTeamsPage />);

  await screen.findByRole("option", { name: "Event 2 (Published)" });
  await waitFor(() => expect(screen.getByLabelText("Select event")).toBeEnabled());
  await userEvent.click(screen.getByRole("button", { name: "Refresh" }));
  await waitFor(() => expect(api.sent("GET /Events")).toHaveLength(2));
  expect(api.sent("GET /admin/teams")).toHaveLength(0); // no event chosen yet

  await waitFor(() => expect(screen.getByLabelText("Select event")).toBeEnabled());
  await userEvent.selectOptions(screen.getByLabelText("Select event"), "e2");
  await userEvent.click(await screen.findByRole("button", { name: "Approve" }));

  await waitFor(() => expect(screen.queryByRole("button", { name: "Approve" })).not.toBeInTheDocument());
  expect(await screen.findByText("Team two")).toBeInTheDocument();
  expect(api.sent("GET /admin/teams").map((call) => call.url)).toEqual(Array(2).fill("/admin/teams?eventId=e2"));
});
