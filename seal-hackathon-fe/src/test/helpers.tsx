import type { ReactNode } from "react";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { render } from "@testing-library/react";
import { App } from "antd";
import { vi } from "vitest";

const API = "http://api.test/api";

export type Reply = { status?: number; body?: unknown };
type Route = Reply | (() => Reply | Promise<Reply>);

/**
 * Stands in for the backend. Keys look like "POST /teams". A request with no
 * matching route fails the way an unknown address would, so typos show up.
 */
export function fakeApi(routes: Record<string, Route>) {
  const calls: { route: string; url: string; body: unknown }[] = [];

  vi.stubGlobal("fetch", async (input: string, init: RequestInit = {}) => {
    const url = input.replace(API, "");
    const route = `${init.method ?? "GET"} ${url.split("?")[0]}`;
    calls.push({ route, url, body: init.body ? JSON.parse(String(init.body)) : undefined });

    const match = routes[route];
    const { status = 200, body } = match === undefined
      ? { status: 404, body: { code: "NotFound", message: `No fake reply for ${route}` } }
      : typeof match === "function" ? await match() : match;
    return new Response(body === undefined ? null : JSON.stringify(body), { status });
  });

  return { calls, sent: (route: string) => calls.filter((call) => call.route === route) };
}

export function renderPage(
  page: ReactNode, client = new QueryClient({ defaultOptions: { queries: { retry: false } } }),
) {
  return render(
    <QueryClientProvider client={client}>
      <App>{page}</App>
    </QueryClientProvider>,
  );
}
