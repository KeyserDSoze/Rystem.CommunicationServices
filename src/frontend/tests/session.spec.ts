import { test, expect } from "@playwright/test";
const identity = { id: "11111111-1111-4111-8111-111111111111",
  tenantId: "22222222-2222-4222-8222-222222222222", username: "synthetic",
  mustChangePassword: true, isPlatformAdministrator: true };

test("first access changes password and returns to login, without token storage", async ({ page }) => {
  let loggedIn = false;
  let changed = false;
  await page.route("**/api/admin/auth/**", async route => {
    const request = route.request();
    const path = new URL(request.url()).pathname;
    if (path.endsWith("/csrf")) return route.fulfill({ json: { token: "synthetic-csrf" } });
    if (path.endsWith("/me")) return loggedIn
      ? route.fulfill({ json: { ...identity, mustChangePassword: !changed } })
      : route.fulfill({ status: 401 });
    if (path.endsWith("/auth/entra")) return route.fulfill({ json: { enabled: false } });
    expect(request.headers()["x-csrf-token"]).toBe("synthetic-csrf");
    if (path.endsWith("/login")) {
      expect(request.postDataJSON().username).toBe("synthetic");
      loggedIn = true;
      return route.fulfill({ json: { ...identity, mustChangePassword: !changed } });
    }
    if (path.endsWith("/password")) {
      expect(request.postDataJSON()).toEqual({ oldPassword: "synthetic-old", newPassword: "synthetic-replacement" });
      changed = true; loggedIn = false;
      return route.fulfill({ status: 204 });
    }
    if (path.endsWith("/logout")) { loggedIn = false; return route.fulfill({ status: 204 }); }
    return route.fulfill({ status: 404 });
  });
  await page.goto("/");
  await page.getByLabel("Username", { exact: true }).fill("synthetic");
  await page.getByLabel("Password", { exact: true }).fill("synthetic-old");
  await page.getByRole("button", { name: "Sign in", exact: true }).click();
  await expect(page.getByText("You must replace your initial password before continuing.")).toBeVisible();
  await page.getByLabel("Current password").fill("synthetic-old");
  await page.getByLabel("New password", { exact: true }).fill("synthetic-replacement");
  await page.getByLabel("Confirm new password").fill("synthetic-replacement");
  await page.getByRole("button", { name: "Change password", exact: true }).click();
  await expect(page.getByText("Password changed. Sign in again.")).toBeVisible();
  await page.getByLabel("Username", { exact: true }).fill("synthetic");
  await page.getByLabel("Password", { exact: true }).fill("synthetic-replacement");
  await page.getByRole("button", { name: "Sign in", exact: true }).click();
  await expect(page.getByRole("banner")).toContainText("Platform administrator");
  await page.getByRole("button", { name: "Italiano" }).click();
  await expect(page.getByRole("banner")).toContainText("Amministratore di piattaforma");
  await page.getByRole("button", { name: "Esci", exact: true }).click();
  await expect(page.getByRole("button", { name: "Accedi", exact: true })).toBeVisible();
  expect(await page.evaluate(() => JSON.stringify([localStorage, sessionStorage]))).not.toContain("synthetic");
});

test("generic authentication errors do not display response secrets", async ({ page }) => {
  await page.route("**/api/admin/auth/**", async route => {
    const path = new URL(route.request().url()).pathname;
    if (path.endsWith("/csrf")) return route.fulfill({ json: { token: "synthetic-csrf" } });
    return route.fulfill({ status: 401, body: "private-backend-detail" });
  });
  await page.goto("/");
  await page.getByLabel("Username", { exact: true }).fill("synthetic");
  await page.getByLabel("Password", { exact: true }).fill("synthetic-secret");
  await page.getByRole("button", { name: "Sign in", exact: true }).click();
  await expect(page.getByText("The request was not accepted. Check the information entered.")).toBeVisible();
  await expect(page.getByLabel("Password", { exact: true })).toHaveValue("");
  await expect(page.getByText("private-backend-detail")).toHaveCount(0);
});
