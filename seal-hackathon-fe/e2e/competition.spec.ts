import { expect, test, type Page } from "@playwright/test";
import { field, openBrowser, pickTime, registerStudent, signIn, signInAsAdmin, toast } from "./people";

const EVENT = "Spring Hackathon";
const TRACK = "Web Development";
const minutesFromNow = (minutes: number) => new Date(Date.now() + minutes * 60_000);

// The qualifier and the final are won by different teams, and only the average of both
// makes Bright Minds the champion.
const TEAMS = [
  { name: "Quick Starters", people: ["An", "Anh", "Bao"], qualifier: [100, 75], final: [60, 60] }, // 90, 60 → 75
  { name: "Bright Minds", people: ["Binh", "Chi", "Dung"], qualifier: [70, 70], final: [95, 95] }, // 70, 95 → 82.5
  { name: "Third Wheel", people: ["Giang", "Hoa", "Khanh"], qualifier: [50, 50], final: null }, // 50, only two advance
];
const emailOf = (person: string) => `${person.toLowerCase()}@example.com`;

test("a competition from its creation to the champion", async ({ browser }) => {
  const admin = await openBrowser(browser);
  const judge = await openBrowser(browser);
  const teams = await Promise.all(TEAMS.map(async (team) => ({
    ...team,
    leader: await openBrowser(browser),
    members: [await openBrowser(browser), await openBrowser(browser)],
  })));

  await test.step("the admin creates and publishes an event", async () => {
    await signInAsAdmin(admin);
    await createEvent(admin);
    await admin.getByRole("button", { name: "Publish", exact: true }).click();
    await confirm(admin);
    await toast(admin, "Event published successfully.");
  });

  await test.step("students sign up, form teams and accept their invitations", async () => {
    await Promise.all(teams.flatMap(({ people, leader, members }) =>
      [leader, ...members].map(async (page, index) => {
        await registerStudent(page, people[index], emailOf(people[index]));
        await signIn(page, emailOf(people[index]));
      })));
    await Promise.all(teams.map(async (team) => {
      await createTeam(team.leader, team.name, team.people.slice(1).map(emailOf));
      await Promise.all(team.members.map((page) => acceptInvitation(page, team.name)));
    }));
  });

  await test.step("the admin approves the teams and appoints a judge", async () => {
    await admin.goto("/admin/teams");
    await admin.getByLabel("Select event").selectOption(`${EVENT} (Published)`);
    for (const { name } of teams) {
      const row = admin.getByRole("row", { name });
      await row.getByRole("button", { name: "Approve" }).click();
      await expect(row.getByText("Approved")).toBeVisible();
    }

    await signIn(judge, "judge@example.com", await createJudge(admin));
    await judge.goto("/dashboard/events");
    await judge.getByRole("article").filter({ hasText: EVENT }).getByRole("button", { name: "Judge" }).click();
    await toast(judge, "Successfully registered as Judge!");
    await appointJudge(admin, "Qualifier");
    await appointJudge(admin, "Final");
  });

  // The earliest time that is still to come. Everything after the start is moved here,
  // so this is the only wait.
  const start = new Date(Math.ceil((Date.now() + 20_000) / 60_000) * 60_000);

  await test.step("the admin closes registration early and starts the event", async () => {
    await openEvent(admin);
    await admin.getByRole("button", { name: "Edit Time" }).click();
    await pickTime(admin, "Registration Closes", start);
    await pickTime(admin, "Event Starts", start);
    await admin.getByRole("button", { name: "Save Event Time" }).click();
    await toast(admin, "Event time updated successfully.");

    await admin.waitForTimeout(start.getTime() - Date.now() + 2000);
    await admin.getByRole("button", { name: "Start", exact: true }).click();
    await confirm(admin);
    await toast(admin, "Event started successfully.");
  });

  await test.step("the teams submit, and the judge scores the qualifier", async () => {
    await Promise.all(teams.map(({ leader, name }) => submitProject(leader, name)));
    await score(judge, teams[0].name, teams[0].qualifier, "draft");
    await closeSubmissions(admin, "Qualifier", start);
    for (const team of teams) await score(judge, team.name, team.qualifier, "final");
  });

  await test.step("closing the qualifier sends the best two on", async () => {
    await closeRound(admin, "Qualifier", "End Round & Reveal Scores");
    await expectRanking(teams[2].leader, "Qualifier", [
      ["#1", "Quick Starters", "Approved", "90.00"],
      ["#2", "Bright Minds", "Approved", "70.00"],
      ["#3", "Third Wheel", "Eliminated", "50.00", "did not place in the top 2"],
    ]);
  });

  await test.step("the final decides, on the average of both rounds", async () => {
    const finalists = teams.slice(0, 2);
    await Promise.all(finalists.map(({ leader, name }) => submitProject(leader, name)));
    await closeSubmissions(admin, "Final", start);
    for (const team of finalists) await score(judge, team.name, team.final!, "final");
    await closeRound(admin, "Final", "End Competition & Reveal Scores");
  });

  await test.step("everyone sees the champion", async () => {
    await admin.goto("/admin/teams");
    await admin.getByLabel("Select event").selectOption(`${EVENT} (Completed)`);
    await expect(admin.getByRole("row", { name: "Bright Minds" })).toContainText("Champion");
    const [runnersUp, champions] = teams;
    // The last round shows the final scores.
    await expectRanking(champions.members[0], "Final", [
      ["#1", "Bright Minds", "Champion", "82.50"],
      ["#2", "Quick Starters", "Approved", "75.00", "Final rank #2"],
    ]);
    await expect(champions.members[0].getByText("Grand Prize", { exact: true })).toBeVisible();
    await champions.leader.goto("/dashboard/teams");
    await expect(champions.leader.getByText("Your prize: Grand Prize", { exact: true })).toBeVisible();
    await champions.members[1].goto("/dashboard/notifications");
    await expect(champions.members[1].getByText("You have won the prize: Grand Prize.")).toBeVisible();
    await runnersUp.leader.goto("/dashboard/teams");
    await expect(runnersUp.leader.getByText("your team finished #2")).toBeVisible();
  });
});

const confirm = (page: Page) => page.getByRole("dialog").getByRole("button", { name: "Confirm" }).click();

async function createEvent(page: Page) {
  await page.goto("/admin/events");
  await page.getByRole("button", { name: "New Event" }).click();
  await field(page, "Event Name").fill(EVENT);
  await pickTime(page, "Registration Opens", minutesFromNow(-60));
  await pickTime(page, "Registration Closes", minutesFromNow(24 * 60));
  await pickTime(page, "Event Starts", minutesFromNow(24 * 60));
  await pickTime(page, "Event Ends", minutesFromNow(72 * 60));

  await page.getByRole("button", { name: "Add Round" }).click();
  for (const [index, name] of ["Qualifier", "Final"].entries()) {
    const round = page.locator("#ec-rounds").getByPlaceholder("Round name").nth(index);
    await round.fill(name);
    await page.locator("#ec-rounds").getByPlaceholder("10", { exact: true }).nth(index).fill("2");
    await pickTime(page, "Submission Deadline", minutesFromNow(48 * 60), index);
    for (const [row, [criterion, weight]] of [["Idea", "60"], ["Demo", "40"]].entries()) {
      await page.getByRole("button", { name: "Add Criteria" }).nth(index).click();
      await page.getByPlaceholder("Criteria Name").nth(index * 2 + row).fill(criterion);
      await page.getByPlaceholder("Weight (%)").nth(index * 2 + row).fill(weight);
    }
  }
  await page.getByRole("button", { name: "Add Prize" }).click();
  await page.getByPlaceholder("Prize title (e.g. Grand Prize)").fill("Grand Prize");
  await page.locator("#ec-tracks label").filter({ hasText: TRACK }).click();
  await page.getByRole("button", { name: "Create Event" }).click();
  await toast(page, "Event created successfully.");
}

async function openEvent(page: Page, tab = "Rounds") {
  await page.goto("/admin/events");
  await expect(page.locator("h4", { hasText: EVENT })).toBeVisible();
  await page.getByRole("tab", { name: tab }).or(page.getByRole("button", { name: tab, exact: true })).first().click();
}

async function createTeam(page: Page, name: string, members: string[]) {
  await page.goto("/dashboard/teams");
  await page.getByRole("button", { name: /Create/ }).click();
  await page.getByLabel("Team Name *").fill(name);
  for (const [index, email] of members.entries())
    await page.getByPlaceholder(`Member ${index + 1} student code or email`).fill(email);
  await page.locator(".ant-drawer").getByRole("button", { name: /Create|Register/ }).click();
  await toast(page, "Team registered and invitations sent to members.");
}

async function acceptInvitation(page: Page, team: string) {
  await page.goto("/dashboard");
  await expect(page.getByText(team).first()).toBeVisible();
  await page.getByRole("button", { name: "Accept", exact: true }).click();
  await expect(page.getByRole("button", { name: "Accept", exact: true })).toHaveCount(0);
}

async function createJudge(page: Page): Promise<string> {
  await page.goto("/admin/users");
  await page.getByRole("button", { name: /Judge/ }).first().click();
  const dialog = page.getByRole("dialog");
  await dialog.getByLabel("Judge Name").fill("Dr. Judge");
  await dialog.getByLabel("Email Address").fill("judge@example.com");
  await dialog.getByLabel("Company / University").fill("Example Corp");
  await dialog.getByRole("button", { name: "Generate Account" }).click();
  await expect(dialog.getByText("Account Generated Successfully!")).toBeVisible();
  return field(page, "Temporary Password").inputValue();
}

/** A judge joins the staff of a round first, and is then given the teams of a track. */
async function appointJudge(page: Page, round: string) {
  await openEvent(page, "Assignments");
  await page.getByRole("button", { name: "Judge Assignments" }).click();
  const roster = page.locator("section").filter({ hasText: "Round Staff Roster" });
  await roster.locator("select").nth(0).selectOption(round);
  await roster.locator("select").nth(2).selectOption("Judge");
  await roster.locator("select").nth(1).selectOption("Dr. Judge (judge@example.com)");
  await roster.getByRole("button", { name: "Add to round" }).click();
  await expect(roster.getByText("Dr. Judge", { exact: true }).last()).toBeVisible();

  const form = page.locator(".glass-card").filter({ has: page.getByRole("button", { name: "Assign Judge" }) }).last();
  await form.locator("select").nth(0).selectOption(round);
  await form.locator("select").nth(1).selectOption(TRACK);
  await form.locator("select").nth(2).selectOption("Dr. Judge (judge@example.com)");
  await form.getByRole("radio", { name: "Entire category" }).check();
  await form.getByRole("button", { name: "Assign Judge" }).click();
  await expect(page.getByText(`${TRACK} · ${round}`)).toBeVisible();
}

async function submitProject(page: Page, team: string) {
  await page.goto("/dashboard/submissions");
  const repository = `https://github.com/example/${team.toLowerCase().replace(" ", "-")}`;
  await field(page, "GitHub Repository URL").fill(repository);
  await field(page, "Presentation / Report URL").fill("https://example.com/slides.pdf");
  await page.locator("#consent").check();
  await page.getByRole("button", { name: "Submit Project" }).click();
  await toast(page, "Project submitted successfully.");
}

async function closeSubmissions(page: Page, round: string, deadline: Date) {
  await openEvent(page);
  await roundCard(page, round).getByRole("button", { name: "Edit Round" }).click();
  await pickTime(page, "Submission Deadline", deadline);
  await page.getByRole("button", { name: /Save/ }).click();
  await toast(page, "Round updated successfully.");
}

const roundCard = (page: Page, round: string) =>
  page.locator("div").filter({ hasText: new RegExp(`^Round \\d: ${round}`) })
    .filter({ has: page.getByRole("button", { name: "Edit Round" }) }).last();

async function closeRound(page: Page, round: string, button: string) {
  await openEvent(page);
  await roundCard(page, round).getByRole("button", { name: button }).click();
  await confirm(page);
  await expect(roundCard(page, round).getByRole("button", { name: "Completed" })).toBeVisible();
}

async function score(page: Page, team: string, [idea, demo]: number[], kind: "draft" | "final") {
  await page.goto("/dashboard/judging?status=submitted");
  const row = page.locator(".glass-card").filter({ has: page.getByText(team, { exact: true }) })
    .filter({ has: page.getByRole("button", { name: /^(Score|Edit Score)/ }) }).last();
  await row.getByRole("button", { name: /^(Score|Edit Score)/ }).click();
  await page.getByLabel("Score for Idea").fill(String(idea));
  await page.getByLabel("Score for Demo").fill(String(demo));
  if (kind === "draft") {
    await page.getByRole("button", { name: "Save Draft" }).click();
    await toast(page, "Draft scores saved successfully.");
    return;
  }
  await page.getByRole("button", { name: "Finalize" }).click();
  await page.getByRole("dialog").getByRole("button", { name: "Finalize & Lock" }).click();
  await toast(page, "Scores locked");
}

/** Every row of the ranking, in order, each with the given texts. */
async function expectRanking(page: Page, round: string, rows: string[][]) {
  await page.goto("/dashboard/rankings");
  await page.locator("select").nth(1).selectOption(round);
  const ranking = page.locator("tbody tr");
  await expect(ranking).toHaveCount(rows.length);
  for (const [index, texts] of rows.entries())
    for (const text of texts) await expect(ranking.nth(index)).toContainText(text);
}
