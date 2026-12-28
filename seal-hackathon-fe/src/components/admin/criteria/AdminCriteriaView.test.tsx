import { screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { expect, test } from "vitest";
import { fakeApi, renderPage } from "@/test/helpers";
import AdminCriteriaView from "./AdminCriteriaView";

const criterion = (weight: number) => ({
  criteriaId: "c1", criteriaName: "Quality", weight, maxScore: 10, criterionType: "Unspecified",
});

test.each([
  { status: "Ongoing", criteria: [], offered: true },
  { status: "Ongoing", criteria: [criterion(0)], offered: true },
  { status: "Ongoing", criteria: [criterion(100)], offered: false },
  { status: "Completed", criteria: [], offered: false },
  { status: "Cancelled", criteria: [], offered: false },
])("Templates for a started event: $status, $criteria.length criteria → $offered", async ({ status, criteria, offered }) => {
  fakeApi({ "GET /rounds/r1/criteria": { body: criteria } });
  renderPage(
    <AdminCriteriaView rounds={[{ roundId: "r1", roundName: "Final" }]} eventName="Event" eventStatus={status} />,
  );
  if (criteria.length > 0) await screen.findByText(`Quality (${criteria[0].weight}%)`);

  await userEvent.click(await screen.findByRole("button", { name: /View Criteria/ }));

  expect(await screen.findByText(/Total Weight/)).toBeInTheDocument();
  expect(screen.queryByRole("button", { name: /From template/ }) !== null).toBe(offered);
  expect(screen.queryByRole("button", { name: /Add Criterion/ })).not.toBeInTheDocument();
});
