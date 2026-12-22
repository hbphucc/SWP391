import { afterEach, expect, test, vi } from "vitest";
import { apiDownload, ApiError, apiRequest } from "./api";

const reply = (body: string | null, status: number) =>
  vi.stubGlobal("fetch", async () => new Response(body, { status }));

/** A server that never answers, but notices when the request is cancelled. */
const neverReplies = () =>
  vi.stubGlobal("fetch", (_url: string, { signal }: RequestInit) =>
    new Promise((_resolve, reject) => {
      signal!.addEventListener("abort", () => reject(new DOMException("Aborted", "AbortError")));
    }));

afterEach(() => vi.useRealTimers());

test("a refused request carries the server's status, code and message", async () => {
  reply(JSON.stringify({ code: "RegistrationClosed", message: "Registration has closed." }), 409);

  await expect(apiRequest("/teams")).rejects.toMatchObject({
    name: "ApiError", status: 409, code: "RegistrationClosed", message: "Registration has closed.",
  });
});

test("an unexpected failure shows the reference that finds it in the logs", async () => {
  reply(JSON.stringify({ code: "InternalError", message: "Something went wrong.", traceId: "abc123" }), 500);

  await expect(apiRequest("/teams")).rejects.toThrow("Something went wrong. (reference: abc123)");
});

test("an error page from a proxy does not break parsing", async () => {
  reply("Bad gateway", 502);

  await expect(apiRequest("/teams")).rejects.toMatchObject({ status: 502, code: undefined, message: "Bad gateway" });
});

test("a failed download reports the reason instead of saving the error as a file", async () => {
  reply(JSON.stringify({ code: "NotFound", message: "Document not found." }), 404);

  await expect(apiDownload("/documents/1/download")).rejects.toThrow("Document not found.");
});

test("a server that never answers times out", async () => {
  vi.useFakeTimers();
  neverReplies();

  const result = apiRequest("/teams").catch((error: unknown) => error);
  await vi.advanceTimersByTimeAsync(20_000);

  const error = await result;
  expect(error).toBeInstanceOf(ApiError);
  expect(error).toMatchObject({ status: 0, message: expect.stringContaining("timed out") });
});

test("a request the page cancels is not reported as a timeout", async () => {
  neverReplies();
  const controller = new AbortController();

  const result = apiRequest("/teams", { signal: controller.signal }).catch((error: unknown) => error);
  controller.abort();

  expect(await result).toMatchObject({ name: "AbortError" });
});
