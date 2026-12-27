import { screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { expect, test } from "vitest";
import { fakeApi, renderPage } from "@/test/helpers";
import AdminCriteriaView from "./AdminCriteriaView";

const criterion = { criteriaId: "c1", criteriaName: "Quality", weight: 100, maxScore: 10, criterionType: "Unspecified" };

test.each([
  ["can be filled from the templates when it has none", [], true],
  ["stay locked when it has some", [criterion], false],
])("In a running event a round's criteria %s", async (_, criteria, offered) => {
  fakeApi({ "GET /rounds/r1/criteria": { body: criteria } });
  renderPage(
    <AdminCriteriaView rounds={[{ roundId: "r1", roundName: "Final" }]} eventName="Event" eventStatus="Ongoing" />,
  );
  if (criteria.length > 0) await screen.findByText("Quality (100%)");

  await userEvent.click(await screen.findByRole("button", { name: /View Criteria/ }));

  expect(await screen.findByText(/Total Weight/)).toBeInTheDocument();
  expect(screen.queryByRole("button", { name: /From template/ }) !== null).toBe(offered);
  expect(screen.queryByRole("button", { name: /Add Criterion/ })).not.toBeInTheDocument();
});
