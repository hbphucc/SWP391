import { screen, waitFor } from "@testing-library/react";
import { beforeEach, expect, test, vi } from "vitest";
import AuthProvider from "@/components/AuthProvider";
import { fakeApi, renderPage, type Reply } from "@/test/helpers";
import AccessGate from "./AccessGate";
import { type Portal, routePolicies } from "./routePolicies";

const nav = vi.hoisted(() => ({ path: "", router: { push: vi.fn() } }));
vi.mock("next/navigation", () => ({ useRouter: () => nav.router, usePathname: () => nav.path }));

beforeEach(() => nav.router.push.mockReset());

function open(path: string, portal: Portal, me: Reply) {
  nav.path = path;
  fakeApi({ "GET /Auth/me": me });
  renderPage(
    <AuthProvider>
      <AccessGate policy={routePolicies[portal]}>Private page</AccessGate>
    </AuthProvider>,
  );
}

const as = (...roles: string[]): Reply => ({ body: { id: "1", fullName: "An", email: "an@example.com", roles } });

test("shows the page to someone allowed in", async () => {
  open("/admin/users", "admin", as("Admin"));

  expect(await screen.findByText("Private page")).toBeVisible();
  expect(nav.router.push).not.toHaveBeenCalled();
});

test.each<[string, string, Portal, Reply, string]>([
  ["a visitor", "/dashboard/teams", "dashboard", { status: 401 }, "/auth/login?redirect=%2Fdashboard%2Fteams"],
  ["a member on an admin page", "/admin/users", "admin", as("Member"), "/dashboard"],
  ["a mentor on a competition page", "/dashboard/teams", "dashboard", as("Mentor"), "/dashboard/mentor"],
])("sends %s away without showing the page", async (_who, path, portal, me, destination) => {
  open(path, portal, me);

  await waitFor(() => expect(nav.router.push).toHaveBeenCalledWith(destination));
  expect(screen.queryByText("Private page")).not.toBeInTheDocument();
});
