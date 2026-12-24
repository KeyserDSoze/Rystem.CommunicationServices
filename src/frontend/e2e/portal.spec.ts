import {expect,test} from "@playwright/test";
import {type Account,initialPassword,platformSession,savePlatform} from "./stack";
import {button,copied,field,firstAccess,secretValue,setUpSending,watch} from "./support";

test.describe.configure({mode:"serial"});
let platformAccount:Account;

test("the platform administrator replaces the temporary password and enrols a second factor",async({page,context})=>{
  const seen=await watch(page);
  platformAccount=await firstAccess(page,"admin",initialPassword());
  savePlatform(platformAccount);
  await expect(page.getByText("Platform administrator",{exact:true})).toBeVisible();
  await expect(page.getByTestId("sending-state")).toContainText("Sending: blocked");
  await context.storageState({path:platformSession});
  expect(seen.problems).toEqual([]);
  expect(seen.refused).toEqual(["401 GET /api/admin/auth/me","401 POST /api/admin/auth/login"]);
});

test.describe("with the platform session",()=>{
  test.use({storageState:platformSession});

  test("an organization is created and its administrator prepares it to send",async({page,browser})=>{
    await page.goto("/");
    await button(page,"Organizations section").click();
    const temporary=secretValue();
    await field(page,"Organization name").fill("Acme");
    await field(page,"Initial administrator username").fill("owner");
    await field(page,"Temporary password").fill(temporary);
    await field(page,"Confirm temporary password").fill(temporary);
    await button(page,"Create organization").click();
    const organization=await copied(page,"New organization ID");

    // Its own browser, as a colleague would use: the platform session stays as it is.
    const own=await browser.newContext({storageState:{cookies:[],origins:[]}});
    const member=await own.newPage();
    const seen=await watch(member);
    await firstAccess(member,"owner",temporary,organization);
    await expect(member.getByText("Organization administrator",{exact:true})).toBeVisible();
    await setUpSending(member,"rystem-e2e-acme.org","Acme");
    expect(seen.problems).toEqual([]);
    // The one refusal besides signing in is the check made before the DNS record was published.
    expect(seen.refused.map(x=>x.replace(/domains\/[0-9a-f-]{36}/,"domains/{id}"))).toEqual(["401 GET /api/admin/auth/me",
      "401 POST /api/admin/auth/login","422 POST /api/admin/email/domains/{id}/verify"]);
    await own.close();
  });
});
