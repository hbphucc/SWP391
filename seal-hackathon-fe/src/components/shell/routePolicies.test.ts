import { expect, test } from "vitest";
import { getRoleLandingPath, isRouteDeniedForRoles } from "./routePolicies";

test.each([
  // Competing is for participants. Holding a second staff role is not a way in.
  ["/dashboard/teams", ["Member"], false],
  ["/dashboard/teams", ["Mentor"], true],
  ["/dashboard/teams/some-id", ["Judge"], true],
  ["/dashboard/teams", ["Judge", "Mentor"], true],
  ["/dashboard/teams", ["Admin", "Mentor"], false],
  // Staff pages turn away everyone without the role.
  ["/dashboard/judging", ["Member"], true],
  ["/dashboard/judging/some-id", ["Mentor"], true],
  ["/dashboard/judging", ["Judge"], false],
  ["/dashboard/mentor", ["Judge", "Mentor"], false],
  // A path that only starts with the same letters is a different page.
  ["/dashboard/teams-guide", ["Mentor"], false],
  ["/dashboard/profile", ["Mentor"], false],
])("%s for %j is denied: %s", (path, roles, denied) => {
  expect(isRouteDeniedForRoles(path, roles)).toBe(denied);
});

test.each([
  [["Member"], "/dashboard"],
  [["Judge", "Mentor"], "/dashboard/mentor"],
  [["Mentor", "Admin"], "/admin"],
])("%j lands on %s", (roles, path) => {
  expect(getRoleLandingPath(roles)).toBe(path);
});
