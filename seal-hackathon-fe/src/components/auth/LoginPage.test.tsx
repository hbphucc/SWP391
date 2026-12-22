import { screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, expect, test, vi } from "vitest";
import AuthProvider from "@/components/AuthProvider";
import { fakeApi, renderPage, type Reply } from "@/test/helpers";
import LoginPage from "./LoginPage";

const nav = vi.hoisted(() => ({ query: "", router: { push: vi.fn() } }));
vi.mock("next/navigation", () => ({
  useRouter: () => nav.router,
  usePathname: () => "/auth/login",
  useSearchParams: () => new URLSearchParams(nav.query),
}));

beforeEach(() => {
  nav.query = "";
  nav.router.push.mockReset();
});

const refused: Reply = { status: 401, body: { code: "Unauthorized", message: "Invalid email or password." } };

/** Opens the page signed out, then signs in as someone with these roles. */
async function signIn({ roles = ["Member"], login = {} }: { roles?: string[]; login?: Reply } = {}) {
  let signedIn = false;
  const api = fakeApi({
    "GET /Auth/me": () => signedIn
      ? { body: { id: "1", fullName: "An", email: "an@example.com", roles } }
      : { status: 401, body: { code: "Unauthorized", message: "Sign in first." } },
    "POST /Auth/login": () => {
      signedIn = (login.status ?? 200) < 400;
      return { body: { message: "ok" }, ...login };
    },
  });
  renderPage(<AuthProvider><LoginPage /></AuthProvider>);

  await userEvent.type(screen.getByLabelText("Email"), "an@example.com");
  await userEvent.type(screen.getByLabelText("Password"), "a password");
  await userEvent.click(screen.getByRole("button", { name: "Sign In" }));
  return api;
}

const landsOn = (path: string) => waitFor(() => expect(nav.router.push).toHaveBeenLastCalledWith(path));

test("sends what was typed and opens the page for the person's role", async () => {
  const api = await signIn({ roles: ["Admin"] });

  await landsOn("/admin");
  expect(api.sent("POST /Auth/login")[0].body).toEqual({
    email: "an@example.com", password: "a password", remember: false,
  });
});

test("returns to the page that asked for a sign-in", async () => {
  nav.query = "redirect=%2Fdashboard%2Fjudging%3Fstatus%3Dnotjudged";
  await signIn({ roles: ["Judge"] });

  await landsOn("/dashboard/judging?status=notjudged");
});

test.each([
  "https://evil.example",
  "//evil.example",
  "/\\evil.example",
  "javascript:alert(1)",
  "evil.example",
  "/dashboard/judging", // not open to a Member
])("does not follow a redirect to %s", async (target) => {
  nav.query = `redirect=${encodeURIComponent(target)}`;
  await signIn();

  await landsOn("/dashboard");
  expect(nav.router.push).not.toHaveBeenCalledWith(target);
});

test("a wrong password shows the reason and stays on the page", async () => {
  await signIn({ login: refused });

  expect(await screen.findByText("Invalid email or password.")).toBeVisible();
  expect(nav.router.push).not.toHaveBeenCalled();
  expect(screen.getByRole("button", { name: "Sign In" })).toBeEnabled();
});
