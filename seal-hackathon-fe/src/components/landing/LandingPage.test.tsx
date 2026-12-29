import { screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, expect, test, vi } from "vitest";
import { fakeApi, renderPage } from "@/test/helpers";
import type { EventDto } from "./landingData";
import LandingPage from "./LandingPage";

// framer-motion watches when a section scrolls into view; jsdom has no layout to do so.
beforeEach(() => {
  vi.stubGlobal("IntersectionObserver", class { observe() {} unobserve() {} disconnect() {} });
});

const event = {
  eventId: "e1", eventName: "Autumn Hackathon", status: "Ongoing", categories: [], rounds: [],
  startDate: "2026-10-01T00:00:00Z", endDate: "2026-10-05T00:00:00Z",
  registrationStartDate: "2026-09-01T00:00:00Z", registrationEndDate: "2026-09-20T00:00:00Z",
} as unknown as EventDto;

test("A server that does not answer is not shown as an empty list, and Retry loads it", async () => {
  let reply: { status: number; body: unknown } = { status: 503, body: { message: "Starting" } };
  fakeApi({ "GET /Events": () => reply });
  renderPage(<LandingPage />);

  expect(await screen.findByRole("alert")).toHaveTextContent("could not load the events");
  expect(screen.queryByText(/No featured events/)).not.toBeInTheDocument();

  reply = { status: 200, body: [event] };
  await userEvent.click(screen.getByRole("button", { name: /Retry/ }));
  expect((await screen.findAllByText("Autumn Hackathon")).length).toBeGreaterThan(0);
  expect(screen.queryByRole("alert")).not.toBeInTheDocument();
});

test("An empty list is shown as empty, without an error", async () => {
  fakeApi({ "GET /Events": { body: [] } });
  renderPage(<LandingPage />);

  expect(await screen.findByText(/No featured events/)).toBeInTheDocument();
  expect(screen.queryByRole("alert")).not.toBeInTheDocument();
});
