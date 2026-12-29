import { screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { expect, test, vi } from "vitest";
import { renderPage } from "@/test/helpers";
import { INITIAL_ROUND_EDIT_FORM, type EventDto } from "./adminEventsTypes";
import EventRoundsTab from "./EventRoundsTab";

const round = (name: string, isCalibration = false, isCompleted = false) => ({
  roundId: name, roundName: name, roundOrder: 1, maxTeamsAdvancing: 0, submissionDeadline: null,
  hasSubmissions: false, isCalibration, isCompleted,
});

test("Only the last scored round ends the competition, and a closed round cannot be closed again", async () => {
  const onAdvanceRound = vi.fn();
  const rounds = [round("Warm-up", true), round("Qualifier", false, true), round("Final"), round("Extra", true)];
  renderPage(
    <EventRoundsTab
      selectedEvent={{ eventId: "e1", status: "Ongoing", rounds } as unknown as EventDto}
      editingRoundId="" roundEditForm={INITIAL_ROUND_EDIT_FORM} setRoundEditForm={vi.fn()}
      saving={false} deletingRoundId="" advancingId="" loading={false}
      onBeginEditRound={vi.fn()} onUpdateRound={vi.fn()} onDeleteRound={vi.fn()} onAdvanceRound={onAdvanceRound}
      onCancelEditRound={vi.fn()} onUploadError={vi.fn()} onUploadSuccess={vi.fn()}
    />,
  );

  expect(screen.getAllByRole("button", { name: "End Practice Round" })).toHaveLength(2);
  expect(screen.getByRole("button", { name: "Completed" })).toBeDisabled();
  await userEvent.click(screen.getByRole("button", { name: "End Competition & Reveal Scores" }));
  expect(onAdvanceRound).toHaveBeenCalledWith(rounds[2], true);
});

test.each([
  // event status, round state → can edit, can delete, can close
  ["Published", {}, [true, true, false]],
  ["Ongoing", {}, [true, true, true]],
  ["Ongoing", { hasSubmissions: true }, [true, false, true]],
  ["Ongoing", { isCompleted: true }, [false, false, false]],
  ["Cancelled", {}, [false, false, false]],
])("In a %s event, a round with %o offers only what the backend allows", (status, state, expected) => {
  const target = { ...round("Final"), ...state };
  renderPage(
    <EventRoundsTab
      selectedEvent={{ eventId: "e1", status, rounds: [target] } as unknown as EventDto}
      editingRoundId="" roundEditForm={INITIAL_ROUND_EDIT_FORM} setRoundEditForm={vi.fn()}
      saving={false} deletingRoundId="" advancingId="" loading={false}
      onBeginEditRound={vi.fn()} onUpdateRound={vi.fn()} onDeleteRound={vi.fn()} onAdvanceRound={vi.fn()}
      onCancelEditRound={vi.fn()} onUploadError={vi.fn()} onUploadSuccess={vi.fn()}
    />,
  );

  const enabled = [/Edit Round/, /Delete Round/, /End Competition|Completed/].map(
    (name) => !(screen.getByRole("button", { name }) as HTMLButtonElement).disabled);
  expect(enabled).toEqual(expected);
});
