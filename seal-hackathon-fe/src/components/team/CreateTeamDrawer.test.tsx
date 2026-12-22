import { screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { expect, test, vi } from "vitest";
import { fakeApi, renderPage, type Reply } from "@/test/helpers";
import CreateTeamDrawer from "./CreateTeamDrawer";

const day = 24 * 60 * 60 * 1000;
const category = (categoryId: string, daysLeft: number) => ({
  categoryId, categoryName: categoryId, eventId: "e", eventName: "Hackathon",
  registrationEndDate: new Date(Date.now() + daysLeft * day).toISOString(),
});

async function submit(members: string[], reply: Reply = { body: {} }) {
  const api = fakeApi({ "POST /teams": reply, "GET /teams/members/search": { body: [] } });
  const onClose = vi.fn();
  const onSuccess = vi.fn();
  renderPage(
    <CreateTeamDrawer open onClose={onClose} onSuccess={onSuccess} categories={[category("closed", -1), category("web", 5)]} />,
  );

  await userEvent.type(screen.getByLabelText("Team Name *"), "  Byte Builders ");
  for (const [index, member] of members.entries()) {
    if (member) await userEvent.type(screen.getByPlaceholderText(`Member ${index + 1} student code or email`), member);
  }
  await userEvent.click(screen.getByRole("button", { name: "Create Team" }));
  return { api, onClose, onSuccess };
}

test("registers the team in the event that is still open", async () => {
  const { api, onClose, onSuccess } = await submit(["SE1", " SE2 "]);

  await waitFor(() => expect(onSuccess).toHaveBeenCalled());
  expect(onClose).toHaveBeenCalled();
  expect(api.sent("POST /teams")[0].body).toEqual({
    teamName: "Byte Builders", categoryId: "web", memberStudentCodesOrEmails: ["SE1", "SE2"], mentorId: null,
  });
});

test.each([
  ["one other member", ["SE1", ""], /needs 3 to 5 members/],
  ["the same member twice", ["SE1", "se1"], /contains duplicates/],
])("does not send a team with %s", async (_case, members, problem) => {
  const { api } = await submit(members);

  expect(await screen.findByText(problem)).toBeInTheDocument();
  expect(api.sent("POST /teams")).toHaveLength(0);
});

test("a refused team keeps the form open with what was typed", async () => {
  const { onClose, onSuccess } = await submit(["SE1", "SE2"], {
    status: 409, body: { code: "Conflict", message: "SE2 is already in another team." },
  });

  expect(await screen.findByText("SE2 is already in another team.")).toBeInTheDocument();
  expect(screen.getByDisplayValue("SE2")).toBeEnabled();
  expect(onClose).not.toHaveBeenCalled();
  expect(onSuccess).not.toHaveBeenCalled();
});
