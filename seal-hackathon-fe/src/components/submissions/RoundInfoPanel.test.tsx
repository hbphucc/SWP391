import { render, screen } from "@testing-library/react";
import { expect, test, vi } from "vitest";
import RoundInfoPanel from "./RoundInfoPanel";

const show = (promptDocumentId: string | null, eventStatus: string) =>
  render(
    <RoundInfoPanel
      currentRound={{ roundName: "Round 1" }}
      promptDocumentId={promptDocumentId}
      promptFileName="task.pdf"
      eventStatus={eventStatus}
      isApproved
      onDownloadPrompt={vi.fn()}
    />,
  );

test("the task is named but locked until the event starts", () => {
  show(null, "Published");
  expect(screen.getByText("Available when event starts")).toBeInTheDocument();
  expect(screen.getAllByRole("button")).toHaveLength(1);
  expect(screen.getByRole("button", { name: "Locked" })).toBeDisabled();
});

test.each(["Ongoing", "Completed"])("the task can be downloaded while the event is %s", (status) => {
  show("1", status);
  expect(screen.getByRole("button", { name: "Download Prompt" })).toBeEnabled();
  expect(screen.queryByText("Available when event starts")).not.toBeInTheDocument();
});

test("a cancelled event does not promise the task", () => {
  show(null, "Cancelled");
  expect(screen.queryByText("Available when event starts")).not.toBeInTheDocument();
});
