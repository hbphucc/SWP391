import { expect, type Browser, type Page } from "@playwright/test";

const password = () => process.env.E2E_PASSWORD!;
let people = 0;

/** A browser of their own for everyone, each from another address: sign-in is limited per address. */
export async function openBrowser(browser: Browser): Promise<Page> {
  const context = await browser.newContext({
    extraHTTPHeaders: { "X-Forwarded-For": `203.0.113.${++people}` },
  });
  const page = await context.newPage();
  page.setDefaultTimeout(10_000); // the config's limits do not reach a context made here
  return page;
}

/** The input under a label. The labels of most forms are not connected to their inputs. */
export const field = (page: Page, label: string, index = 0) =>
  page.locator(".form-group")
    .filter({ has: page.locator("label", { hasText: label }) })
    .nth(index).locator("input, select, textarea").first();

export const toast = (page: Page, text: string | RegExp) => expect(page.getByText(text).first()).toBeVisible();

export async function registerStudent(page: Page, name: string, email: string) {
  await page.goto("/auth/register");
  await page.getByLabel("Full Name").fill(name);
  await page.getByLabel("Email").fill(email);
  await page.getByLabel("Password", { exact: true }).fill(password());
  await page.getByLabel("Confirm Password").fill(password());
  await page.getByLabel("Phone Number").fill("0912345678");
  await page.getByLabel("Developer Role").selectOption({ index: 1 });
  await page.locator("button[aria-pressed]").first().click();
  await page.locator('input[name="type"][value="external"]').check();
  await page.getByLabel("Student ID").fill(email.split("@")[0]);
  await page.getByLabel("University Name").fill("Example University");
  await page.locator('button[type="submit"]').click();
  await page.locator("button", { hasText: /Confirm/ }).click();
  await page.waitForURL("**/auth/login");
}

export async function signIn(page: Page, email: string, secret = password()) {
  await page.goto("/auth/login");
  await page.getByLabel("Email").fill(email);
  await page.getByLabel("Password", { exact: true }).fill(secret);
  await page.locator('button[type="submit"]').click();
  await page.waitForURL((url) => !url.pathname.startsWith("/auth"));
}

export async function signInAsAdmin(page: Page) {
  await page.goto("/admin/login");
  await page.locator('input[type="email"]').fill("admin@example.com");
  await page.locator('input[type="password"]').fill(password());
  await page.locator('button[type="submit"]').click();
  await page.waitForURL((url) => url.pathname.startsWith("/admin") && url.pathname !== "/admin/login");
}

/** Picks a day and time in the calendar under a label. Typing into it is turned off. */
export async function pickTime(page: Page, label: string, time: Date, index = 0) {
  const two = (value: number) => String(value).padStart(2, "0");
  const input = field(page, label, index);
  await input.click();
  const calendar = page.locator(".ant-picker-dropdown:not(.ant-picker-dropdown-hidden)");
  await expect(calendar).toHaveCount(1);

  const title = `${time.getFullYear()}-${two(time.getMonth() + 1)}-${two(time.getDate())}`;
  const day = calendar.locator(`td[title="${title}"]`);
  // It opens at the date it already has, which can be in the month before or after.
  while (await day.count() === 0) {
    const firstShown = (await calendar.locator("td[title]").first().getAttribute("title"))!;
    await calendar.locator(title < firstShown ? ".ant-picker-header-prev-btn" : ".ant-picker-header-next-btn").click();
  }
  await day.click();
  const columns = calendar.locator(".ant-picker-time-panel-column");
  // The half of the day first: the hours are those of the chosen half.
  await columns.nth(2).getByText(time.getHours() < 12 ? "AM" : "PM", { exact: true }).click();
  await columns.nth(0).getByText(two(time.getHours() % 12 || 12), { exact: true }).click();
  await columns.nth(1).getByText(two(time.getMinutes()), { exact: true }).click();
  await calendar.getByRole("button", { name: "OK" }).click();
  await expect(calendar).toHaveCount(0);
  const hour = `${two(time.getHours() % 12 || 12)}:${two(time.getMinutes())} ${time.getHours() < 12 ? "AM" : "PM"}`;
  await expect(input).toHaveValue(`${two(time.getDate())}/${two(time.getMonth() + 1)}/${time.getFullYear()} ${hour}`);
}
