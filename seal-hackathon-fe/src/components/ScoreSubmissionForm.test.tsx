import { fireEvent, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { expect, test, vi } from "vitest";
import { fakeApi, renderPage, type Reply } from "@/test/helpers";
import ScoreSubmissionForm from "./ScoreSubmissionForm";

vi.mock("next/dynamic", () => ({ default: () => () => null })); // the chart needs a real canvas size

const evaluation = {
  submissionId: "s1", submittedAt: "2026-01-01T00:00:00Z", isLocked: false,
  criteria: [
    { criteriaId: "idea", criteriaName: "Idea", weight: 40, maxScore: 10, scoreValue: 5 },
    { criteriaId: "code", criteriaName: "Code", weight: 60, maxScore: 20, scoreValue: null },
  ],
};

const SAVE = "POST /judge/scores/evaluation";

type Setup = { save?: Reply; isLocked?: boolean; isClosed?: boolean };

async function open({ save = { body: { message: "Saved." } }, isLocked = false, isClosed = false }: Setup = {}) {
  const api = fakeApi({
    "GET /judge/scores/evaluation/s1": { body: { ...evaluation, isLocked, round: { roundId: "r1", roundName: "Final", isClosed } } },
    [SAVE]: save,
  });
  renderPage(<ScoreSubmissionForm submissionId="s1" backHref="/dashboard/judging" />);
  await screen.findByText("Scoring Rubric");
  return api;
}

const score = (name: string, value: number) =>
  fireEvent.change(screen.getByLabelText(`Score for ${name}`), { target: { value } });

async function finalize() {
  await userEvent.click(screen.getByRole("button", { name: "Finalize" }));
  const dialog = await screen.findByRole("dialog");
  return within(dialog);
}

test("the total weighs each criterion against its own maximum", async () => {
  await open();
  expect(screen.getByText("20.0")).toBeInTheDocument(); // 5/10 of 40

  score("Code", 15); // plus 15/20 of 60
  expect(screen.getByText("65.0")).toBeInTheDocument();
});

test("a draft is saved without locking", async () => {
  const api = await open();
  score("Code", 15);
  await userEvent.click(screen.getByRole("button", { name: "Save Draft" }));

  expect(await screen.findByText("Saved.")).toBeInTheDocument();
  expect(api.sent(SAVE)[0].body).toEqual({
    submissionId: "s1", finalize: false,
    scores: [
      { criteriaId: "idea", scoreValue: 5, comment: null },
      { criteriaId: "code", scoreValue: 15, comment: null },
    ],
  });
  expect(screen.getByLabelText("Score for Code")).toBeEnabled();
});

test("finalizing asks first, then locks the scores", async () => {
  const api = await open();
  const dialog = await finalize();
  expect(api.sent(SAVE)).toHaveLength(0);

  await userEvent.click(dialog.getByRole("button", { name: "Finalize & Lock" }));

  await waitFor(() => expect(screen.getByLabelText("Score for Code")).toBeDisabled());
  expect(api.sent(SAVE)[0].body).toMatchObject({ finalize: true });
});

test("finalizing names every criterion that would be locked at zero", async () => {
  await open();
  expect((await finalize()).getByText(/score of 0: Code\./)).toBeInTheDocument();
});

test("there is no warning when nothing is at zero", async () => {
  await open();
  score("Code", 1);
  expect((await finalize()).queryByText(/score of 0/)).not.toBeInTheDocument();
});

test("a closed round says so instead of claiming the scores were finalized", async () => {
  await open({ isLocked: true, isClosed: true });
  expect(screen.getByText("This round is closed.")).toBeInTheDocument();
  expect(screen.queryByRole("button", { name: "Finalize" })).not.toBeInTheDocument();
});

test("scores stay editable when finalizing fails", async () => {
  await open({ save: { status: 409, body: { code: "Conflict", message: "Try again." } } });
  const dialog = await finalize();
  await userEvent.click(dialog.getByRole("button", { name: "Finalize & Lock" }));

  expect(await screen.findByText("Try again.")).toBeInTheDocument();
  expect(screen.getByLabelText("Score for Code")).toBeEnabled();
});

test("finalized scores open locked", async () => {
  await open({ isLocked: true });

  expect(screen.getByLabelText("Score for Idea")).toBeDisabled();
  expect(screen.queryByRole("button", { name: "Finalize" })).not.toBeInTheDocument();
});
