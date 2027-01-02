import type { ReactNode } from "react";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { renderHook } from "@testing-library/react";
import { App } from "antd";
import { afterEach, beforeEach, expect, test, vi } from "vitest";
import { fakeApi } from "@/test/helpers";
import { useDashboardData } from "./useDashboardData";

vi.mock("@/components/AuthProvider", () => ({ useAuth: () => ({ user: { roles: ["Member"] } }) }));

const at = (time: string) => new Date(`2030-01-01T${time}Z`);

beforeEach(() => vi.useFakeTimers({ toFake: ["Date"] }));
afterEach(() => vi.useRealTimers());

test("a deadline that passed since the events were loaded is not upcoming", () => {
  fakeApi({});
  const round = (roundName: string, deadline: Date) => ({ roundName, submissionDeadline: deadline.toISOString() });
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 60_000 } } });
  client.setQueryData(["events"], [
    { eventId: "e1", eventName: "Event", status: "Ongoing", rounds: [round("First", at("10:00:20")), round("Second", at("11:00:00"))] },
  ], { updatedAt: at("10:00:00").getTime() });

  // Back on the dashboard while the events still count as fresh, so they are not loaded again.
  vi.setSystemTime(at("10:00:30"));
  const { result } = renderHook(() => useDashboardData(), {
    wrapper: ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={client}><App>{children}</App></QueryClientProvider>
    ),
  });

  expect(result.current.deadlines.map((deadline) => deadline.task)).toEqual(["Second – Submission Deadline"]);
});
