import { act, renderHook, waitFor } from "@testing-library/react";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { App } from "antd";
import type { ReactNode } from "react";
import { expect, test, vi } from "vitest";
import { fakeApi } from "@/test/helpers";
import { INITIAL_ROUND } from "./adminEventsTypes";
import { useCreateEventForm } from "./useCreateEventForm";

const practice = { ...INITIAL_ROUND(), id: 1, name: "Practice", deadline: "2030-01-11T10:00", isCalibration: true };
const final = {
  ...INITIAL_ROUND(), id: 2, name: "Final", deadline: "2030-01-12T10:00",
  criteria: [{ id: 1, name: "Quality", weight: "100", maxScore: "10" }],
};

test.each([
  { name: "a practice round without criteria", rounds: [practice, final], accepted: true },
  { name: "a scored round without criteria", rounds: [practice, { ...final, criteria: [] }], accepted: false },
  { name: "practice rounds only", rounds: [practice], accepted: false },
])("Creating an event with $name", async ({ rounds, accepted }) => {
  const api = fakeApi({ "GET /tracks": { body: [] }, "POST /Events": { body: {} } });
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const wrapper = ({ children }: { children: ReactNode }) => (
    <QueryClientProvider client={client}><App>{children}</App></QueryClientProvider>
  );
  const { result } = renderHook(
    () => useCreateEventForm({ refreshEvents: async () => {}, setView: vi.fn() }), { wrapper });
  await waitFor(() => expect(api.sent("GET /tracks")).toHaveLength(1));

  act(() => {
    result.current.setEventForm((form) => ({
      ...form, eventName: "Event", registrationStartDate: "2030-01-01T10:00", registrationEndDate: "2030-01-05T10:00",
      startDate: "2030-01-10T10:00", endDate: "2030-01-20T10:00",
    }));
    result.current.setRounds(rounds);
  });
  await act(() => result.current.handleCreateEvent());

  expect(api.sent("POST /Events")).toHaveLength(accepted ? 1 : 0);
  if (accepted) {
    expect(api.sent("POST /Events")[0].body).toMatchObject({
      rounds: [{ roundName: "Practice", isCalibration: true, criteria: [] }, { roundName: "Final", isCalibration: false }],
    });
  }
});
